using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Pull
{
    // WP-04: Supabase -> hub pull step of the CloudSync tick. Polls
    // pos_stock_requests (applied_at IS NULL, target_register 'hub' or 'ALL'), applies
    // each locally through PosRequestApplier, then marks it applied in Supabase.
    //
    // Exactly-once: the local apply and its applied_requests row commit in one SQLite
    // transaction; the Supabase mark comes after. If the mark fails (network drop),
    // the request is fetched again next tick, found in applied_requests, and only
    // re-marked - never applied twice.
    //
    // Order: every NEW_PRODUCT first, then created_at, then kind priority
    // (PosRequestKinds.ApplyOrder). A stock request on a dashboard 'NP' code is deferred
    // until that code's NEW_PRODUCT is applied on this hub (D21). A request
    // that cannot be applied stays pending (logged, retried every tick) and every
    // later stock-moving request (OPNAME / PURCHASE / RETURN_OUT) for the SAME product
    // is held back for this tick, so an OPNAME never compares against on-hand that is
    // missing an earlier failed PURCHASE. NEW_PRODUCT / PRODUCT_STATUS still run (a
    // NEW_PRODUCT is what a deferred PURCHASE is waiting for). Other products carry on.
    //
    // A request the applier REJECTS for good (PosRequestApplyException.Rejected: an
    // OPNAME / PURCHASE / RETURN_OUT on a non-stock code, K1/K4) is marked failed in
    // Supabase with its reason (failed_at, dashboard 0072) and is not fetched again.
    // It wrote nothing, so later requests for the product are not held back. A failed
    // failed-mark is logged and retried next tick (the reject repeats; nothing to undo).
    //
    // A request_kind this build does not know (a newer dashboard than till) is skipped: left
    // pending exactly as it is (not applied, not marked failed), it holds nothing back (the
    // other requests of its product carry on) and is logged once per kind, not every tick. The
    // fetch lists the kinds this build knows first, so such rows cannot fill the batch.
    //
    // After a restore from a cloud snapshot (CloudSnapshotRestorer leaves PriceCatchUpPendingKey in
    // config) the first ticks bring prices up to the website's before the first fetch. The restored
    // database holds the website's prices as of the snapshot, an empty applied_requests, and no
    // price_history; a price change the website applied after that is never fetched again, so
    // without this the till would keep the old price for good. For every product whose newest applied
    // change asks for exactly the price the website holds now, the applier (CatchUpPrice) writes that
    // price unless the till already holds it or the price was edited on this till since the restore,
    // and records the change as applied. A product that could not be done this tick (a database
    // busy error, a product not here yet, a newer change of it still waiting on the website) is
    // tried again on the next ticks, at most PriceCatchUpMaxTicks of them; the marker is cleared
    // when all are done or the ticks run out (logged). Without the marker an ordinary start asks
    // the website nothing.
    //
    // A failed fetch or mark throws, so the worker counts the tick as failed and
    // backs off; a request with bad data does not (it would stall the whole pull).
    public sealed class PullService : IPullService
    {
        private readonly SqliteConnection _db;
        private readonly IPosRequestSource _source;
        private readonly PosRequestApplier _applier;
        private readonly ILogger<PullService> _logger;
        private readonly int _batchSize;
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly HashSet<string> _unknownKindsLogged = new HashSet<string>(StringComparer.Ordinal);
        private bool _priceCatchUpDone;
        private int _priceCatchUpTicks;
        // Products still to catch up after a tick that could not do them; null until the first pass.
        private HashSet<string> _priceCatchUpRetry;

        // Config key written by the restore with the restore's local time ("yyyy-MM-dd HH:mm:ss"):
        // the price catch-up is pending until it is cleared. Edits to a price on this till at or
        // after that time are never overwritten by the catch-up.
        public const string PriceCatchUpPendingKey = "price_catchup_pending";
        // Ticks the catch-up may keep retrying the products it could not do.
        internal const int PriceCatchUpMaxTicks = 10;

        public PullService(SqliteConnection db, IPosRequestSource source, ILogger<PullService> logger,
            int batchSize = 200, Func<DateTimeOffset> utcNow = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _applier = new PosRequestApplier(db);
            _logger = logger;
            _batchSize = batchSize > 0 ? batchSize : 200;
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        }

        public PullTickResult LastResult { get; private set; } = new PullTickResult();

        public async Task<int> TickAsync(CancellationToken ct)
        {
            var result = new PullTickResult();
            LastResult = result;

            // Register 99 is the practice till. The website's requests are addressed to the hub
            // or to every register; applying them here would consume real goods receipts and
            // counts and mark them applied, so the real till would never get them. Never pull
            // there, whatever else is switched on.
            if (ProductRepository.IsTestRegister(new ConfigRepository(_db).Get("register_id")))
                return 0;

            await CatchUpPricesAsync(result, ct).ConfigureAwait(false);

            var pending = (await _source.FetchPendingAsync(_batchSize, ct).ConfigureAwait(false))
                .OrderBy(r => r, PosRequestKinds.ApplyOrder)
                .ToList();
            result.Fetched = pending.Count;
            if (pending.Count == 0) return 0;

            string registerId = new ConfigRepository(_db).Get("register_id") ?? "01";
            var heldProducts = new HashSet<string>(StringComparer.Ordinal);

            foreach (var r in pending)
            {
                ct.ThrowIfCancellationRequested();
                if (!PosRequestKinds.IsKnown(r.RequestKind))
                {
                    result.UnknownKind.Add(r.Id);
                    if (_unknownKindsLogged.Add(r.RequestKind ?? ""))
                        _logger?.LogWarning(
                            "Pull: request_kind {Kind} is not known to this build ({Key}); left pending, nothing else is held back. Update this till to apply it",
                            r.RequestKind, r.IdempotencyKey);
                    continue;
                }
                string product = string.IsNullOrWhiteSpace(r.ProductCode) ? null : r.ProductCode.Trim();
                if (product != null && PosRequestKinds.MovesStock(r.RequestKind) && heldProducts.Contains(product))
                {
                    result.HeldBack.Add(r.Id);
                    _logger?.LogWarning("Pull: {Kind} {Key} held back (an earlier request for {Product} failed this tick)",
                        r.RequestKind, r.IdempotencyKey, product);
                    continue;
                }

                ApplyOutcome outcome;
                try
                {
                    outcome = _applier.Apply(r);
                }
                catch (PosRequestApplyException rex) when (rex.Rejected)
                {
                    await MarkRejectedAsync(r, rex.Message, registerId, result, ct).ConfigureAwait(false);
                    // A rejected NEW_PRODUCT: its code is taken here, so nothing that depends
                    // on it may run (the applier also defers those until the product is in).
                    if (product != null && r.RequestKind == PosRequestKinds.NewProduct) heldProducts.Add(product);
                    continue;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    result.Failed.Add(r.Id);
                    if (product != null) heldProducts.Add(product);
                    _logger?.LogError(ex, "Pull: {Kind} {Key} ({Id}) not applied ({Why}); stays pending",
                        r.RequestKind, r.IdempotencyKey, r.Id, NotAppliedReason(ex));
                    continue;
                }

                if (outcome == ApplyOutcome.Applied) result.Applied.Add(r.Id);
                else result.Remarked.Add(r.Id);

                try
                {
                    string note = outcome == ApplyOutcome.Applied ? _applier.LastOutcomeNote : null;
                    await _source.MarkAppliedAsync(r.Id, registerId, _utcNow(), note, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Applied locally (and recorded) but not marked: the next tick re-marks it.
                    result.MarkFailed = true;
                    _logger?.LogError(ex, "Pull: applied {Kind} {Key} locally but could not mark it in Supabase; will re-mark next tick",
                        r.RequestKind, r.IdempotencyKey);
                    throw new PullMarkException(
                        "Marking pos_stock_requests " + r.Id + " applied failed: " + ex.Message, ex);
                }
            }

            if (result.Applied.Count > 0 || result.Failed.Count > 0 || result.Rejected.Count > 0)
                _logger?.LogInformation(
                    "Pull: {Applied} applied, {Remarked} re-marked, {Failed} failed, {Rejected} rejected, {Held} held back of {Fetched}",
                    result.Applied.Count, result.Remarked.Count, result.Failed.Count, result.Rejected.Count,
                    result.HeldBack.Count, result.Fetched);
            return result.Applied.Count;
        }

        // See the class comment. Never fails the tick: a read that fails is tried again next tick.
        private async Task CatchUpPricesAsync(PullTickResult result, CancellationToken ct)
        {
            if (_priceCatchUpDone) return;
            var config = new ConfigRepository(_db);
            string pending;
            try
            {
                pending = config.Get(PriceCatchUpPendingKey);
            }
            catch (SqliteException ex)
            {
                _logger?.LogWarning(ex, "Pull: could not read the price catch-up marker; tried again next tick");
                return;
            }
            if (string.IsNullOrWhiteSpace(pending))
            {
                _priceCatchUpDone = true;
                return;
            }
            if (!DateTime.TryParseExact(pending.Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var restoredAt))
            {
                // Without the restore time an edit made on this till cannot be told from the snapshot.
                _logger?.LogWarning("Pull: price catch-up skipped: the restore time {Marker} is not readable. Check prices on the website against this till", pending);
                FinishPriceCatchUp(config);
                return;
            }

            IReadOnlyList<PriceCatchUpItem> items;
            try
            {
                items = await _source.FetchLatestAppliedPriceChangesAsync(_priceCatchUpRetry, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Pull: could not read the website's latest applied price changes; tried again next tick");
                return;
            }
            _priceCatchUpTicks++;

            var retry = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var r = item.Request;
                try
                {
                    var outcome = _applier.CatchUpPrice(r, item.WebsitePrice, restoredAt);
                    switch (outcome)
                    {
                        case PriceCatchUpOutcome.Applied:
                            result.PriceCatchUp.Add(r.Id);
                            _logger?.LogInformation("Pull: price of {Product} brought to the website's ({Key})", r.ProductCode, r.IdempotencyKey);
                            break;
                        case PriceCatchUpOutcome.EditedOnTill:
                            _logger?.LogWarning("Pull: price of {Product} left as it is: it was edited on this till after the restore, and differs from the website's ({Key})", r.ProductCode, r.IdempotencyKey);
                            break;
                        case PriceCatchUpOutcome.ProductMissing:
                            retry.Add(r.ProductCode.Trim());
                            break;
                        case PriceCatchUpOutcome.WebsiteMovedOn when item.HasPendingChange:
                            // A newer change is still waiting; if the website refuses it, the price goes
                            // back to this one, so it must still be here to be caught up then.
                            retry.Add(r.ProductCode.Trim());
                            break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (!string.IsNullOrWhiteSpace(r.ProductCode)) retry.Add(r.ProductCode.Trim());
                    _logger?.LogWarning("Pull: price catch-up of {Product} ({Key}) not done this tick: {Why}", r.ProductCode, r.IdempotencyKey, ex.Message);
                }
            }

            _priceCatchUpRetry = retry;
            if (retry.Count == 0) FinishPriceCatchUp(config);
            else if (_priceCatchUpTicks >= PriceCatchUpMaxTicks)
            {
                _logger?.LogWarning("Pull: price catch-up gave up on {Count} product(s) after {Ticks} ticks: {Products}. Check these prices against the website",
                    retry.Count, _priceCatchUpTicks, string.Join(", ", retry.OrderBy(c => c, StringComparer.Ordinal).Take(20)));
                FinishPriceCatchUp(config);
            }
        }

        // Done for this start; the marker is cleared so later starts ask nothing. A clear that fails
        // (database busy) is logged: the next start repeats the pass, which writes nothing twice.
        private void FinishPriceCatchUp(ConfigRepository config)
        {
            _priceCatchUpDone = true;
            try
            {
                config.Set(PriceCatchUpPendingKey, "");
            }
            catch (SqliteException ex)
            {
                _logger?.LogWarning(ex, "Pull: could not clear the price catch-up marker; it runs again at the next start");
            }
        }

        // Why a request that threw stays pending. Only a Rejected exception marks the
        // row failed; everything else retries every tick, and the log must say so.
        internal static string NotAppliedReason(Exception ex)
        {
            if (ex is PosRequestApplyException pe)
                return pe.Deferred
                    ? "waiting for a prerequisite"
                    : "invalid data, not marked failed; retries every tick";
            return "error, not marked failed; retries every tick";
        }

        private async Task MarkRejectedAsync(PosStockRequest r, string reason, string registerId, PullTickResult result,
            CancellationToken ct)
        {
            _logger?.LogWarning("Pull: {Kind} {Key} ({Id}) rejected for good: {Reason}",
                r.RequestKind, r.IdempotencyKey, r.Id, reason);
            try
            {
                await _source.MarkFailedAsync(r.Id, registerId, _utcNow(), reason, ct).ConfigureAwait(false);
                result.Rejected.Add(r.Id);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Nothing was written locally; the request is fetched and rejected again next tick.
                result.Failed.Add(r.Id);
                _logger?.LogError(ex, "Pull: could not mark {Kind} {Key} failed in Supabase; stays pending",
                    r.RequestKind, r.IdempotencyKey);
            }
        }
    }

    public sealed class PullTickResult
    {
        public int Fetched { get; set; }
        public List<Guid> Applied { get; } = new List<Guid>();
        // Already applied locally by an earlier tick; only the Supabase mark was redone.
        public List<Guid> Remarked { get; } = new List<Guid>();
        public List<Guid> Failed { get; } = new List<Guid>();
        // Rejected for good and marked failed in Supabase (failed_at, dashboard 0072).
        public List<Guid> Rejected { get; } = new List<Guid>();
        public List<Guid> HeldBack { get; } = new List<Guid>();
        // A request_kind this build does not know: skipped, left pending, nothing held back.
        public List<Guid> UnknownKind { get; } = new List<Guid>();
        // Prices the post-restore catch-up wrote (the request ids of the changes brought in).
        public List<Guid> PriceCatchUp { get; } = new List<Guid>();
        public bool MarkFailed { get; set; }
    }

    public sealed class PullMarkException : Exception
    {
        public PullMarkException(string message, Exception inner) : base(message, inner) { }
    }
}
