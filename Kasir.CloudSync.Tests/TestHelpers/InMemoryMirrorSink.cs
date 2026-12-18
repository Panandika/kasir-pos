using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Generation;
using Kasir.CloudSync.Sinks;

namespace Kasir.CloudSync.Tests.TestHelpers
{
    // Cloud mirror stand-in: one dictionary per table keyed by the mapping's primary
    // key, with the same upsert semantics as GenericSink (including the guarded
    // UpsertMatchingAsync). FailNext makes the next call throw like a dropped link.
    // Like Postgres (21000), a batch that holds one primary key twice is rejected.
    public sealed class InMemoryMirrorSink : IMirrorSink
    {
        public Dictionary<string, Dictionary<string, IDictionary<string, object>>> Tables { get; } =
            new Dictionary<string, Dictionary<string, IDictionary<string, object>>>();

        public int Calls { get; private set; }
        public List<int> BatchSizes { get; } = new List<int>();
        public bool FailNext { get; set; }

        public Dictionary<string, IDictionary<string, object>> Table(string name)
        {
            if (!Tables.TryGetValue(name, out var t))
            {
                t = new Dictionary<string, IDictionary<string, object>>();
                Tables[name] = t;
            }
            return t;
        }

        private static string Key(TableMapping m, IDictionary<string, object> row) =>
            string.Join("|", m.PrimaryKeyColumns.Select(c => Convert.ToString(row[c])));

        private static void RejectDuplicateKeys(TableMapping m, IReadOnlyCollection<IDictionary<string, object>> rows)
        {
            var seen = new HashSet<string>();
            foreach (var r in rows)
                if (!seen.Add(Key(m, r)))
                    throw new InvalidOperationException(
                        "21000: ON CONFLICT DO UPDATE command cannot affect row a second time (" + m.TableName + " " + Key(m, r) + ")");
        }

        private void Enter(int count)
        {
            Calls++;
            BatchSizes.Add(count);
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("simulated Supabase outage");
            }
        }

        public Task<int> UpsertAsync(TableMapping mapping, IReadOnlyCollection<IDictionary<string, object>> rows, CancellationToken ct)
        {
            Enter(rows.Count);
            RejectDuplicateKeys(mapping, rows);
            var t = Table(mapping.TableName);
            foreach (var r in rows) t[Key(mapping, r)] = new Dictionary<string, object>(r);
            return Task.FromResult(rows.Count);
        }

        // Runs inside every UpsertMatchingAsync call after the call was accepted (before the rows are
        // evaluated): lets a test change local state at the moment the cloud is being asked.
        public Action OnUpsertMatching { get; set; }

        public Task<IReadOnlyCollection<long>> UpsertMatchingAsync(TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows, IReadOnlyList<string> identityColumns,
            string returningColumn, CancellationToken ct)
        {
            Enter(rows.Count);
            OnUpsertMatching?.Invoke();
            RejectDuplicateKeys(mapping, rows);
            var t = Table(mapping.TableName);
            var written = new List<long>();
            foreach (var r in rows)
            {
                string k = Key(mapping, r);
                if (t.TryGetValue(k, out var existing)
                    && identityColumns.Any(c => !Equals(existing.TryGetValue(c, out var v) ? v : null, r[c])))
                    continue; // a different row holds this key
                t[k] = new Dictionary<string, object>(r);
                written.Add(Convert.ToInt64(r[returningColumn]));
            }
            return Task.FromResult<IReadOnlyCollection<long>>(written);
        }

        // Same semantics as GenericSink.UpsertGuardedAsync: a row whose key is held by a
        // different record (identity columns differ) is left untouched and reported.
        public Task<IReadOnlyCollection<string>> UpsertGuardedAsync(TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows, IReadOnlyList<string> identityColumns,
            CancellationToken ct)
        {
            Enter(rows.Count);
            RejectDuplicateKeys(mapping, rows);
            var t = Table(mapping.TableName);
            var refused = new List<string>();
            foreach (var r in rows)
            {
                string k = Key(mapping, r);
                if (t.TryGetValue(k, out var existing)
                    && identityColumns.Any(c => !Equals(existing.TryGetValue(c, out var v) ? v : null, r[c])))
                {
                    refused.Add(k);
                    continue;
                }
                t[k] = new Dictionary<string, object>(r);
            }
            return Task.FromResult<IReadOnlyCollection<string>>(refused);
        }
        // ---- whole-sale upload (header + lines, one "transaction" per sale) ----

        // The cloud sequence behind sale_items.id (dashboard 0093 starts above 1e12).
        public const long FirstLineId = 1_000_000_000_001L;
        public long NextLineId { get; set; } = FirstLineId;

        // Product codes the stand-in cloud rejects (like the FK to products): the sale is
        // rolled back whole and reported Rejected.
        public HashSet<string> RejectedProducts { get; } = new HashSet<string>();

        // Throws after this many sales completed, like a link that drops mid-batch.
        public int? FailAfterSales { get; set; }

        public int LineInsertStatements { get; private set; }
        public int UploadSalesCalls { get; private set; }

        // The database role lacks a privilege (SQLSTATE 42501): the whole upload call throws.
        public string PermissionDeniedMessage { get; set; }

        public Task UploadSalesAsync(TableMapping headerMapping, TableMapping lineMapping,
            IReadOnlyList<SaleUpload> sales, IReadOnlyList<string> identityColumns,
            Action<SaleUploadResult> onResult, CancellationToken ct)
        {
            UploadSalesCalls++;
            Enter(sales.Count);
            if (PermissionDeniedMessage != null)
                throw new CloudPermissionException(PermissionDeniedMessage, new InvalidOperationException("42501"));
            var headers = Table(headerMapping.TableName);
            var lines = Table(lineMapping.TableName);
            int completed = 0;
            foreach (var sale in sales)
            {
                if (FailAfterSales.HasValue && completed >= FailAfterSales.Value)
                    throw new InvalidOperationException("simulated Supabase outage mid-batch");

                string key = Key(headerMapping, sale.Header);
                if (headers.TryGetValue(key, out var existing)
                    && identityColumns.Any(c => !Equals(existing.TryGetValue(c, out var v) ? v : null, sale.Header[c])))
                {
                    onResult(new SaleUploadResult
                    {
                        JournalNo = sale.JournalNo, Outcome = SaleUploadOutcome.Refused, Refusal = SaleRefusal.Header
                    });
                    completed++;
                    continue;
                }
                if (sale.Lines.Any(l => RejectedProducts.Contains(Convert.ToString(l["product_code"]))))
                {
                    onResult(new SaleUploadResult
                    {
                        JournalNo = sale.JournalNo, Outcome = SaleUploadOutcome.Rejected,
                        Error = "23503: fk_sale_items_product"
                    });
                    completed++;
                    continue;
                }

                var cloudLines = lines.Values
                    .Where(l => Convert.ToString(l["journal_no"]) == sale.JournalNo)
                    .OrderBy(l => Convert.ToInt64(l["id"]))
                    .ToList();
                bool same = cloudLines.Count == sale.Lines.Count
                    && cloudLines.Zip(sale.Lines, (c, l) =>
                        SaleUploadShape.LineCompareColumns.All(col => Equals(c[col], l[col]))).All(x => x);
                // Insert-once, like GenericSink: no cloud lines -> insert; same -> nothing; else the
                // whole sale (header included) is refused and nothing is written.
                if (sale.Lines.Count > 0 && cloudLines.Count > 0 && !same)
                {
                    onResult(new SaleUploadResult
                    {
                        JournalNo = sale.JournalNo, Outcome = SaleUploadOutcome.Refused, Refusal = SaleRefusal.Lines
                    });
                    completed++;
                    continue;
                }

                headers[key] = new Dictionary<string, object>(sale.Header);
                bool insert = sale.Lines.Count > 0 && cloudLines.Count == 0;
                if (insert)
                {
                    LineInsertStatements++;
                    foreach (var l in sale.Lines)
                    {
                        long id = NextLineId++;
                        var row = new Dictionary<string, object>(l) { ["id"] = id };
                        lines[id.ToString()] = row;
                    }
                }
                onResult(new SaleUploadResult { JournalNo = sale.JournalNo, Outcome = SaleUploadOutcome.Written, LinesInserted = insert });
                completed++;
            }
            return Task.CompletedTask;
        }
    }
}
