using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace Kasir.CloudSync.Health
{
    // Sends one alive beat by calling the website's till_heartbeat_report() (dashboard migration
    // 0094) over the same direct database connection the uploader uses. The function stamps every
    // time with the database clock itself; this class sends no "last seen".
    //
    // Short limits of its own (8 s to connect, 8 s per command): a beat is cut by the caller's
    // timeout anyway, and a pooled connection to a dead link must not linger. The connection
    // string is only parsed when a beat is sent, so a bad one fails that beat, not the start of
    // the uploader.
    public sealed class PostgresAliveSink : IAliveSink
    {
        private const int LimitSeconds = 8;

        private readonly string _connectionString;

        public PostgresAliveSink(string connectionString)
        {
            _connectionString = connectionString;
        }

        public async Task<AliveAck> SendAsync(AliveReport report, CancellationToken ct)
        {
            var csb = new NpgsqlConnectionStringBuilder(_connectionString)
            {
                Timeout = LimitSeconds,
                CommandTimeout = LimitSeconds
            };

            try
            {
                await using var conn = new NpgsqlConnection(csb.ToString());
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await using var cmd = BuildCommand(report);
                cmd.Connection = conn;
                var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return ParseAck(result);
            }
            catch (PostgresException ex) when (Explain(ex) != null)
            {
                throw new InvalidOperationException(Explain(ex), ex);
            }
        }

        // What till_heartbeat_report() answered. An answer this version does not know (an older
        // function that returns nothing, a newer one with another word) counts as accepted: the
        // beat was delivered, and a wrong guess here must not raise a warning on every beat.
        internal static AliveAck ParseAck(object result)
        {
            switch (result as string)
            {
                case "ignored_old_seq": return AliveAck.IgnoredOldSeq;
                case "ignored_other_session": return AliveAck.IgnoredOtherSession;
                default: return AliveAck.Accepted;
            }
        }

        // The call is positional, in the order till_heartbeat_report() is declared in dashboard
        // migration 0094. An unknown value goes as NULL, never as 0 or false.
        internal static NpgsqlCommand BuildCommand(AliveReport report)
        {
            var cmd = new NpgsqlCommand();
            // Unqualified on purpose, like every other statement of the uploader: the connection's
            // own search_path decides the schema.
            cmd.CommandText = "SELECT till_heartbeat_report(@reg, @test, @sess, @seq, @closing, @unsent, @stuck, @conflicts, @clock, @version)";
            Add(cmd, "reg", NpgsqlDbType.Text, report.RegisterId);
            Add(cmd, "test", NpgsqlDbType.Boolean, report.IsTest);
            Add(cmd, "sess", NpgsqlDbType.Text, report.SessionId);
            Add(cmd, "seq", NpgsqlDbType.Bigint, report.Seq);
            Add(cmd, "closing", NpgsqlDbType.Boolean, report.Closing);
            Add(cmd, "unsent", NpgsqlDbType.Integer, report.Unsent.HasValue ? (object)report.Unsent.Value : DBNull.Value);
            Add(cmd, "stuck", NpgsqlDbType.Boolean, report.UnsentStuck.HasValue ? (object)report.UnsentStuck.Value : DBNull.Value);
            Add(cmd, "conflicts", NpgsqlDbType.Integer, report.IdConflicts.HasValue ? (object)report.IdConflicts.Value : DBNull.Value);
            Add(cmd, "clock", NpgsqlDbType.TimestampTz, DateTime.SpecifyKind(report.TillClockUtc, DateTimeKind.Utc));
            Add(cmd, "version", NpgsqlDbType.Text, (object)report.AppVersion ?? DBNull.Value);
            return cmd;
        }

        // The actionable sentence for the two refusals an operator can fix, else null.
        internal static string Explain(Exception ex)
        {
            if (!(ex is PostgresException pg)) return null;
            if (pg.SqlState == PostgresErrorCodes.InsufficientPrivilege)
                return "The till's database role may not run till_heartbeat_report(): grant it EXECUTE (see Kasir.CloudSync/docs/RUNBOOK.md, alive signal). The till keeps working; the website just cannot see that it is alive.";
            if (pg.SqlState == PostgresErrorCodes.UndefinedFunction)
                return "The website has no till_heartbeat_report() yet: apply dashboard migration 0094. The till keeps working; the website just cannot see that it is alive.";
            return null;
        }

        private static void Add(NpgsqlCommand cmd, string name, NpgsqlDbType type, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.NpgsqlDbType = type;
            p.Value = value;
            cmd.Parameters.Add(p);
        }
    }
}
