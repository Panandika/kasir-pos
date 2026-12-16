using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Pull;
using Kasir.Data.Repositories;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Reconcile
{
    // What the cloud already holds for this register. Null / empty = nothing there yet.
    public sealed class CloudCounters
    {
        // Highest SEQ among cloud sales.journal_no of this register (KLR-{reg}-{YYMM}-{SEQ}).
        public long? MaxReceiptSequence { get; set; }

        // max(stock_movements.id) inside THIS register's id sub-range (PosIdRange): legacy
        // hash ids and other registers' ids are not counted.
        public long? MaxPosMovementId { get; set; }

        // max(stock_movements.id) at or above the dashboard floor (dashboard-originated).
        public long? MaxDashboardMovementId { get; set; }

        // max(shifts.id) of this register (shifts.register_id = the config register id).
        public long? MaxShiftId { get; set; }

        // Highest SEQ per document prefix (OPN, BPB, MSK, RMS, TRM, OTM, BMC, ...) among
        // the cloud's stock_movements.journal_no of this register. Prefixes the cloud holds
        // no reliable evidence for are not in here (see PostgresCloudCounterSource).
        public IReadOnlyDictionary<string, long> MaxDocumentSequences { get; set; } = new Dictionary<string, long>();

        // store_settings 'pos_cutover_date' as yyyy-MM-dd text, null when the key is absent.
        public string PosCutoverDate { get; set; }

        // Set when the cutover lookup itself failed (as opposed to the key being absent).
        // That is not a reason to refuse the rest: the counters are still applied and only
        // the cost-flag part is skipped.
        public string PosCutoverError { get; set; }
    }

    // Supabase side of the reconcile: PostgresCloudCounterSource is the Npgsql
    // implementation; tests use a fake.
    public interface ICloudCounterSource
    {
        Task<CloudCounters> ReadAsync(string registerId, CancellationToken ct);
    }

    // Step 0 safety. A till restored from a cloud snapshot (or re-commissioned) can have
    // counters behind what it already pushed: it would reissue receipt numbers (the cloud
    // upsert is keyed on journal_no), stock-movement ids and shift ids. The worker runs this
    // once at start and again after every failed tick (a possible disconnect), before any
    // push, and raises the local values to what the cloud holds. Everything only ever
    // moves UP:
    //   - receipt counter (counters KLR/{register})  >= highest cloud receipt SEQ
    //   - other document counters (OPN, BPB, ...)    >= highest cloud SEQ per prefix
    //   - POS stock-movement id floor                >= max cloud id in this register's sub-range
    //   - shift id floor                             >= max cloud shift id of this register
    //   - pull-side movement id sequence             >= max cloud dashboard id + 1
    //   - cost_engine_owns_cost_price                 = true once pos_cutover_date <= store today
    // One SQLite transaction: either every value is applied or none. A failure is logged and
    // reported as false; it never throws (the POS keeps selling, the worker decides what to
    // do with a tick that has not reconciled).
    //
    // Two kinds of failure, both reported through LastError:
    //   - transient (the cloud cannot be read, or the local write failed): the next attempt
    //     may succeed;
    //   - permanent (config register_id is present but not a number 0..99; a MISSING one is
    //     register 01 like everywhere else in the app): retrying cannot help, it
    //     needs a person to fix the register id. The error text says so; nothing is queried.
    // The optional cutover lookup is not a failure either way: if the cloud cannot answer
    // it, the counters are still applied and only the cost-flag part is skipped (warning).
    public sealed class CloudCounterReconciler
    {
        private readonly SqliteConnection _db;
        private readonly ICloudCounterSource _source;
        private readonly ILogger<CloudCounterReconciler> _logger;
        private readonly IClock _clock;
        private readonly ConfigRepository _config;

        public CloudCounterReconciler(
            SqliteConnection db,
            ICloudCounterSource source,
            ILogger<CloudCounterReconciler> logger,
            IClock clock = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _logger = logger;
            _clock = clock ?? new ClockImpl();
            _config = new ConfigRepository(db);
        }

        private bool _succeededSinceStart;

        // False until one reconcile has succeeded in this process. The worker holds every
        // upload back while this is false (a restored till with stale counters would push
        // reissued numbers over real sales).
        public bool SucceededSinceStart => _succeededSinceStart;

        // The register id the latest SUCCESSFUL reconcile was for; null before the first one.
        // A failed attempt leaves it alone: the counters were raised for that register.
        public string ReconciledRegisterId { get; private set; }

        // True when a reconcile has succeeded in this process for the register id that config
        // holds NOW. False at start, and again as soon as register_id changes under a running
        // worker (a re-pair without a restart): the new register's range and counters have
        // not been checked against the cloud, so the worker holds its pushes back until a
        // reconcile for the new id succeeds. A later FAILED reconcile for the same register
        // does not change this (see the gate comment on CloudSyncWorker). If config cannot
        // be read (database busy) the answer is false: the gate stays closed for that tick
        // rather than the error escaping the worker loop.
        public bool CoversCurrentRegister
        {
            get
            {
                if (!_succeededSinceStart) return false;
                try
                {
                    string current = _config.Get("register_id") ?? PosIdRange.DefaultRegisterId;
                    return string.Equals(ReconciledRegisterId, current, StringComparison.Ordinal);
                }
                catch (Microsoft.Data.Sqlite.SqliteException)
                {
                    return false;
                }
            }
        }

        // Why the latest attempt failed; null after a success (and before the first attempt).
        public string LastError { get; private set; }

        // True when LastError can only be fixed by a person (an invalid register id).
        public bool LastErrorIsPermanent { get; private set; }

        // True when the local counters now cover the cloud. False (logged, see LastError)
        // when they could not be checked; nothing is applied then.
        public async Task<bool> ReconcileAsync(CancellationToken ct)
        {
            try
            {
                string registerId = _config.Get("register_id") ?? PosIdRange.DefaultRegisterId;
                if (!PosIdRange.TryForRegister(registerId, out _, out _))
                {
                    string msg = "config register_id '" + registerId + "' is not a register number from 0 to 99. "
                        + "This is permanent until it is corrected: nothing is uploaded or pulled and no cloud counters are checked.";
                    Fail(msg, permanent: true);
                    _logger?.LogError("Cloud counter reconcile cannot run: {Message}", msg);
                    return false;
                }

                var cloud = await _source.ReadAsync(registerId, ct).ConfigureAwait(false);
                Apply(registerId, cloud ?? new CloudCounters());
                _succeededSinceStart = true;
                ReconciledRegisterId = registerId;
                LastError = null;
                LastErrorIsPermanent = false;
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Fail(ex.Message, permanent: false);
                _logger?.LogError(ex, "Cloud counter reconcile failed; local counters unchanged");
                return false;
            }
        }

        private void Fail(string message, bool permanent)
        {
            LastError = message;
            LastErrorIsPermanent = permanent;
        }

        private void Apply(string registerId, CloudCounters cloud)
        {
            using (var txn = _db.BeginTransaction())
            {
                try
                {
                    var counters = new CounterRepository(_db);

                    // KLR comes from cloud sales and from the SALE lines in stock_movements.
                    long klr = Math.Max(cloud.MaxReceiptSequence ?? 0, 0);
                    if (cloud.MaxDocumentSequences != null
                        && cloud.MaxDocumentSequences.TryGetValue(Numbering.ReceiptPrefix, out long klrFromMovements))
                        klr = Math.Max(klr, klrFromMovements);
                    RaiseCounter(counters, Numbering.ReceiptPrefix, registerId, klr);

                    if (cloud.MaxDocumentSequences != null)
                        foreach (var kv in cloud.MaxDocumentSequences)
                            if (kv.Key != Numbering.ReceiptPrefix)
                                RaiseCounter(counters, kv.Key, registerId, kv.Value);

                    if (cloud.MaxPosMovementId.HasValue)
                        RaiseStockIdFloor(registerId, cloud.MaxPosMovementId.Value);

                    if (cloud.MaxDashboardMovementId.HasValue
                        && cloud.MaxDashboardMovementId.Value >= StockMovementRepository.DashboardIdFloor)
                        RaiseConfig(PosRequestApplier.MovementIdSeqKey, cloud.MaxDashboardMovementId.Value + 1);

                    // The next shift id continues above the cloud's. The shift PUSH watermark is
                    // deliberately NOT raised: a shift opened before this first reconcile (ids
                    // restarting at 1) must still be read, pushed, refused by the identity guard
                    // and recorded in cloud_push_conflicts_shifts, not silently skipped.
                    if (cloud.MaxShiftId.HasValue)
                        RaiseConfig(ShiftRepository.IdFloorKey, cloud.MaxShiftId.Value);

                    if (cloud.PosCutoverError != null)
                        _logger?.LogWarning("pos_cutover_date could not be read from the cloud ({Error}); cost engine flag left as is, all counters were still reconciled",
                            cloud.PosCutoverError);
                    else
                        ApplyCutover(cloud.PosCutoverDate);
                    txn.Commit();
                }
                catch
                {
                    txn.Rollback();
                    throw;
                }
            }
        }

        private void RaiseCounter(CounterRepository counters, string prefix, string registerId, long sequence)
        {
            if (sequence <= 0) return;
            if (sequence > int.MaxValue)
                throw new InvalidOperationException("cloud " + prefix + " sequence " + sequence + " does not fit the counter");
            if (counters.RaiseTo(prefix, registerId, (int)sequence))
                _logger?.LogWarning("Counter {Prefix}-{Register} raised to {Value} (the cloud already holds numbers up to it)",
                    prefix, registerId, sequence);
        }

        // The floor only means something inside this register's sub-range (the allocator
        // ignores a stored value outside it). A stored value from another range (the till
        // was re-paired) is replaced, never kept as if it covered this range.
        private void RaiseStockIdFloor(string registerId, long cloudMax)
        {
            PosIdRange.TryForRegister(registerId, out long lo, out long hi);
            if (cloudMax <= lo || cloudMax > hi)
            {
                _logger?.LogWarning("Cloud stock movement id {Id} is outside this register's range ({Lo}..{Hi}); ignored", cloudMax, lo, hi);
                return;
            }
            long current = long.TryParse(_config.Get(StockMovementRepository.PosIdFloorKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
            bool currentCounts = current > lo && current <= hi;
            if (currentCounts && current >= cloudMax) return;
            _config.Set(StockMovementRepository.PosIdFloorKey, cloudMax.ToString(CultureInfo.InvariantCulture));
            _logger?.LogWarning("{Key} raised from {Old} to {New} (the cloud already holds ids up to it)",
                StockMovementRepository.PosIdFloorKey, current, cloudMax);
        }

        // Raise-only: a stored value at or above `value` is kept.
        private void RaiseConfig(string key, long value)
        {
            if (value <= 0) return;
            long current = long.TryParse(_config.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
            if (value > current)
            {
                _config.Set(key, value.ToString(CultureInfo.InvariantCulture));
                _logger?.LogWarning("{Key} raised from {Old} to {New} (the cloud already holds ids up to it)", key, current, value);
            }
        }

        // Once the store's cutover date is reached the POS cost engine owns cost_price.
        // Never turns the flag off; an unreadable date is ignored (never guessed).
        private void ApplyCutover(string cutover)
        {
            if (string.IsNullOrWhiteSpace(cutover)) return;
            if (!DateTime.TryParseExact(cutover.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                _logger?.LogWarning("pos_cutover_date '{Value}' is not a yyyy-MM-dd date; cost engine flag left as is", cutover);
                return;
            }
            DateTime storeToday = (_clock.UtcNow + StoreTimeZone.Offset).Date;
            if (date.Date > storeToday) return;
            if (string.Equals(_config.Get(InventoryService.CostEngineOwnsCostPriceKey), "true", StringComparison.OrdinalIgnoreCase)) return;
            _config.Set(InventoryService.CostEngineOwnsCostPriceKey, "true");
            _logger?.LogWarning("pos_cutover_date {Date} reached: {Key} set to true", cutover, InventoryService.CostEngineOwnsCostPriceKey);
        }
    }
}
