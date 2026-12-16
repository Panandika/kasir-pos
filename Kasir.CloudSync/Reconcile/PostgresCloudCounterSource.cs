using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Kasir.Data.Repositories;
using Kasir.Utils;
using Npgsql;

namespace Kasir.CloudSync.Reconcile
{
    // Reads what the cloud already holds for this register: highest receipt SEQ, stock
    // movement ids in the register's sub-range, shift ids, document SEQs per prefix and the
    // cutover date (the worker's service-role connection). Read-only. Table names are
    // unqualified like GenericSink's, so the connection's search_path decides the schema.
    // The cutover lookup is optional and runs on its own: if it fails, the counters read
    // before it are still returned (CloudCounters.PosCutoverError says what happened).
    public sealed class PostgresCloudCounterSource : ICloudCounterSource
    {
        // substring(... from '([0-9]+)$') = the trailing SEQ; the ~ pattern is the same
        // anchored pattern the local scan uses (Numbering.ReceiptRegexPattern), so cloud and
        // till agree on what counts as one of this register's receipt numbers. The stock id
        // bounds are the register's own sub-range (PosIdRange): ids of other registers,
        // legacy hash ids and dashboard ids never move this till's floor.
        internal const string ReadSql =
            @"SELECT
                (SELECT max(substring(journal_no from '([0-9]+)$')::bigint) FROM sales WHERE journal_no ~ @pattern),
                (SELECT max(id) FROM stock_movements WHERE id > @lo AND id <= @hi),
                (SELECT max(id) FROM stock_movements WHERE id >= @floor),
                (SELECT max(id)::bigint FROM shifts WHERE register_id = @register)";

        // One pass over this register's document numbers that appear as stock_movements
        // journal_no, grouped by their 3-letter prefix.
        internal const string DocumentSql =
            @"SELECT substring(journal_no from 1 for 3), max(substring(journal_no from '([0-9]+)$')::bigint)
              FROM stock_movements WHERE journal_no ~ @docPattern GROUP BY 1";

        internal const string CutoverSql =
            "SELECT value #>> '{}' FROM store_settings WHERE key = 'pos_cutover_date'";

        // Prefixes the cloud can say nothing reliable about, so they are never raised from it:
        //   OMS (orders) and UMH (memorial journals) produce no stock lines and are not
        //   pushed in the default scope, so the cloud holds no numbers of them;
        //   KMS / KKL / BMS / BKL (cash documents) likewise, and the cash screens number
        //   them under a hard-coded register "01" whatever the till's register is, so even
        //   a cloud hit would not belong to this register.
        // Their counters are raised from the local database at restore (RestoreSelfHeal).
        internal static readonly HashSet<string> UnreliablePrefixes =
            new HashSet<string> { "OMS", "UMH", "KMS", "KKL", "BMS", "BKL" };

        private readonly string _connectionString;

        public PostgresCloudCounterSource(string connectionString)
        {
            _connectionString = connectionString;
        }

        public async Task<CloudCounters> ReadAsync(string registerId, CancellationToken ct)
        {
            if (!PosIdRange.TryForRegister(registerId, out long lo, out long hi))
                throw new ArgumentException("register id '" + registerId + "' is not a register number from 0 to 99", nameof(registerId));

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            var result = new CloudCounters();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = ReadSql;
                cmd.Parameters.AddWithValue("@pattern", Numbering.ReceiptRegexPattern(registerId));
                cmd.Parameters.AddWithValue("@lo", lo);
                cmd.Parameters.AddWithValue("@hi", hi);
                cmd.Parameters.AddWithValue("@floor", StockMovementRepository.DashboardIdFloor);
                cmd.Parameters.AddWithValue("@register", registerId);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await r.ReadAsync(ct).ConfigureAwait(false))
                    throw new InvalidOperationException("cloud counter query returned no row");
                result.MaxReceiptSequence = r.IsDBNull(0) ? (long?)null : r.GetInt64(0);
                result.MaxPosMovementId = r.IsDBNull(1) ? (long?)null : r.GetInt64(1);
                result.MaxDashboardMovementId = r.IsDBNull(2) ? (long?)null : r.GetInt64(2);
                result.MaxShiftId = r.IsDBNull(3) ? (long?)null : r.GetInt64(3);
            }

            var docs = new Dictionary<string, long>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = DocumentSql;
                cmd.Parameters.AddWithValue("@docPattern", Numbering.DocumentRegexPattern(registerId));
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (r.IsDBNull(0) || r.IsDBNull(1)) continue;
                    string prefix = r.GetString(0);
                    if (UnreliablePrefixes.Contains(prefix)) continue;
                    docs[prefix] = r.GetInt64(1);
                }
            }
            result.MaxDocumentSequences = docs;

            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = CutoverSql;
                var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                result.PosCutoverDate = value == null || value is DBNull ? null : Convert.ToString(value);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.PosCutoverDate = null;
                result.PosCutoverError = ex.Message;
            }

            return result;
        }
    }
}
