using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace Kasir.CloudSync.Pull
{
    public sealed class PostgresPosRequestSource : IPosRequestSource
    {
        // Targets the hub applies (single-hub-applicant model, OB-12). NEW_PRODUCT rows
        // come first so a batch limit never leaves a product behind the receipt / count
        // that needs it (PosRequestKinds.ApplyOrder, D21).
        //
        // The kinds this build applies come before any other kind (a newer dashboard may queue
        // kinds an older till does not know): a pile of those stays pending but cannot fill the
        // batch and starve the requests that can be applied.
        internal static readonly string PendingSql =
            @"SELECT id, request_kind, idempotency_key, product_code, qty, unit_cost,
                     vendor_code, doc_no, target_register, payload::text, happened_at, created_at
              FROM pos_stock_requests
              WHERE applied_at IS NULL AND failed_at IS NULL AND target_register IN ('hub', 'ALL')
              ORDER BY (request_kind IN (" + string.Join(", ", PosRequestKinds.All.Select(k => "'" + k + "'")) + @")) DESC,
                       (request_kind = 'NEW_PRODUCT') DESC,
                       created_at ASC,
                       CASE request_kind
                         WHEN 'NEW_PRODUCT' THEN 0 WHEN 'PRODUCT_STATUS' THEN 1 WHEN 'PRODUCT_PACK' THEN 1 WHEN 'PRICE_CHANGE' THEN 1
                         WHEN 'BARCODE_LINK' THEN 2 WHEN 'PURCHASE' THEN 3
                         WHEN 'RETURN_OUT' THEN 4 WHEN 'OPNAME' THEN 5
                         WHEN 'VENDOR_BILL' THEN 6 ELSE 9 END ASC,
                       id ASC
              LIMIT @limit";

        internal const string MarkSql =
            @"UPDATE pos_stock_requests
              SET applied_at = @at, applied_by_register = @reg
              WHERE id = @id AND applied_at IS NULL AND failed_at IS NULL";

        // Only for a PRICE_CHANGE the till applied without writing a price (dashboard 0095
        // applied_outcome); every other mark keeps the statement above, which works on a
        // dashboard that does not have the column yet.
        internal const string MarkWithOutcomeSql =
            @"UPDATE pos_stock_requests
              SET applied_at = @at, applied_by_register = @reg, applied_outcome = @outcome
              WHERE id = @id AND applied_at IS NULL AND failed_at IS NULL";

        // The newest applied PRICE_CHANGE of every product (key order = change order), kept while its
        // new_price is what the website holds for the product now (products.price), or while the
        // product has a PRICE_CHANGE still waiting for this hub (has_pending): the price a till
        // restored from an older snapshot must be brought to. A product the website has moved on
        // from (a refused one put back, a newer one applied) returns nothing. No age bound: the
        // query runs once per restore; it reads only the PRICE_CHANGE rows of the request queue (the
        // unique (request_kind, idempotency_key) index; one row per website price change) and joins products.
        // @codes (when not null) limits it to the products a retry still needs.
        internal const string LatestAppliedPriceChangesSql =
            @"SELECT x.id, x.request_kind, x.idempotency_key, x.product_code, x.qty, x.unit_cost,
                     x.vendor_code, x.doc_no, x.target_register, x.payload_text, x.happened_at, x.created_at,
                     x.price, x.has_pending
              FROM (
                SELECT l.id, l.request_kind, l.idempotency_key, l.product_code, l.qty, l.unit_cost,
                       l.vendor_code, l.doc_no, l.target_register, l.payload::text AS payload_text,
                       l.happened_at, l.created_at, p.price,
                       (p.price = CASE WHEN l.payload->>'new_price' ~ '^[0-9]{1,18}$'
                                       THEN (l.payload->>'new_price')::bigint END) AS is_current,
                       EXISTS (SELECT 1 FROM pos_stock_requests q
                               WHERE q.request_kind = 'PRICE_CHANGE' AND q.product_code = l.product_code
                                 AND q.applied_at IS NULL AND q.failed_at IS NULL
                                 AND q.target_register IN ('hub', 'ALL')) AS has_pending
                FROM (
                  SELECT DISTINCT ON (product_code)
                         id, request_kind, idempotency_key, product_code, qty, unit_cost,
                         vendor_code, doc_no, target_register, payload, happened_at, created_at
                  FROM pos_stock_requests
                  WHERE request_kind = 'PRICE_CHANGE' AND applied_at IS NOT NULL AND failed_at IS NULL
                    AND target_register IN ('hub', 'ALL') AND product_code IS NOT NULL
                    AND (@codes::text[] IS NULL OR product_code = ANY(@codes::text[]))
                  ORDER BY product_code, idempotency_key DESC
                ) l
                JOIN products p ON p.product_code = l.product_code
              ) x
              WHERE x.is_current OR x.has_pending
              ORDER BY x.idempotency_key";

        // failed_reason is plain text for the dashboard; capped so a long message
        // never fails the mark.
        internal const int MaxFailedReasonLength = 500;

        internal const string MarkFailedSql =
            @"UPDATE pos_stock_requests
              SET failed_at = @at, failed_reason = @reason, failed_by_register = @reg
              WHERE id = @id AND applied_at IS NULL AND failed_at IS NULL";

        private readonly string _connectionString;

        public PostgresPosRequestSource(string connectionString)
        {
            _connectionString = connectionString;
        }

        public async Task<IReadOnlyList<PosStockRequest>> FetchPendingAsync(int limit, CancellationToken ct)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = PendingSql;
            cmd.Parameters.AddWithValue("@limit", limit);
            return await ReadRequestsAsync(cmd, ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<PriceCatchUpItem>> FetchLatestAppliedPriceChangesAsync(
            IReadOnlyCollection<string> productCodes, CancellationToken ct)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = LatestAppliedPriceChangesSql;
            cmd.Parameters.Add(new NpgsqlParameter("@codes", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = productCodes == null ? (object)DBNull.Value : productCodes.ToArray()
            });
            var rows = new List<PriceCatchUpItem>();
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(new PriceCatchUpItem
                {
                    Request = ReadRequest(r),
                    WebsitePrice = Convert.ToInt64(r.GetValue(12)),
                    HasPendingChange = r.GetBoolean(13)
                });
            return rows;
        }

        private static async Task<IReadOnlyList<PosStockRequest>> ReadRequestsAsync(NpgsqlCommand cmd, CancellationToken ct)
        {
            var list = new List<PosStockRequest>();
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                list.Add(ReadRequest(r));
            return list;
        }

        private static PosStockRequest ReadRequest(NpgsqlDataReader r)
        {
            return new PosStockRequest
            {
                Id = r.GetGuid(0),
                RequestKind = r.GetString(1),
                IdempotencyKey = r.GetString(2),
                ProductCode = r.IsDBNull(3) ? null : r.GetString(3),
                Qty = r.IsDBNull(4) ? (long?)null : Convert.ToInt64(r.GetValue(4)),
                UnitCost = r.IsDBNull(5) ? (long?)null : Convert.ToInt64(r.GetValue(5)),
                VendorCode = r.IsDBNull(6) ? null : r.GetString(6),
                DocNo = r.IsDBNull(7) ? null : r.GetString(7),
                TargetRegister = r.IsDBNull(8) ? null : r.GetString(8),
                PayloadJson = r.IsDBNull(9) ? null : r.GetString(9),
                HappenedAt = r.GetFieldValue<DateTimeOffset>(10),
                CreatedAt = r.GetFieldValue<DateTimeOffset>(11)
            };
        }

        public async Task<bool> MarkAppliedAsync(Guid id, string registerId, DateTimeOffset appliedAt, string outcome, CancellationToken ct)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = outcome == null ? MarkSql : MarkWithOutcomeSql;
            if (outcome != null) cmd.Parameters.AddWithValue("@outcome", outcome);
            cmd.Parameters.Add(new NpgsqlParameter("@at", NpgsqlDbType.TimestampTz) { Value = appliedAt.ToUniversalTime() });
            cmd.Parameters.AddWithValue("@reg", registerId ?? "");
            cmd.Parameters.AddWithValue("@id", id);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }

        public async Task<bool> MarkFailedAsync(Guid id, string registerId, DateTimeOffset failedAt, string reason, CancellationToken ct)
        {
            string why = reason ?? "";
            if (why.Length > MaxFailedReasonLength) why = why.Substring(0, MaxFailedReasonLength);
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = MarkFailedSql;
            cmd.Parameters.Add(new NpgsqlParameter("@at", NpgsqlDbType.TimestampTz) { Value = failedAt.ToUniversalTime() });
            cmd.Parameters.AddWithValue("@reason", why);
            cmd.Parameters.AddWithValue("@reg", registerId ?? "");
            cmd.Parameters.AddWithValue("@id", id);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
    }
}
