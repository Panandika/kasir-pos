using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Kasir.CloudSync.Generation;
using Kasir.CloudSync.Sinks;
using Kasir.Data.Repositories;
using Kasir.Utils;
using SyncQueueEntry = Kasir.Models.SyncQueueEntry;

namespace Kasir.CloudSync.Outbox
{
    // Generic outbox dispatcher. Replaces the products-only OutboxReader by
    // routing every queue row through the matching TableMapping in the
    // TableMappings registry. Rows whose table_name is not registered are
    // logged and left in the queue so a later phase's mapping can pick them up.
    public class OutboxRouter
    {
        private readonly SqliteConnection _db;
        private readonly SyncQueueRepository _queueRepo;
        private readonly IMirrorSink _sink;
        private readonly ILogger<OutboxRouter> _logger;
        private readonly IReadOnlyCollection<string> _allowedTables;
        private readonly IClock _clock;
        private DateTime _nextRefusedRetryUtc = DateTime.MinValue;
        private long _refusedCursor; // queue id of the last refused row asked again; 0 = start over
        private int _reportedConflicts;

        public const string SalesTable = "sales";

        // A sale the upload guard refused is asked again on its own slow schedule, never on
        // every tick: the cloud will not change its mind in seconds, and re-asking each poll
        // would fail every tick (backoff, reconcile) for a problem a person must look at.
        public static readonly TimeSpan RefusedRetryInterval = TimeSpan.FromMinutes(10);

        // Upload guard (step 0): an existing cloud sale under the same journal_no is only
        // overwritten when it is the SAME sale: same doc_date and same total_value (the net
        // sale amount, SalesService: TotalValue = totals.NetAmount). A void re-sends the
        // same sale (SaleRepository.VoidSale only moves control/changed_by/changed_at).
        // A receipt number reissued for a different sale differs in date or total and is
        // refused instead of overwriting a real sale.
        internal static readonly IReadOnlyList<string> SaleIdentityColumns = new[] { "doc_date", "total_value" };

        // allowedTables: the sync_queue tables this router may ship (WP-02 / OB-8 push
        // scope). null = every table with a TableMapping (the pre-WP-02 behaviour).
        // Rows of other tables stay cloud_synced=0 for a later phase.
        public OutboxRouter(
            SqliteConnection db,
            SyncQueueRepository queueRepo,
            IMirrorSink sink,
            ILogger<OutboxRouter> logger,
            IReadOnlyCollection<string> allowedTables = null,
            IClock clock = null)
        {
            _db = db;
            _queueRepo = queueRepo;
            _sink = sink;
            _logger = logger;
            _allowedTables = allowedTables;
            _clock = clock ?? new ClockImpl();
        }

        public IReadOnlyCollection<string> AllowedTables => _allowedTables;

        // Queue rows the upload guard refused in the last TickAsync. A refusal is reported
        // (log, ConflictedSales) but is NOT a failed tick: the rest of the queue, the stock
        // push and the pulls carry on at the normal pace.
        public int LastTickRefused { get; private set; }

        // Distinct sales currently held back by the upload guard (SyncQueueRepository.
        // CountCloudJournalConflicts), refreshed whenever a refusal happens or a refused sale
        // is asked again. For the status heartbeat.
        public int ConflictedSales => _reportedConflicts;

        public async Task<int> TickAsync(int batchSize, CancellationToken ct)
        {
            LastTickRefused = 0;
            DateTime now = _clock.UtcNow;
            bool refusedDue = now >= _nextRefusedRetryUtc;

            // Fresh rows every tick; refused rows only when their retry is due, as their own
            // page (one batch, moving through all of them) so a mass conflict larger than one
            // batch still gets every sale asked again in turn.
            var pending = _queueRepo.GetPendingCloud(batchSize, _allowedTables, false);
            var refused = refusedDue
                ? _queueRepo.GetRefusedCloud(batchSize, _allowedTables, _refusedCursor)
                : new List<SyncQueueEntry>();
            if (refusedDue) _refusedCursor = refused.Count < batchSize ? 0 : refused[refused.Count - 1].Id;
            bool refusedRetried = refused.Count > 0;
            pending.AddRange(refused);

            int shipped = pending.Count == 0 ? 0 : await ShipPendingAsync(pending, ct).ConfigureAwait(false);

            // The wait starts when the cloud was really asked about a refused sale: a page that
            // contained one (retry) or a refusal that just happened. Ticks without either leave
            // it alone, so an idle till never delays its first retry.
            if (refusedDue && (refusedRetried || LastTickRefused > 0)) _nextRefusedRetryUtc = now + RefusedRetryInterval;

            if (refusedRetried || LastTickRefused > 0) ReportConflictCount();
            return shipped;
        }

        private static bool IsRefusedRow(SyncQueueEntry e) =>
            e.LastError != null
            && e.LastError.StartsWith(SyncQueueRepository.JournalConflictMarker, StringComparison.Ordinal);

        // One log line per change of the count, not one per tick.
        private void ReportConflictCount()
        {
            int count = _queueRepo.CountCloudJournalConflicts();
            if (count == _reportedConflicts) return;
            if (count > 0)
                _logger.LogError(
                    "{Count} sale(s) held back by the upload guard (was {Previous}): the cloud holds a different sale under the same journal_no; they are asked again every {Minutes} minutes",
                    count, _reportedConflicts, (int)RefusedRetryInterval.TotalMinutes);
            else
                _logger.LogInformation("No sale is held back by the upload guard any more (was {Previous})", _reportedConflicts);
            _reportedConflicts = count;
        }

        private async Task<int> ShipPendingAsync(List<SyncQueueEntry> pending, CancellationToken ct)
        {
            // Group entries by table so we can ship each table's rows in one
            // upsert call. Also preserves the ON CONFLICT semantics — UPSERT
            // batches must share a target table.
            var byTable = new Dictionary<string, List<SyncQueueEntry>>();
            foreach (var entry in pending)
            {
                if (!byTable.TryGetValue(entry.TableName, out var list))
                {
                    list = new List<SyncQueueEntry>();
                    byTable[entry.TableName] = list;
                }
                list.Add(entry);
            }

            int totalShipped = 0;
            foreach (var kv in byTable)
            {
                if (ct.IsCancellationRequested) break;
                var mapping = TableMappings.Get(kv.Key);
                if (mapping == null)
                {
                    _logger.LogDebug(
                        "Skipping table {Table}; no TableMapping registered (will be picked up by future phase)",
                        kv.Key);
                    continue;
                }

                int shipped = await ShipTableAsync(mapping, kv.Value, ct).ConfigureAwait(false);
                totalShipped += shipped;
            }
            return totalShipped;
        }

        private async Task<int> ShipTableAsync(
            TableMapping mapping,
            List<SyncQueueEntry> entries,
            CancellationToken ct)
        {
            var rows = new List<IDictionary<string, object>>(entries.Count);
            var mapped = new List<SyncQueueEntry>(entries.Count);

            foreach (var entry in entries)
            {
                if (entry.Operation == "D")
                {
                    var tomb = new Dictionary<string, object>();
                    foreach (var pk in mapping.PrimaryKeyColumns) tomb[pk] = entry.RecordKey;
                    if (TableHasColumn(mapping, "status")) tomb["status"] = "D";
                    rows.Add(tomb);
                    mapped.Add(entry);
                    continue;
                }

                var row = FetchRow(mapping, entry.RecordKey);
                if (row == null)
                {
                    _logger.LogWarning(
                        "{Table} row for queue id={Id} key={Key} no longer exists; skipping",
                        mapping.TableName, entry.Id, entry.RecordKey);
                    continue;
                }
                rows.Add(row);
                mapped.Add(entry);
            }

            if (rows.Count == 0) return 0;

            // Two queue entries for one record (insert then update/void inside one
            // tick) read the same current row twice; a multi-row upsert touching one
            // key twice fails with Postgres 21000 and would stall the table forever.
            // Ship one row per key; every entry, duplicates included, is marked below.
            var unique = RowDedup.ByPrimaryKey(mapping, rows);

            IReadOnlyCollection<string> refused = null;
            try
            {
                if (mapping.TableName == SalesTable)
                    refused = await _sink.UpsertGuardedAsync(mapping, unique, SaleIdentityColumns, ct).ConfigureAwait(false);
                else
                    await _sink.UpsertAsync(mapping, unique, ct).ConfigureAwait(false);
            }
            catch (System.Exception ex)
            {
                _logger.LogError(ex,
                    "GenericSink upsert failed for {Table} batch of {Count}; rows stay cloud_synced=0 for retry",
                    mapping.TableName, unique.Count);
                return 0;
            }

            var refusedKeys = new HashSet<string>(refused ?? new string[0], System.StringComparer.Ordinal);
            var newlyRefused = new HashSet<string>(System.StringComparer.Ordinal);
            int shipped = 0;
            foreach (var entry in mapped)
            {
                if (refusedKeys.Contains(entry.RecordKey))
                {
                    // Stays cloud_synced = 0 (retried, never dropped); the reason is recorded
                    // on the queue row so it can be counted and found later.
                    if (!IsRefusedRow(entry)) newlyRefused.Add(entry.RecordKey);
                    _queueRepo.MarkCloudConflict(entry.Id,
                        "cloud already holds a different sale under this journal_no (doc_date or total_value differs); not overwritten");
                    LastTickRefused++;
                    continue;
                }
                _queueRepo.MarkCloudSynced(entry.Id);
                shipped++;
            }
            // Named once, when first refused; later retries are covered by the count line.
            if (newlyRefused.Count > 0)
                _logger.LogError(
                    "{Table} upload REFUSED for {Count} journal_no(s): the cloud holds a different sale under the same number; nothing written, rows stay cloud_synced=0: {Keys}",
                    mapping.TableName, newlyRefused.Count, string.Join(",", newlyRefused));
            _logger.LogInformation("Cloud-synced {Count} rows for {Table}", shipped, mapping.TableName);
            return shipped;
        }

        private IDictionary<string, object> FetchRow(TableMapping mapping, string recordKey)
        {
            // record_key in sync_queue maps to whichever business key the
            // PushService uses; for table_name='products' that's product_code,
            // for 'sales' it's journal_no, etc. We use the first PK column
            // of the mapping as the lookup key, matching PushService.GetKeyColumn.
            string keyColumn = mapping.PrimaryKeyColumns.Count > 0
                ? mapping.PrimaryKeyColumns[0]
                : null;
            if (keyColumn == null) return null;

            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT * FROM [{mapping.TableName}] WHERE [{keyColumn}] = @key;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@key";
            p.Value = recordKey;
            cmd.Parameters.Add(p);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;

            var row = RowMapper.FromReader(mapping, reader, out var warnings);
            foreach (var w in warnings) _logger.LogWarning("{Warning}", w);
            return row;
        }

        private static bool TableHasColumn(TableMapping mapping, string column)
        {
            foreach (var c in mapping.Columns)
                if (string.Equals(c.Name, column, System.StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
