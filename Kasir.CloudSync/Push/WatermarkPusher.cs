using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Generation;
using Kasir.CloudSync.Sinks;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Push
{
    // WP-02: pushes stock_movements and shifts to the Supabase mirror by reading the
    // tables directly above a stored watermark (last pushed id).
    //
    // Why not OutboxRouter: neither table is in the sync_queue CHECK list and neither
    // has sync triggers (Schema.sql sync_queue / Section 7c), so their rows never reach
    // the outbox. Adding them would change the LAN sync contract, so this class
    // bypasses sync_queue entirely.
    //
    // Guarantees:
    // - Only rows above the watermark are read: WHERE id > @wm ORDER BY id LIMIT @batch.
    // - The watermark advances only after the sink accepted the batch; on a sink
    //   failure it stays, and the same rows are retried next tick.
    // - Replay is idempotent: rows are UPSERTed on the cloud primary key, so a crash
    //   between the upsert and the watermark write re-sends identical rows.
    // - stock_movements ids >= 5,000,000,000 are website-request movements (PullService /
    //   PosRequestApplier, WP-04, reserved range OB-13: goods receipts, returns, opname
    //   adjustments). They are never pushed by the main or unregistered-band pass. Only when
    //   both cloud_upload_enabled and cloud_push_dashboard_movements are on, their OWN pass
    //   (StockMovementsDashboardWatermarkKey, from the start of the range) pushes them
    //   through the same identity-guarded upsert. No loop: the pull reads pos_stock_requests
    //   only, and nothing on the website turns a stock_movements row into a request.
    // - stock_movements rows with qty_in = qty_out = 0 carry no stock and are skipped.
    // - A stock_movements id already held in the cloud by a DIFFERENT row (a legacy
    //   32-bit row-hash id equal to a POS rowid, or a reissued id after a stale restore)
    //   is not overwritten: the upsert only updates a row that is the same movement:
    //   journal_no, product_code, movement_type, doc_date, qty_in and qty_out all match.
    //   The ledger is insert-only (nothing UPDATEs stock_movements), so a re-send of one
    //   movement always carries the same values and matches; a different movement under
    //   the same id does not. Refused ids are logged and kept in config
    //   (cloud_push_conflicts_stock_movements, cloud_push_conflicts_stock_movements_dash,
    //   newest 500 each) and the watermark still moves past them so one collision cannot stall
    //   the push. With cloud_upload_enabled on they are RESOLVED, not skipped, by
    //   ResolveConflictsAsync (WatermarkPusher.Conflicts.cs): asked again under the same id
    //   (same movement -> accepted; the cloud still holds a different one -> re-keyed to the
    //   next free id of the till's own range, then pushed by the normal pass).
    // - Only ids this till may push are read, in two passes with their OWN watermarks:
    //     main pass (StockMovementsWatermarkKey): legacy ids (<= PosIdRange.Base) and this
    //       register's own sub-range;
    //     unregistered-band pass (StockMovementsUnregisteredWatermarkKey): ids above every
    //       register's range, issued while config register_id was present but not 0..99.
    //   The band sits ABOVE all register ranges, so sharing one watermark would lift it past
    //   this register's own next ids the moment a band row was pushed (or restored), and
    //   those ids would never be read again. Rows of OTHER registers' sub-ranges (a snapshot
    //   restore carries them) are already in the cloud and are never pushed from here.
    // - Shifts change after insert (closed_at, closing cash). A shift pushed while
    //   open is remembered (cloud_push_open_shifts) and re-pushed every tick until it
    //   has been pushed closed. The cloud key is (register_id, id); a shift is only
    //   written over an existing cloud row when it is the same shift (opened_at and
    //   cashier_id match: neither changes after the shift is opened, CloseShift only
    //   touches status / closed_at / closing_cash / expected_cash / cash_variance). A
    //   different shift under the same key (a restored till restarting its ids) is
    //   refused, remembered in cloud_push_conflicts_shifts, and not re-sent.
    public partial class WatermarkPusher
    {
        public const string StockMovementsTable = "stock_movements";
        public const string ShiftsTable = "shifts";

        public const string StockMovementsWatermarkKey = "cloud_push_wm_stock_movements";
        // Own watermark for the unregistered band (see the header): same table, same
        // guarded upsert, a separate read position.
        public const string StockMovementsUnregisteredWatermarkKey = "cloud_push_wm_stock_movements_unreg";
        public const string ShiftsWatermarkKey = "cloud_push_wm_shifts";
        // Own watermark for the website-request range (ids >= StockMovementRepository.DashboardIdFloor:
        // goods receipts, returns and opname adjustments PosRequestApplier wrote). Starts at the
        // beginning of that range; same guarded upsert; its own conflict list.
        public const string StockMovementsDashboardWatermarkKey = "cloud_push_wm_stock_movements_dash";
        public const string OpenShiftsKey = "cloud_push_open_shifts";
        public const string ConflictsKey = "cloud_push_conflicts_stock_movements";
        public const string DashboardConflictsKey = "cloud_push_conflicts_stock_movements_dash";
        public const string ShiftConflictsKey = "cloud_push_conflicts_shifts";
        // The register id the main stock watermark was advanced for (see AlignMainWatermarkWithRegister).
        public const string StockWatermarkRegisterKey = "cloud_push_wm_stock_movements_register";

        // Cap on remembered conflict ids so the config value cannot grow unbounded.
        internal const int MaxRememberedConflicts = 500;

        // Same logical movement: used to refuse overwriting a different cloud row. doc_date,
        // qty_in and qty_out are part of it so that a movement reissued under an id and
        // journal the cloud already holds for a real, different movement (a restored till
        // selling before its first reconcile) is refused, not matched and overwritten.
        internal static readonly IReadOnlyList<string> MovementIdentityColumns =
            new[] { "journal_no", "product_code", "movement_type", "doc_date", "qty_in", "qty_out" };

        // Same logical shift: fixed when the shift is opened.
        internal static readonly IReadOnlyList<string> ShiftIdentityColumns =
            new[] { "opened_at", "cashier_id" };

        private readonly SqliteConnection _db;
        private readonly IMirrorSink _sink;
        private readonly ILogger<WatermarkPusher> _logger;
        private readonly ConfigRepository _config;

        // stock_movements.id is bigint in the cloud and legacy ids exceed int.MaxValue,
        // so the push reads and binds it as 64-bit. Only the id kind differs from the
        // registry mapping (kept unchanged: it feeds the schema hash and snapshots).
        private static readonly TableMapping StockMovementsPushMapping = WithBigintId(TableMappings.StockMovements);

        public WatermarkPusher(SqliteConnection db, IMirrorSink sink, ILogger<WatermarkPusher> logger)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _logger = logger;
            _config = new ConfigRepository(db);
        }

        public static string WatermarkKeyFor(string tableName) => "cloud_push_wm_" + tableName;

        // The cloud upload switch (config cloud_upload_enabled), read on every call. Off: this
        // class does what it did before the switch existed (main and unregistered-band passes,
        // shifts, refused ids only recorded). On: also the register-change clamp and
        // ResolveConflictsAsync. The website-request pass needs the second switch as well
        // (cloud_push_dashboard_movements).
        public bool CloudUploadEnabled => Kasir.Sync.SyncConfig.IsCloudUploadEnabled(_config);
        public bool DashboardMovementPushEnabled => Kasir.Sync.SyncConfig.IsDashboardMovementPushEnabled(_config);

        // One batch. Returns what happened; never throws for a sink failure (the
        // result is Failed and the watermark is unchanged), so the worker can carry on
        // with its other steps.
        public async Task<PushResult> PushTableAsync(string tableName, string watermarkKey, int batchSize, CancellationToken ct)
        {
            if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize));
            switch (tableName)
            {
                case StockMovementsTable:
                    return await PushStockMovementsAsync(watermarkKey, batchSize, ct).ConfigureAwait(false);
                case ShiftsTable:
                    return await PushShiftsAsync(watermarkKey, batchSize, ct).ConfigureAwait(false);
                default:
                    throw new ArgumentException("WatermarkPusher does not handle table " + tableName, nameof(tableName));
            }
        }

        // Repeats PushTableAsync until a short batch (caught up), a failure, or
        // maxBatches. Lets a first run drain a large backlog without one huge upsert.
        public async Task<PushResult> DrainAsync(string tableName, string watermarkKey, int batchSize, int maxBatches, CancellationToken ct)
        {
            var total = new PushResult { Table = tableName, WatermarkBefore = ReadWatermark(watermarkKey) };
            total.WatermarkAfter = total.WatermarkBefore;
            for (int i = 0; i < Math.Max(1, maxBatches); i++)
            {
                if (ct.IsCancellationRequested) break;
                var r = await PushTableAsync(tableName, watermarkKey, batchSize, ct).ConfigureAwait(false);
                total.Read += r.Read;
                total.Pushed += r.Pushed;
                total.Conflicts.AddRange(r.Conflicts);
                total.WatermarkAfter = r.WatermarkAfter;
                total.Batches++;
                if (r.Failed)
                {
                    total.Failed = true;
                    total.Error = r.Error;
                    break;
                }
                if (r.NewRows < batchSize) break;
            }
            return total;
        }

        private async Task<PushResult> PushStockMovementsAsync(string watermarkKey, int batchSize, CancellationToken ct)
        {
            long wm = ReadWatermark(watermarkKey);
            bool dashboardPass = watermarkKey == StockMovementsDashboardWatermarkKey;
            // The website-request range stays untouched until both switches are on.
            if (dashboardPass && !DashboardMovementPushEnabled)
                return new PushResult { Table = StockMovementsTable, WatermarkBefore = wm, WatermarkAfter = wm };
            if (watermarkKey == StockMovementsWatermarkKey && CloudUploadEnabled) wm = AlignMainWatermarkWithRegister(wm);
            var result = new PushResult { Table = StockMovementsTable, WatermarkBefore = wm, WatermarkAfter = wm };

            var rows = new List<IDictionary<string, object>>();
            var ids = new List<long>();
            long maxSeen = wm;
            using (var cmd = _db.CreateCommand())
            {
                string eligible;
                if (dashboardPass)
                {
                    eligible = "1 = 1"; // the whole range above the floor
                }
                else if (watermarkKey == StockMovementsUnregisteredWatermarkKey)
                {
                    eligible = "id > @unregLo";
                    cmd.Parameters.AddWithValue("@unregLo", PosIdRange.UnregisteredLo);
                }
                else
                {
                    // This register's sub-range; (0, 0) = empty when register_id is not 0..99.
                    PosIdRange.TryForRegister(_config.Get("register_id") ?? PosIdRange.DefaultRegisterId, out long lo, out long hi);
                    eligible = "(id <= @posBase OR (id > @lo AND id <= @hi))";
                    cmd.Parameters.AddWithValue("@posBase", PosIdRange.Base);
                    cmd.Parameters.AddWithValue("@lo", lo);
                    cmd.Parameters.AddWithValue("@hi", hi);
                }
                cmd.CommandText =
                    @"SELECT * FROM stock_movements
                      WHERE id > @wm AND " + (dashboardPass ? "id >= @floor" : "id < @floor") + " AND " + eligible + @"
                        AND (qty_in <> 0 OR qty_out <> 0)
                      ORDER BY id ASC
                      LIMIT @batch";
                cmd.Parameters.AddWithValue("@wm", wm);
                // OB-13: ids >= the floor are website-request movements (PullService, WP-04): only the
                // dashboard pass reads them. Single source of truth: StockMovementRepository.
                cmd.Parameters.AddWithValue("@floor", StockMovementRepository.DashboardIdFloor);
                cmd.Parameters.AddWithValue("@batch", batchSize);
                using var reader = cmd.ExecuteReader();
                int idOrdinal = reader.GetOrdinal("id");
                while (reader.Read())
                {
                    long id = reader.GetInt64(idOrdinal);
                    rows.Add(MapRow(StockMovementsPushMapping, reader));
                    ids.Add(id);
                    if (id > maxSeen) maxSeen = id;
                }
            }

            result.Read = rows.Count;
            result.NewRows = rows.Count;
            if (rows.Count == 0) return result;

            IReadOnlyCollection<long> written;
            try
            {
                written = await _sink.UpsertMatchingAsync(
                    StockMovementsPushMapping, rows, MovementIdentityColumns, "id", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failed = true;
                result.Error = ex.Message;
                _logger?.LogError(ex,
                    "stock_movements push of {Count} rows above id {Wm} failed; watermark stays for retry",
                    rows.Count, wm);
                return result;
            }

            var writtenSet = new HashSet<long>(written);
            foreach (long id in ids)
                if (!writtenSet.Contains(id)) result.Conflicts.Add(id);
            result.Pushed = ids.Count - result.Conflicts.Count;

            if (result.Conflicts.Count > 0)
            {
                _logger?.LogError(
                    CloudUploadEnabled
                        ? "stock_movements ids already held in the cloud by a different movement, NOT pushed yet (they are asked again and re-keyed): {Ids}"
                        : "stock_movements ids already held in the cloud by a different movement, NOT pushed: {Ids}",
                    string.Join(",", result.Conflicts));
                RememberConflicts(dashboardPass ? DashboardConflictsKey : ConflictsKey, result.Conflicts);
            }

            WriteWatermark(watermarkKey, maxSeen);
            result.WatermarkAfter = maxSeen;
            _logger?.LogInformation("Cloud-pushed {Count} stock_movements (watermark {From} -> {To})",
                result.Pushed, wm, maxSeen);
            return result;
        }

        private async Task<PushResult> PushShiftsAsync(string watermarkKey, int batchSize, CancellationToken ct)
        {
            long wm = ReadWatermark(watermarkKey);
            var result = new PushResult { Table = ShiftsTable, WatermarkBefore = wm, WatermarkAfter = wm };
            var mapping = TableMappings.Shifts;

            var byId = new SortedDictionary<long, IDictionary<string, object>>();
            long maxSeen = wm;
            int newRows = 0;
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM shifts WHERE id > @wm ORDER BY id ASC LIMIT @batch";
                cmd.Parameters.AddWithValue("@wm", wm);
                cmd.Parameters.AddWithValue("@batch", batchSize);
                using var reader = cmd.ExecuteReader();
                int idOrdinal = reader.GetOrdinal("id");
                while (reader.Read())
                {
                    long id = reader.GetInt64(idOrdinal);
                    byId[id] = MapRow(mapping, reader);
                    newRows++;
                    if (id > maxSeen) maxSeen = id;
                }
            }

            // Shifts already pushed while open: send their current state again.
            var pendingOpen = ReadIdSet(OpenShiftsKey);
            var stillPresent = new HashSet<long>();
            if (pendingOpen.Count > 0)
            {
                using var cmd = _db.CreateCommand();
                var names = new List<string>();
                int i = 0;
                foreach (long id in pendingOpen)
                {
                    string n = "@o" + i++;
                    names.Add(n);
                    cmd.Parameters.AddWithValue(n, id);
                }
                cmd.CommandText = "SELECT * FROM shifts WHERE id IN (" + string.Join(",", names) + ")";
                using var reader = cmd.ExecuteReader();
                int idOrdinal = reader.GetOrdinal("id");
                while (reader.Read())
                {
                    long id = reader.GetInt64(idOrdinal);
                    stillPresent.Add(id);
                    if (!byId.ContainsKey(id)) byId[id] = MapRow(mapping, reader);
                }
            }

            result.Read = byId.Count;
            result.NewRows = newRows;
            if (byId.Count == 0)
            {
                if (pendingOpen.Count > 0) WriteIdSet(OpenShiftsKey, new SortedSet<long>()); // all gone locally
                return result;
            }

            IReadOnlyCollection<long> written;
            try
            {
                written = await _sink.UpsertMatchingAsync(
                    mapping, byId.Values.ToList(), ShiftIdentityColumns, "id", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failed = true;
                result.Error = ex.Message;
                _logger?.LogError(ex, "shifts push of {Count} rows failed; watermark stays for retry", byId.Count);
                return result;
            }

            // A shift the cloud holds as a DIFFERENT shift under the same (register_id, id) was
            // not written. It is remembered and dropped from the open set: re-sending it
            // every tick would only be refused again.
            var writtenSet = new HashSet<long>(written);
            foreach (long id in byId.Keys)
                if (!writtenSet.Contains(id)) result.Conflicts.Add(id);
            if (result.Conflicts.Count > 0)
            {
                _logger?.LogError(
                    CloudUploadEnabled
                        ? "shifts already held in the cloud as a different shift under the same (register_id, id), NOT pushed yet (re-keyed once closed): {Ids}"
                        : "shifts already held in the cloud as a different shift under the same (register_id, id), NOT pushed: {Ids}",
                    string.Join(",", result.Conflicts));
                RememberConflicts(ShiftConflictsKey, result.Conflicts);
            }

            var nextOpen = new SortedSet<long>();
            foreach (var kv in byId)
            {
                if (!writtenSet.Contains(kv.Key)) continue;
                var status = kv.Value.TryGetValue("status", out var s) ? s as string : null;
                if (!string.Equals(status, "C", StringComparison.Ordinal)) nextOpen.Add(kv.Key);
            }
            WriteIdSet(OpenShiftsKey, nextOpen);
            WriteWatermark(watermarkKey, maxSeen);

            result.Pushed = byId.Count - result.Conflicts.Count;
            result.WatermarkAfter = maxSeen;
            _logger?.LogInformation("Cloud-pushed {Count} shifts ({Open} still open; watermark {From} -> {To})",
                result.Pushed, nextOpen.Count, wm, maxSeen);
            return result;
        }

        private IDictionary<string, object> MapRow(TableMapping mapping, SqliteDataReader reader)
        {
            var row = RowMapper.FromReader(mapping, reader, out var warnings);
            foreach (var w in warnings) _logger?.LogWarning("{Warning}", w);
            return row;
        }

        // The main watermark is one position in id space, but the ids this pass may push depend
        // on config register_id (its own sub-range). If register_id is changed by hand, the new
        // register's range can lie BELOW the old watermark (register 02 -> 01), so rows already
        // waiting in it would never be read. The register the watermark belongs to is
        // remembered; when it differs the watermark is pulled back to the start of the new
        // register's range (re-sending rows is idempotent: the guarded upsert accepts a row that
        // is the same movement). The first time (nothing remembered, an existing till) the
        // current register is adopted without moving anything.
        //
        // What this does NOT do: stock lines written under the OLD register id that were not
        // uploaded yet stay outside the new id range and are not read again. A till's number
        // should be changed by re-pairing it (which restores from the cloud), not by editing
        // register_id; the warning below says so once, when the change is detected. Sales
        // written under the old id are held unsent by OutboxRouter.SeparateOwnSales (its own
        // warning names them); the text here covers both.
        private long AlignMainWatermarkWithRegister(long wm)
        {
            string register = _config.Get("register_id") ?? PosIdRange.DefaultRegisterId;
            // Not 0..99: this pass pushes nothing for it (empty range) and the id says nothing
            // about which register the watermark belongs to.
            if (!PosIdRange.TryForRegister(register, out long lo, out _)) return wm;
            string remembered = _config.Get(StockWatermarkRegisterKey);
            if (string.Equals(remembered, register, StringComparison.Ordinal)) return wm;

            if (!string.IsNullOrEmpty(remembered))
            {
                // Said once: the remembered register is replaced below.
                _logger?.LogWarning(
                    "register_id was changed from {Old} to {New} without re-pairing this till. Stock lines written under the old register id that were not uploaded yet are NOT uploaded any more, and sales written under it are not uploaded either: they stay in the queue and the unsent count stays above zero until the till is re-paired. The supported way to change a till's number is to re-pair it (cloud import with a new pair code), not to edit register_id.",
                    remembered, register);
                if (wm > lo)
                {
                    _logger?.LogWarning(
                        "The stock_movements watermark {Wm} is moved back to {Lo}, the start of the new register's id range, so that range is read",
                        wm, lo);
                    WriteWatermark(StockMovementsWatermarkKey, lo);
                    wm = lo;
                }
            }
            _config.Set(StockWatermarkRegisterKey, register);
            return wm;
        }

        internal long ReadWatermark(string key)
        {
            var raw = _config.Get(key);
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;
        }

        private void WriteWatermark(string key, long value)
        {
            _config.Set(key, value.ToString(CultureInfo.InvariantCulture));
        }

        private SortedSet<long> ReadIdSet(string key)
        {
            var set = new SortedSet<long>();
            var raw = _config.Get(key);
            if (string.IsNullOrWhiteSpace(raw)) return set;
            foreach (var part in raw.Split(','))
                if (long.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    set.Add(id);
            return set;
        }

        private void WriteIdSet(string key, IEnumerable<long> ids)
        {
            _config.Set(key, string.Join(",", ids.Select(i => i.ToString(CultureInfo.InvariantCulture))));
        }

        private void RememberConflicts(string key, IEnumerable<long> ids)
        {
            var all = ReadIdSet(key);
            foreach (var id in ids) all.Add(id);
            // Keep the newest (highest) ids if over the cap.
            var kept = all.Count > MaxRememberedConflicts ? all.Skip(all.Count - MaxRememberedConflicts) : all;
            WriteIdSet(key, kept.ToList());
        }

        private static TableMapping WithBigintId(TableMapping source)
        {
            var cols = source.Columns
                .Select(c => c.Name == "id"
                    ? new ColumnMapping("id", ColumnKind.BigintQty, isPrimaryKey: true)
                    : c)
                .ToList();
            return new TableMapping(source.TableName, cols, source.RestoreToRegister);
        }
    }

    public class PushResult
    {
        public string Table { get; set; }
        public int Batches { get; set; }
        // Rows read from SQLite (shifts: new rows plus re-sent open shifts).
        public int Read { get; set; }
        // Rows above the watermark in this batch (drives "caught up" detection).
        public int NewRows { get; set; }
        public int Pushed { get; set; }
        public List<long> Conflicts { get; } = new List<long>();
        public long WatermarkBefore { get; set; }
        public long WatermarkAfter { get; set; }
        public bool Failed { get; set; }
        public string Error { get; set; }
    }
}
