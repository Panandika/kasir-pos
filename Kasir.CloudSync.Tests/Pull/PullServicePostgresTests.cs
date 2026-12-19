using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Pull
{
    // WP-04 acceptance against a real (LOCAL) Supabase Postgres: requests written to
    // pos_stock_requests reach kasir.db through PostgresPosRequestSource, are applied
    // once and are marked applied in Postgres.
    //
    // [Explicit]: needs a LOCAL database, e.g. `supabase start` in sinar-makmur-dashboard:
    //   export KASIR_CLOUDSYNC_TEST_PG="Host=127.0.0.1;Port=54322;Database=postgres;Username=postgres;Password=postgres"
    //   dotnet test Kasir.CloudSync.Tests --filter "FullyQualifiedName~PullServicePostgresTests"
    // Each test runs in its own throw-away schema. pos_stock_requests is cloned from
    // public (the real dashboard 0066 shape, LIKE ... INCLUDING ALL) when the local
    // stack has it, else created from pos_stock_requests.fixture.sql (RALPLAN 4.1).
    // public is never written. Refuses non-local hosts. WP-11b re-runs this once the
    // dashboard migration is applied locally, so the clone path is exercised.
    [TestFixture]
    [Explicit("Needs a local Postgres via KASIR_CLOUDSYNC_TEST_PG")]
    public class PullServicePostgresTests
    {
        private string _baseConn;
        private string _schema;
        private string _conn;
        private SqliteConnection _db;
        private bool _clonedFromPublic;

        [SetUp]
        public async Task SetUp()
        {
            _baseConn = Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_TEST_PG");
            if (string.IsNullOrWhiteSpace(_baseConn)) Assert.Ignore("KASIR_CLOUDSYNC_TEST_PG not set");
            var csb = new NpgsqlConnectionStringBuilder(_baseConn);
            if (csb.Host != "localhost" && csb.Host != "127.0.0.1") Assert.Ignore("refusing non-local host " + csb.Host);

            _schema = "wp04_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            csb.SearchPath = _schema;
            _conn = csb.ToString();

            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"CREATE SCHEMA {_schema};");
            _clonedFromPublic = Convert.ToBoolean(await ScalarAsync(pg,
                "SELECT to_regclass('public.pos_stock_requests') IS NOT NULL;"));
            if (_clonedFromPublic)
            {
                await ExecAsync(pg, $"CREATE TABLE {_schema}.pos_stock_requests (LIKE public.pos_stock_requests INCLUDING ALL);");
            }
            else
            {
                string fixture = Path.Combine(TestContext.CurrentContext.TestDirectory,
                    "..", "..", "..", "Pull", "pos_stock_requests.fixture.sql");
                await ExecAsync(pg, $"SET search_path TO {_schema}; " + File.ReadAllText(fixture) + " RESET search_path;");
            }
            // The catch-up query joins the website's products for the price it holds now; only the two columns it reads.
            await ExecAsync(pg, $"CREATE TABLE {_schema}.products (product_code TEXT PRIMARY KEY, price BIGINT NOT NULL DEFAULT 0);");
            TestContext.Progress.WriteLine("pos_stock_requests shape: " + (_clonedFromPublic ? "public (dashboard migration)" : "fixture"));

            _db = TestDb.Create();
            var cfg = new ConfigRepository(_db);
            cfg.Set("register_id", "01");
            cfg.Set(InventoryService.CostEngineOwnsCostPriceKey, "true");
            foreach (var code in new[] { "P001", "P002" })
            {
                new ProductRepository(_db).InsertFromSystem(new Product
                {
                    ProductCode = code, Name = code, Price = 500000, CostPrice = 300000,
                    Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
                });
            }
            Exec(@"INSERT INTO stock_movements (product_code, journal_no, movement_type, doc_date, period_code, qty_in, changed_at)
                   VALUES ('P001', 'GSMRY-2609', 'PURCHASE', '2026-09-30', '202609', 5000, '2026-09-30 20:00:00')");
        }

        [TearDown]
        public async Task TearDown()
        {
            _db?.Close();
            _db?.Dispose();
            if (_schema == null || string.IsNullOrWhiteSpace(_baseConn)) return;
            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"DROP SCHEMA IF EXISTS {_schema} CASCADE;");
        }

        private static async Task ExecAsync(NpgsqlConnection pg, string sql)
        {
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        private static async Task<object> ScalarAsync(NpgsqlConnection pg, string sql)
        {
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }

        private async Task<object> Pg(string sql)
        {
            await using var pg = new NpgsqlConnection(_conn);
            await pg.OpenAsync();
            return await ScalarAsync(pg, sql);
        }

        private void Exec(string sql)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private PullService Pull() =>
            new PullService(_db, new PostgresPosRequestSource(_conn), NullLogger<PullService>.Instance);

        [Test]
        public async Task OpnameRequest_CreatesMovementAboveTheFloor_AndIsMarkedApplied()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, unit_cost, doc_no, happened_at)
                       VALUES ('OPNAME', 'OPNAME:sess:P001', 'P001', 4800, NULL, 'OPN-DB-OKT26', '2026-10-09 09:00:00+08')");

            (await Pull().TickAsync(CancellationToken.None)).Should().Be(1);

            SqlHelper.ExecuteScalar<long>(_db, "SELECT id FROM stock_movements WHERE movement_type = 'OPNAME'")
                .Should().BeGreaterThanOrEqualTo(5_000_000_000L);
            new InventoryService(_db).GetStockOnHand("P001").Should().Be(4800);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT cost_price FROM stock_movements WHERE movement_type = 'OPNAME'")
                .Should().Be(300000, "cost is the local average");
            (await Pg("SELECT applied_at IS NOT NULL FROM pos_stock_requests WHERE idempotency_key = 'OPNAME:sess:P001'"))
                .Should().Be(true);
            (await Pg("SELECT applied_by_register FROM pos_stock_requests WHERE idempotency_key = 'OPNAME:sess:P001'"))
                .Should().Be("01");
        }

        // qty is BIGINT in Supabase: a value above int range is read (no OverflowException
        // on every tick) and the request is marked failed with a reason.
        [Test]
        public async Task OpnameRequest_WithQtyAboveIntRange_IsReadAndMarkedFailed()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, doc_no, happened_at)
                       VALUES ('OPNAME', 'OPNAME:big:P001', 'P001', 2400000000, 'OPN-DB-OKT26', '2026-10-09 09:00:00+08')");

            var fetched = await new PostgresPosRequestSource(_conn).FetchPendingAsync(10, CancellationToken.None);
            fetched.Single().Qty.Should().Be(2_400_000_000L);

            var pull = Pull();
            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            pull.LastResult.Rejected.Should().HaveCount(1);
            (await Pg("SELECT failed_at IS NOT NULL FROM pos_stock_requests WHERE idempotency_key = 'OPNAME:big:P001'"))
                .Should().Be(true);
            ((string)await Pg("SELECT failed_reason FROM pos_stock_requests WHERE idempotency_key = 'OPNAME:big:P001'"))
                .Should().Contain("out of range");
            new InventoryService(_db).GetStockOnHand("P001").Should().Be(5000);
        }

        [Test]
        public async Task PurchaseRequest_CreatesMovementAndPurchase_AndRepollingAddsNothing()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, unit_cost, vendor_code, doc_no, payload)
                       VALUES ('PURCHASE', 'PURCHASE:line-1', 'P002', 7200, 100000, 'V001', 'RCV-0001', '{""po_no"":""PO-7""}')");

            var pull = Pull();
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1);
            await Pg("UPDATE pos_stock_requests SET applied_at = NULL, applied_by_register = NULL"); // re-poll
            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            pull.LastResult.Remarked.Should().HaveCount(1);

            new InventoryService(_db).GetStockOnHand("P002").Should().Be(7200);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM stock_movements WHERE journal_no = 'RCV-0001'").Should().Be(1);
            SqlHelper.ExecuteScalar<string>(_db, "SELECT doc_type || ' ' || sub_code FROM purchases WHERE journal_no = 'RCV-0001'")
                .Should().Be("RECEIPT V001");
            SqlHelper.ExecuteScalar<long>(_db, "SELECT quantity FROM purchase_items WHERE journal_no = 'RCV-0001'").Should().Be(72);
            (await Pg("SELECT count(*) FROM pos_stock_requests WHERE applied_at IS NULL")).Should().Be(0L);
        }

        [Test]
        public async Task SqlOrder_PutsNewProductFirst_AndOtherRegistersAreSkipped()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, unit_cost, vendor_code, doc_no, created_at)
                       VALUES ('PURCHASE', 'PURCHASE:np', 'NP0001', 500, 250000, 'V001', 'RCV-2', '2026-10-09 10:00:00+08');
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, created_at)
                       VALUES ('NEW_PRODUCT', 'NEW_PRODUCT:NP0001', 'NP0001', '{""name"":""Lampu""}', '2026-10-09 10:00:00+08');
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, target_register)
                       VALUES ('PRODUCT_STATUS', 'PRODUCT_STATUS:P001', 'P001', '{""status"":""I""}', 'KLR-02');");

            (await Pull().TickAsync(CancellationToken.None)).Should().Be(2);

            new InventoryService(_db).GetStockOnHand("NP0001").Should().Be(500);
            new ProductRepository(_db).GetByCode("P001").Status.Should().Be("A", "a KLR-02 request is not the hub's");
            (await Pg("SELECT applied_at IS NULL FROM pos_stock_requests WHERE target_register = 'KLR-02'")).Should().Be(true);
        }

        // D21: a NEW_PRODUCT queued after the receipt that needs it is still fetched
        // first, even when the batch limit only takes one row.
        [Test]
        public async Task SqlOrder_FetchesNewProductFirst_EvenWhenQueuedLater_UnderABatchLimit()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, unit_cost, vendor_code, doc_no, created_at)
                       VALUES ('PURCHASE', 'PURCHASE:np3', 'NP0003', 500, 250000, 'V001', 'RCV-3', '2026-10-09 10:00:00+08');
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, created_at)
                       VALUES ('NEW_PRODUCT', 'NEW_PRODUCT:NP0003', 'NP0003', '{""name"":""Lampu 3""}', '2026-10-09 10:05:00+08');");
            var source = new PostgresPosRequestSource(_conn);

            var first = await source.FetchPendingAsync(1, CancellationToken.None);
            first.Select(r => r.RequestKind).Should().Equal("NEW_PRODUCT");

            var pull = new PullService(_db, source, NullLogger<PullService>.Instance, 1);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1);
            new InventoryService(_db).GetStockOnHand("NP0003").Should().Be(500);
        }

        [Test]
        public async Task Mark_DoesNotOverwriteAnEarlierApply()
        {
            await Pg(@"INSERT INTO pos_stock_requests (id, request_kind, idempotency_key, applied_at, applied_by_register)
                       VALUES ('00000000-0000-0000-0000-000000000001', 'BARCODE_LINK', 'BARCODE_LINK:x', '2026-10-01 00:00:00+00', 'KLR-03')");
            var source = new PostgresPosRequestSource(_conn);

            (await source.MarkAppliedAsync(Guid.Parse("00000000-0000-0000-0000-000000000001"), "01",
                DateTimeOffset.UtcNow, null, CancellationToken.None)).Should().BeFalse();
            (await Pg("SELECT applied_by_register FROM pos_stock_requests")).Should().Be("KLR-03");
        }

        // Follow-up item 7 (K1/K4): a stock request on a non-stock code is marked failed
        // with its reason (dashboard 0072 columns) and is no longer fetched.
        [Test]
        public async Task NonStockRequest_IsMarkedFailedWithReason_AndNotFetchedAgain()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, unit_cost, vendor_code, doc_no, payload)
                       VALUES ('PURCHASE', 'PURCHASE:ns-1', 'AL', 100, 500000, 'V001', 'RCV-NS', '{""po_no"":""PO-9""}');
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, doc_no, happened_at)
                       VALUES ('OPNAME', 'OPNAME:sess:99', '99', 300, 'OPN-DB-OKT26', '2026-10-09 09:00:00+08');");

            var pull = Pull();
            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            pull.LastResult.Rejected.Should().HaveCount(2);

            (await Pg("SELECT count(*) FROM pos_stock_requests WHERE failed_at IS NOT NULL AND applied_at IS NULL")).Should().Be(2L);
            (await Pg("SELECT failed_reason FROM pos_stock_requests WHERE idempotency_key = 'PURCHASE:ns-1'")).Should()
                .Be("PURCHASE PURCHASE:ns-1: AL is not a stock item (manual price code / category key); the POS never counts, buys or returns it");
            (await Pg("SELECT failed_by_register FROM pos_stock_requests WHERE idempotency_key = 'OPNAME:sess:99'")).Should().Be("01");
            SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM stock_movements WHERE id >= 5000000000").Should().Be(0);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM purchases").Should().Be(0);

            (await new PostgresPosRequestSource(_conn).FetchPendingAsync(200, CancellationToken.None)).Should().BeEmpty();
            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            pull.LastResult.Fetched.Should().Be(0);
        }

        // PRICE_CHANGE (dashboard 0095): the price, the price_history row and the applied mark
        // all come out of one real round trip, with the change time taken from happened_at.
        [Test]
        public async Task PriceChangeRequest_SetsThePrice_WritesHistory_AndIsMarkedApplied()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, happened_at)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P001:20261220233015000000', 'P001',
                               '{""price_level"":0,""new_price"":650000,""old_price"":500000}', '2026-12-20 23:30:15+00')");

            var pull = Pull();
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1);

            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = 'P001'").Should().Be(650000);
            SqlHelper.ExecuteScalar<string>(_db, "SELECT changed_at FROM products WHERE product_code = 'P001'")
                .Should().Be("2026-12-21 07:30:15", "the change time is the request's (website) time in store time");
            SqlHelper.ExecuteScalar<string>(_db, "SELECT old_value || '>' || value || ' ' || doc_date FROM price_history WHERE product_code = 'P001'")
                .Should().Be("500000>650000 2026-12-21");
            (await Pg("SELECT applied_at IS NOT NULL FROM pos_stock_requests WHERE request_kind = 'PRICE_CHANGE'")).Should().Be(true);
            (await Pg("SELECT applied_by_register FROM pos_stock_requests WHERE request_kind = 'PRICE_CHANGE'")).Should().Be("01");

            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM price_history").Should().Be(1);
        }

        [Test]
        public async Task PriceChangeRequest_ForAPriceLevelTheTillDoesNotSell_IsMarkedFailedWithReason()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, happened_at)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P001:20261220233015000000', 'P001',
                               '{""price_level"":1,""new_price"":650000}', '2026-12-20 23:30:15+00')");

            var pull = Pull();
            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            pull.LastResult.Rejected.Should().HaveCount(1);

            ((string)await Pg("SELECT failed_reason FROM pos_stock_requests WHERE request_kind = 'PRICE_CHANGE'"))
                .Should().EndWith("price level 1 is not supported");
            (await Pg("SELECT failed_by_register FROM pos_stock_requests WHERE request_kind = 'PRICE_CHANGE'")).Should().Be("01");
            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = 'P001'").Should().Be(500000);
            (await new PostgresPosRequestSource(_conn).FetchPendingAsync(200, CancellationToken.None)).Should().BeEmpty();
        }

        // Kinds this build does not know (a newer dashboard) sort after the kinds it applies, so a pile of
        // them cannot fill the batch and starve the requests that can be applied.
        [Test]
        public async Task UnknownKinds_SortAfterKnownOnes_SoTheyCannotFillTheBatch()
        {
            await Pg(@"ALTER TABLE pos_stock_requests DROP CONSTRAINT IF EXISTS pos_stock_requests_request_kind_check;
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, created_at)
                       VALUES ('FUTURE_KIND', 'FUTURE_KIND:1', 'P001', '2026-01-01 00:00:00+00'),
                              ('FUTURE_KIND', 'FUTURE_KIND:2', 'P001', '2026-01-02 00:00:00+00'),
                              ('FUTURE_KIND', 'FUTURE_KIND:3', 'P001', '2026-01-03 00:00:00+00');
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, qty, unit_cost, vendor_code, doc_no, created_at)
                       VALUES ('PURCHASE', 'PURCHASE:late', 'P001', 100, 500000, 'V001', 'RCV-LATE', '2026-06-01 00:00:00+00');");
            var source = new PostgresPosRequestSource(_conn);

            var batch = await source.FetchPendingAsync(2, CancellationToken.None);

            batch.Select(r => r.RequestKind).Should().Equal("PURCHASE", "FUTURE_KIND");

            var pull = new PullService(_db, source, NullLogger<PullService>.Instance, 2);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1, "the receipt is applied although three older unknown requests are pending");
            pull.LastResult.UnknownKind.Should().HaveCount(1);
            (await Pg("SELECT count(*) FROM pos_stock_requests WHERE request_kind = 'FUTURE_KIND' AND applied_at IS NULL AND failed_at IS NULL")).Should().Be(3L);
        }

        // dashboard 0095: an applied PRICE_CHANGE that wrote no price says why; every other mark leaves the column alone.
        [Test]
        public async Task MarkApplied_StoresTheOutcomeOnlyWhenTheTillGivesOne()
        {
            await Pg(@"INSERT INTO pos_stock_requests (id, request_kind, idempotency_key, product_code, payload)
                       VALUES ('00000000-0000-0000-0000-0000000000a1', 'PRICE_CHANGE', 'PRICE_CHANGE:P001:20260101000000000000', 'P001', '{}'),
                              ('00000000-0000-0000-0000-0000000000a2', 'PRICE_CHANGE', 'PRICE_CHANGE:P001:20260101000001000000', 'P001', '{}'),
                              ('00000000-0000-0000-0000-0000000000a3', 'PRICE_CHANGE', 'PRICE_CHANGE:P001:20260101000002000000', 'P001', '{}')");
            var source = new PostgresPosRequestSource(_conn);

            (await source.MarkAppliedAsync(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), "01", DateTimeOffset.UtcNow, "superseded", CancellationToken.None)).Should().BeTrue();
            (await source.MarkAppliedAsync(Guid.Parse("00000000-0000-0000-0000-0000000000a2"), "01", DateTimeOffset.UtcNow, "same_price", CancellationToken.None)).Should().BeTrue();
            (await source.MarkAppliedAsync(Guid.Parse("00000000-0000-0000-0000-0000000000a3"), "01", DateTimeOffset.UtcNow, null, CancellationToken.None)).Should().BeTrue();

            (await Pg("SELECT applied_outcome FROM pos_stock_requests WHERE id = '00000000-0000-0000-0000-0000000000a1'")).Should().Be("superseded");
            (await Pg("SELECT applied_outcome FROM pos_stock_requests WHERE id = '00000000-0000-0000-0000-0000000000a2'")).Should().Be("same_price");
            (await Pg("SELECT applied_outcome IS NULL FROM pos_stock_requests WHERE id = '00000000-0000-0000-0000-0000000000a3'")).Should().Be(true);
            (await Pg("SELECT count(*) FROM pos_stock_requests WHERE applied_by_register = '01'")).Should().Be(3L);
        }

        private const string PriceRows = @"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, happened_at, applied_at, applied_by_register)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P001:20261220100000000000', 'P001', '{""price_level"":0,""new_price"":550000,""old_price"":500000}', '2026-12-20 10:00:00+00', '2026-12-20 10:05:00+00', '01'),
                              ('PRICE_CHANGE', 'PRICE_CHANGE:P001:20261220110000000000', 'P001', '{""price_level"":0,""new_price"":570000,""old_price"":550000}', '2026-12-20 11:00:00+00', '2026-12-20 11:05:00+00', '01'),
                              ('PRICE_CHANGE', 'PRICE_CHANGE:P002:20261220100000000000', 'P002', '{""price_level"":0,""new_price"":650000,""old_price"":500000}', '2026-12-20 10:00:00+00', '2026-12-20 10:05:00+00', '01');
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, happened_at, failed_at, failed_reason, failed_by_register)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P001:20261220120000000000', 'P001', '{}', '2026-12-20 12:00:00+00', '2026-12-20 12:05:00+00', 'x', '01');
                       -- refused first, stamped applied later by hand: never a price to bring back
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, happened_at, failed_at, failed_reason, failed_by_register, applied_at, applied_by_register)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P002:20261220120000000000', 'P002', '{""price_level"":0,""new_price"":999900,""old_price"":650000}', '2026-12-20 12:00:00+00', '2026-12-20 12:05:00+00', 'x', '01', '2026-12-20 12:10:00+00', '01');";

        // A till restored from an older snapshot: the website's newest APPLIED price change of each product
        // (never a failed one, never an older one), kept while the website still holds that price.
        [Test]
        public async Task LatestAppliedPriceChanges_AreTheNewestOnesTheWebsiteStillHolds()
        {
            await Pg(PriceRows + @"INSERT INTO products (product_code, price) VALUES ('P001', 570000), ('P002', 650000)");
            var source = new PostgresPosRequestSource(_conn);

            var latest = await source.FetchLatestAppliedPriceChangesAsync(null, CancellationToken.None);

            latest.Select(i => i.Request.IdempotencyKey).Should().BeEquivalentTo(
                "PRICE_CHANGE:P001:20261220110000000000", "PRICE_CHANGE:P002:20261220100000000000");
            latest.Select(i => i.WebsitePrice).Should().BeEquivalentTo(new long[] { 570000, 650000 });
        }

        [Test]
        public async Task LatestAppliedPriceChanges_LeaveOutAPriceTheWebsiteHasMovedOnFromAndAProductItDoesNotHave()
        {
            // P001's website price is now 600000 (a newer change is pending), P002 is not a website product at all.
            await Pg(PriceRows + @"INSERT INTO products (product_code, price) VALUES ('P001', 600000)");
            var source = new PostgresPosRequestSource(_conn);

            (await source.FetchLatestAppliedPriceChangesAsync(null, CancellationToken.None)).Should().BeEmpty();
        }

        [Test]
        public async Task LatestAppliedPriceChanges_AreLimitedByProductCodesAndNotByAge()
        {
            // P002's change was applied in 2020: there is no age bound, so it still comes back.
            await Pg(PriceRows + @"UPDATE pos_stock_requests SET applied_at = '2020-01-01 00:00:00+00'
                                     WHERE idempotency_key = 'PRICE_CHANGE:P002:20261220100000000000';
                                   INSERT INTO products (product_code, price) VALUES ('P001', 570000), ('P002', 650000)");
            var source = new PostgresPosRequestSource(_conn);

            (await source.FetchLatestAppliedPriceChangesAsync(null, CancellationToken.None))
                .Select(i => i.Request.ProductCode).Should().BeEquivalentTo("P001", "P002");

            var codes = await source.FetchLatestAppliedPriceChangesAsync(new[] { "P002" }, CancellationToken.None);
            codes.Select(i => i.Request.ProductCode).Should().Equal("P002");

            (await source.FetchLatestAppliedPriceChangesAsync(new string[0], CancellationToken.None)).Should().BeEmpty();
        }

        // A newer change still waiting means the website's price is not settled: if it is refused, the price goes
        // back to the applied one, so the product is returned (flagged) even though its price differs.
        [Test]
        public async Task LatestAppliedPriceChanges_KeepAProductWhoseNewerChangeIsStillWaiting()
        {
            await Pg(PriceRows + @"INSERT INTO products (product_code, price) VALUES ('P001', 600000), ('P002', 650000);
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, happened_at)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P001:20261220130000000000', 'P001', '{""price_level"":0,""new_price"":600000,""old_price"":570000}', '2026-12-20 13:00:00+00')");
            var source = new PostgresPosRequestSource(_conn);

            var latest = await source.FetchLatestAppliedPriceChangesAsync(null, CancellationToken.None);

            latest.Select(i => i.Request.ProductCode + ":" + i.Request.IdempotencyKey.Substring(i.Request.IdempotencyKey.LastIndexOf(':') + 1)
                              + ":" + i.WebsitePrice + ":" + i.HasPendingChange).Should().BeEquivalentTo(
                "P001:20261220110000000000:600000:True", "P002:20261220100000000000:650000:False");
        }

        [Test]
        public async Task LatestAppliedPriceChanges_DoNotKeepAProductForAChangeThatIsRefusedOrIsForAnotherRegister()
        {
            await Pg(PriceRows + @"INSERT INTO products (product_code, price) VALUES ('P001', 600000), ('P002', 650000);
                       INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, target_register)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P001:20261220130000000000', 'P001', '{}', '03')");
            var source = new PostgresPosRequestSource(_conn);

            // P001's website price 600000 is not its applied change's; its newer change is for another register and
            // the failed one in PriceRows is not waiting: nothing to wait for, nothing returned for it.
            (await source.FetchLatestAppliedPriceChangesAsync(null, CancellationToken.None))
                .Select(i => i.Request.ProductCode).Should().Equal("P002");
        }

        [Test]
        public async Task LatestAppliedPriceChanges_ToleratesAPayloadWithoutAPriceOrAnOddOne()
        {
            await Pg(@"INSERT INTO pos_stock_requests (request_kind, idempotency_key, product_code, payload, applied_at, applied_by_register)
                       VALUES ('PRICE_CHANGE', 'PRICE_CHANGE:P001:1', 'P001', '{}', now(), '01'),
                              ('PRICE_CHANGE', 'PRICE_CHANGE:P002:1', 'P002', '{""new_price"":""abc""}', now(), '01');
                       INSERT INTO products (product_code, price) VALUES ('P001', 1), ('P002', 2)");

            (await new PostgresPosRequestSource(_conn).FetchLatestAppliedPriceChangesAsync(null, CancellationToken.None))
                .Should().BeEmpty("a price that is not a number never reaches the cast and never matches");
        }

        [Test]
        public async Task ARestoredTill_IsBroughtToTheWebsitePriceOnce_ThroughTheRealQuery()
        {
            await Pg(PriceRows + @"INSERT INTO products (product_code, price) VALUES ('P001', 570000), ('P002', 650000)");
            var cfg = new ConfigRepository(_db);
            cfg.Set(PullService.PriceCatchUpPendingKey, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_at = '2020-01-01T00:00:00.000Z'");
            var pull = new PullService(_db, new PostgresPosRequestSource(_conn), NullLogger<PullService>.Instance);

            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);

            pull.LastResult.PriceCatchUp.Should().HaveCount(2);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = 'P001'").Should().Be(570000);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = 'P002'").Should().Be(650000);
            (await Pg("SELECT count(*) FROM pos_stock_requests WHERE applied_at IS NOT NULL AND failed_at IS NULL AND applied_by_register = '01'")).Should().Be(3L, "nothing is marked again");
            cfg.Get(PullService.PriceCatchUpPendingKey).Should().BeEmpty();
        }

        // A request the website already marked failed (the till refused it) is never stamped applied afterwards,
        // whatever order the two marks arrive in: the website's price was put back for it.
        [Test]
        public async Task MarkApplied_DoesNotStampARowThatWasMarkedFailed()
        {
            await Pg(@"INSERT INTO pos_stock_requests (id, request_kind, idempotency_key, product_code, payload, failed_at, failed_reason)
                       VALUES ('00000000-0000-0000-0000-0000000000b1', 'PRICE_CHANGE', 'PRICE_CHANGE:P001:20260101000000000000', 'P001', '{}', now(), 'x')");
            var source = new PostgresPosRequestSource(_conn);

            (await source.MarkAppliedAsync(Guid.Parse("00000000-0000-0000-0000-0000000000b1"), "01", DateTimeOffset.UtcNow, null, CancellationToken.None)).Should().BeFalse();
            (await source.MarkAppliedAsync(Guid.Parse("00000000-0000-0000-0000-0000000000b1"), "01", DateTimeOffset.UtcNow, "same_price", CancellationToken.None)).Should().BeFalse();

            (await Pg("SELECT applied_at IS NULL FROM pos_stock_requests WHERE id = '00000000-0000-0000-0000-0000000000b1'")).Should().Be(true);
        }

        [Test]
        public async Task MarkFailed_DoesNotTouchAnAppliedOrFailedRow()
        {
            await Pg(@"INSERT INTO pos_stock_requests (id, request_kind, idempotency_key, applied_at, applied_by_register)
                       VALUES ('00000000-0000-0000-0000-000000000002', 'BARCODE_LINK', 'BARCODE_LINK:y', '2026-10-01 00:00:00+00', 'KLR-03');
                       INSERT INTO pos_stock_requests (id, request_kind, idempotency_key, failed_at, failed_reason)
                       VALUES ('00000000-0000-0000-0000-000000000003', 'OPNAME', 'OPNAME:z', '2026-10-01 00:00:00+00', 'first');");
            var source = new PostgresPosRequestSource(_conn);

            (await source.MarkFailedAsync(Guid.Parse("00000000-0000-0000-0000-000000000002"), "01", DateTimeOffset.UtcNow,
                "x", CancellationToken.None)).Should().BeFalse();
            (await source.MarkFailedAsync(Guid.Parse("00000000-0000-0000-0000-000000000003"), "01", DateTimeOffset.UtcNow,
                "second", CancellationToken.None)).Should().BeFalse();
            (await Pg("SELECT failed_at IS NULL FROM pos_stock_requests WHERE idempotency_key = 'BARCODE_LINK:y'")).Should().Be(true);
            (await Pg("SELECT failed_reason FROM pos_stock_requests WHERE idempotency_key = 'OPNAME:z'")).Should().Be("first");
        }
    }
}
