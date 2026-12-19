using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kasir.CloudSync.Pull
{
    // Supabase side of the pull: pending pos_stock_requests for the hub, and the
    // applied_at mark. PostgresPosRequestSource is the Npgsql implementation (the
    // worker's service-role connection, ARCH-PV2); tests use an in-memory one.
    public interface IPosRequestSource
    {
        // Rows with applied_at IS NULL, failed_at IS NULL and target_register IN ('hub','ALL'), oldest
        // first (PosRequestKinds.ApplyOrder), at most `limit`.
        Task<IReadOnlyList<PosStockRequest>> FetchPendingAsync(int limit, CancellationToken ct);

        // The newest applied (not failed) PRICE_CHANGE of every product, one request each, for the hub
        // ('hub' or 'ALL'), paired with the price the website holds for that product right now (its
        // products.price). A change comes back when its own new_price IS that price (what the
        // website says each price became, and only while that is still true), or when the product
        // also has a PRICE_CHANGE still waiting (HasPendingChange): its price is not settled until
        // that one is applied or refused. No age bound: it runs once per restore. `productCodes`
        // limits the answer to those products (null = every product). PullService uses it after a
        // restore from a cloud snapshot, to bring the till's prices up to the website's.
        Task<IReadOnlyList<PriceCatchUpItem>> FetchLatestAppliedPriceChangesAsync(
            IReadOnlyCollection<string> productCodes, CancellationToken ct);

        // Sets applied_at / applied_by_register if still unset, and applied_outcome when the
        // till says it wrote nothing for a PRICE_CHANGE ('superseded', 'same_price'; null
        // otherwise). False when the row was already marked (or is gone); throws on a
        // connection failure.
        Task<bool> MarkAppliedAsync(Guid id, string registerId, DateTimeOffset appliedAt, string outcome, CancellationToken ct);

        // Sets failed_at / failed_reason / failed_by_register (dashboard 0072) on a
        // request the hub rejects for good, if still pending; a failed row is no longer
        // fetched. False when the row was already applied / failed (or is gone).
        Task<bool> MarkFailedAsync(Guid id, string registerId, DateTimeOffset failedAt, string reason, CancellationToken ct);
    }

    // One product's newest applied price change and the price the website holds for it now.
    public sealed class PriceCatchUpItem
    {
        public PosStockRequest Request { get; set; }
        public long WebsitePrice { get; set; }
        // The product has another PRICE_CHANGE for this hub that is neither applied nor refused yet. If
        // the website refuses it, the price goes back to this change's price, so it is looked at again.
        public bool HasPendingChange { get; set; }
    }
}
