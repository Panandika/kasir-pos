using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Pull;

namespace Kasir.CloudSync.Tests.TestHelpers
{
    // Stand-in for Supabase pos_stock_requests with the same filter and order as
    // PostgresPosRequestSource. FailFetch / FailMarks simulate a dropped link.
    public sealed class InMemoryPosRequestSource : IPosRequestSource
    {
        public sealed class Row
        {
            public PosStockRequest Request;
            public DateTimeOffset? AppliedAt;
            public string AppliedBy;
            public string AppliedOutcome;
            public int MarkCalls;
            public DateTimeOffset? FailedAt;
            public string FailedReason;
            public string FailedBy;
        }

        public List<Row> Rows { get; } = new List<Row>();
        public bool FailFetch { get; set; }
        public int FailMarks { get; set; }
        public int FetchCalls { get; private set; }
        public int FailFailedMarks { get; set; }
        public bool FailFetchApplied { get; set; }
        public int FetchAppliedCalls { get; private set; }

        public PosStockRequest Add(PosStockRequest r)
        {
            if (r.Id == Guid.Empty) r.Id = Guid.NewGuid();
            if (r.TargetRegister == null) r.TargetRegister = "ALL";
            if (Rows.Any(x => x.Request.RequestKind == r.RequestKind && x.Request.IdempotencyKey == r.IdempotencyKey))
                throw new InvalidOperationException("UNIQUE (request_kind, idempotency_key) violated");
            Rows.Add(new Row { Request = r });
            return r;
        }

        public Row RowOf(Guid id) => Rows.Single(x => x.Request.Id == id);

        public Task<IReadOnlyList<PosStockRequest>> FetchPendingAsync(int limit, CancellationToken ct)
        {
            FetchCalls++;
            if (FailFetch) throw new TimeoutException("connection to Supabase lost");
            IReadOnlyList<PosStockRequest> list = Rows
                .Where(x => x.AppliedAt == null && x.FailedAt == null
                            && (x.Request.TargetRegister == "hub" || x.Request.TargetRegister == "ALL"))
                .Select(x => x.Request)
                .OrderBy(x => x, PosRequestKinds.ApplyOrder)
                .Take(limit)
                .ToList();
            return Task.FromResult(list);
        }

        // What the website's products.price holds, by product code (the join of the real query). A
        // product without an entry is not on the website, so none of its changes come back.
        public Dictionary<string, long> WebsitePrices { get; } = new Dictionary<string, long>(StringComparer.Ordinal);
        public IReadOnlyCollection<string> LastCodes { get; private set; }

        // Same rule as PostgresPosRequestSource.LatestAppliedPriceChangesSql: the newest applied (not
        // failed) PRICE_CHANGE of each product, by key order, kept while its new_price is the price the
        // website holds now or while the product has a PRICE_CHANGE neither applied nor failed, limited
        // to the product codes.
        public Task<IReadOnlyList<PriceCatchUpItem>> FetchLatestAppliedPriceChangesAsync(
            IReadOnlyCollection<string> productCodes, CancellationToken ct)
        {
            FetchAppliedCalls++;
            LastCodes = productCodes;
            if (FailFetchApplied) throw new TimeoutException("connection to Supabase lost");
            bool ForHub(Row x) => x.Request.RequestKind == PosRequestKinds.PriceChange && x.Request.ProductCode != null
                                    && (x.Request.TargetRegister == "hub" || x.Request.TargetRegister == "ALL");
            IReadOnlyList<PriceCatchUpItem> list = Rows
                .Where(x => ForHub(x) && x.AppliedAt != null && x.FailedAt == null
                            && (productCodes == null || productCodes.Contains(x.Request.ProductCode)))
                .GroupBy(x => x.Request.ProductCode)
                .Select(g => g.OrderByDescending(x => x.Request.IdempotencyKey, StringComparer.Ordinal).First().Request)
                .Select(r => new
                {
                    Request = r,
                    NewPrice = NewPriceOf(r),
                    Pending = Rows.Any(q => ForHub(q) && q.Request.ProductCode == r.ProductCode && q.AppliedAt == null && q.FailedAt == null)
                })
                .Where(x => WebsitePrices.TryGetValue(x.Request.ProductCode, out var now)
                            && ((x.NewPrice != null && now == x.NewPrice) || x.Pending))
                .Select(x => new PriceCatchUpItem
                {
                    Request = x.Request, WebsitePrice = WebsitePrices[x.Request.ProductCode], HasPendingChange = x.Pending
                })
                .ToList();
            return Task.FromResult(list);
        }

        private static long? NewPriceOf(PosStockRequest r)
        {
            try
            {
                var t = Newtonsoft.Json.Linq.JObject.Parse(r.PayloadJson ?? "{}")["new_price"];
                return t != null && t.Type == Newtonsoft.Json.Linq.JTokenType.Integer ? t.ToObject<long>() : (long?)null;
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return null;
            }
        }

        public Task<bool> MarkAppliedAsync(Guid id, string registerId, DateTimeOffset appliedAt, string outcome, CancellationToken ct)
        {
            if (FailMarks > 0)
            {
                FailMarks--;
                throw new TimeoutException("connection to Supabase lost");
            }
            var row = Rows.SingleOrDefault(x => x.Request.Id == id);
            if (row == null) return Task.FromResult(false);
            row.MarkCalls++;
            if (row.AppliedAt != null) return Task.FromResult(false);
            row.AppliedAt = appliedAt;
            row.AppliedBy = registerId;
            row.AppliedOutcome = outcome;
            return Task.FromResult(true);
        }

        public Task<bool> MarkFailedAsync(Guid id, string registerId, DateTimeOffset failedAt, string reason, CancellationToken ct)
        {
            if (FailFailedMarks > 0)
            {
                FailFailedMarks--;
                throw new TimeoutException("connection to Supabase lost");
            }
            var row = Rows.SingleOrDefault(x => x.Request.Id == id);
            if (row == null || row.AppliedAt != null || row.FailedAt != null) return Task.FromResult(false);
            row.FailedAt = failedAt;
            row.FailedReason = reason;
            row.FailedBy = registerId;
            return Task.FromResult(true);
        }
    }
}
