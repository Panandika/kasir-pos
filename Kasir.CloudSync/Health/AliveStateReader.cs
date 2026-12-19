using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Kasir.CloudSync.Push;
using Kasir.Data.Repositories;
using Kasir.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Health
{
    // Reads what one alive beat reports from the till's kasir.db. Opens its own connection for every
    // read and closes it again: the sale screen's connection and the uploader's are never shared or
    // held (a WAL reader does not block them, and they do not block it). The connection is
    // read-only with a short wait for a lock and sets no durability pragma: a beat reads, it never
    // writes, and it must never sit long on a lock the sale screen wants.
    //
    // The switch is read first; off reads nothing more. The two counts fail independently of the
    // switch and of each other: a count that cannot be read is null ("unknown"), never 0, and the
    // first failure of each streak is logged once (and the recovery once). A database that cannot be
    // opened at all throws, and the beat is skipped.
    public sealed class AliveStateReader
    {
        private const int OpenTimeoutSeconds = 5;
        private const int BusyTimeoutMs = 2000;

        private readonly string _dbPath;
        private readonly IReadOnlyCollection<string> _outboxTables;
        private readonly ILogger _logger;
        private bool _unsentFailing;
        private bool _conflictsFailing;

        public AliveStateReader(string dbPath, IReadOnlyCollection<string> outboxTables, ILogger logger = null)
        {
            _dbPath = dbPath;
            _outboxTables = outboxTables;
            _logger = logger;
        }

        internal SqliteConnection Open()
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = OpenTimeoutSeconds
            };
            var conn = new SqliteConnection(csb.ToString());
            try
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA busy_timeout = " + BusyTimeoutMs.ToString(CultureInfo.InvariantCulture) + ";";
                cmd.ExecuteNonQuery();
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        public AliveState Read()
        {
            using var conn = Open();
            var config = new ConfigRepository(conn);
            var state = new AliveState { Enabled = SyncConfig.IsCloudUploadEnabled(config) };
            if (!state.Enabled) return state;

            // A missing register_id is register 01, as for every pusher; one that is present but
            // empty stays empty (the alive service says so in the log).
            state.RegisterId = config.Get("register_id") ?? PosIdRange.DefaultRegisterId;

            var unsent = TryRead("unsent items", ref _unsentFailing, () => ReadUnsent(conn, config));
            state.Unsent = unsent?.Count;
            state.OldestUnsent = unsent?.Oldest;
            var conflicts = TryRead<long?>("refused items", ref _conflictsFailing, () => IdConflicts(conn, config));
            state.IdConflicts = conflicts.HasValue ? ToInt(conflicts.Value) : (int?)null;
            return state;
        }

        private sealed class UnsentLook
        {
            public int Count;
            public long[] Oldest;
        }

        private static int ToInt(long n) => (int)Math.Min(n, int.MaxValue);

        private T TryRead<T>(string what, ref bool failing, Func<T> read)
        {
            try
            {
                var value = read();
                if (failing)
                {
                    failing = false;
                    _logger?.LogInformation("Alive signal: the count of {What} can be read again", what);
                }
                return value;
            }
            catch (Exception ex)
            {
                if (!failing)
                {
                    failing = true;
                    _logger?.LogWarning("Alive signal: the count of {What} cannot be read ({Message}); the website is told \"unknown\" until it can", what, ex.Message);
                }
                return default;
            }
        }

        // What is waiting, and the id of the longest-waiting item of each kind: sales, then the
        // three stock-line passes. A pass the pusher does not run (the website range with its switch
        // off) has nothing waiting. Sales the uploader will not send (refused by the upload guard,
        // another register's receipts) are not waiting: they are reported as clashes, so they
        // neither inflate this count nor hold the oldest id still.
        private UnsentLook ReadUnsent(SqliteConnection conn, ConfigRepository config)
        {
            var queue = new SyncQueueRepository(conn);
            long sales = queue.CountCloudWaiting(_outboxTables);
            long oldestSale = queue.GetOldestCloudWaitingId(_outboxTables);
            var lanes = StockLanes(conn, config);
            long total = sales + lanes.Sum(l => l.Count);
            return new UnsentLook
            {
                Count = ToInt(total),
                Oldest = new[] { oldestSale }.Concat(lanes.Select(l => l.Oldest)).ToArray()
            };
        }

        private readonly struct Lane
        {
            public Lane(long count, long oldest) { Count = count; Oldest = oldest; }
            public long Count { get; }
            public long Oldest { get; }
        }

        // The same rows the three push passes of WatermarkPusher.PushStockMovementsAsync would read
        // next: above each pass's watermark and inside its id range, with a quantity. A line the
        // cloud refused is past the watermark already (it is counted as a clash, not here). One
        // entry per pass, in the pusher's order: own range plus the legacy ledger, unregistered,
        // website range (nothing while its switch is off).
        private static Lane[] StockLanes(SqliteConnection conn, ConfigRepository config)
        {
            string register = config.Get("register_id") ?? PosIdRange.DefaultRegisterId;
            PosIdRange.TryForRegister(register, out long lo, out long hi);

            var own = LookAbove(conn, config, WatermarkPusher.StockMovementsWatermarkKey,
                "id < @floor AND (id <= @posBase OR (id > @lo AND id <= @hi))",
                ("@floor", StockMovementRepository.DashboardIdFloor), ("@posBase", PosIdRange.Base), ("@lo", lo), ("@hi", hi));
            var unregistered = LookAbove(conn, config, WatermarkPusher.StockMovementsUnregisteredWatermarkKey,
                "id < @floor AND id > @unregLo",
                ("@floor", StockMovementRepository.DashboardIdFloor), ("@unregLo", PosIdRange.UnregisteredLo));
            var website = SyncConfig.IsDashboardMovementPushEnabled(config)
                ? LookAbove(conn, config, WatermarkPusher.StockMovementsDashboardWatermarkKey,
                    "id >= @floor",
                    ("@floor", StockMovementRepository.DashboardIdFloor))
                : new Lane(0, 0);
            return new[] { own, unregistered, website };
        }

        private static Lane LookAbove(SqliteConnection conn, ConfigRepository config, string watermarkKey,
            string range, params (string Name, long Value)[] parameters)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT COUNT(*), COALESCE(MIN(id), 0) FROM stock_movements WHERE id > @wm AND " + range + " AND (qty_in <> 0 OR qty_out <> 0)";
            cmd.Parameters.AddWithValue("@wm", Watermark(config, watermarkKey));
            foreach (var p in parameters) cmd.Parameters.AddWithValue(p.Name, p.Value);
            using var reader = cmd.ExecuteReader();
            reader.Read();
            return new Lane(reader.GetInt64(0), reader.GetInt64(1));
        }

        private static long Watermark(ConfigRepository config, string key) =>
            long.TryParse(config.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) && v > 0 ? v : 0;

        // Everything the till holds back for good, each as one item: refused sales (distinct receipts
        // still unsent), receipts of another register number, and every id the pusher has
        // remembered as refused and not yet resolved (stock lines, website-range stock lines,
        // shifts). None of it goes out by waiting; each needs a person.
        private static long IdConflicts(SqliteConnection conn, ConfigRepository config)
        {
            var queue = new SyncQueueRepository(conn);
            long total = queue.CountCloudJournalConflicts() + queue.CountCloudForeignRegister();
            foreach (var key in new[] { WatermarkPusher.ConflictsKey, WatermarkPusher.DashboardConflictsKey, WatermarkPusher.ShiftConflictsKey })
            {
                var ids = new HashSet<long>();
                foreach (var part in (config.Get(key) ?? "").Split(','))
                    if (long.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id))
                        ids.Add(id);
                total += ids.Count;
            }
            return total;
        }
    }
}
