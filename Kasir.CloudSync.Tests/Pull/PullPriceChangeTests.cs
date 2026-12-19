using System;
using System.Globalization;
using System.IO;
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
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Pull
{
    // Cutover step 5 (A5 / A6): a price set on the website (dashboard 0095 set_product_price)
    // reaches the till as a PRICE_CHANGE request. The till writes products.price (the price it
    // sells at) once, in website time, with a price_history row, only when the request is newer
    // than every PRICE_CHANGE it already applied for that product; it waits on an unknown
    // product and on an NP code until its NEW_PRODUCT is in, refuses non-stock codes and prices
    // it can never apply, and never touches register 99's stored prices.
    [TestFixture]
    public class PullPriceChangeTests
    {
        private static readonly TimeSpan Wita = TimeSpan.FromHours(8);

        private SqliteConnection _db;
        private InMemoryPosRequestSource _source;
        private PullService _pull;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            new ConfigRepository(_db).Set("register_id", "01");
            SeedProduct("P001");
            SeedProduct("P002");
            SeedProduct("1");
            _source = new InMemoryPosRequestSource();
            _pull = NewPull();
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        private PullService NewPull() => new PullService(_db, _source, NullLogger<PullService>.Instance, 200,
            () => new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero));

        // Rp 5.000, with a quantity-break tier and a customer tier that a price change must leave alone.
        private void SeedProduct(string code, SqliteConnection db = null)
        {
            new ProductRepository(db ?? _db).InsertFromSystem(new Product
            {
                ProductCode = code, Name = code, Price = 500000, Price1 = 480000, Price2 = 450000, Price3 = 430000, Price4 = 400000,
                QtyBreak2 = 6, BuyingPrice = 300000, CostPrice = 310000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
        }

        private long Scalar(string sql) => SqlHelper.ExecuteScalar<long>(_db, sql);
        private string Text(string sql) => SqlHelper.ExecuteScalar<string>(_db, sql);
        private long PriceOf(string code) => Scalar($"SELECT price FROM products WHERE product_code = '{code}'");

        private static DateTimeOffset At(int hour, int minute = 0) => new DateTimeOffset(2026, 12, 21, hour, minute, 0, Wita);

        // As the dashboard writes it: key PRICE_CHANGE:<code>:<yyyyMMddHHmmssffffff of the change time, UTC>,
        // payload {"price_level":0,"new_price":N,"old_price":O}, happened_at = the change time.
        private PosStockRequest Change(string code, long newPrice, DateTimeOffset at, long oldPrice = 500000, string payload = null) =>
            _source.Add(new PosStockRequest
            {
                RequestKind = PosRequestKinds.PriceChange,
                IdempotencyKey = "PRICE_CHANGE:" + code + ":" + at.UtcDateTime.ToString("yyyyMMddHHmmss") + "000000",
                ProductCode = code,
                PayloadJson = payload ?? "{\"price_level\":0,\"new_price\":" + newPrice + ",\"old_price\":" + oldPrice + "}",
                HappenedAt = at, CreatedAt = at
            });

        [Test]
        public async Task a_price_change_sets_the_price_and_writes_history_in_website_time()
        {
            // 23:30 UTC on 20 Dec is 07:30 on 21 Dec in store time: the history date is the store date of
            // the website's change time, not the date of this machine or of UTC.
            var at = new DateTimeOffset(2026, 12, 20, 23, 30, 15, TimeSpan.Zero);
            var r = Change("P001", 550000, at);

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);

            PriceOf("P001").Should().Be(550000);
            Text("SELECT changed_at FROM products WHERE product_code = 'P001'").Should().Be("2026-12-21 07:30:15");
            Scalar("SELECT COUNT(*) FROM price_history WHERE product_code = 'P001'").Should().Be(1);
            Text("SELECT doc_date || '|' || period_code || '|' || value || '|' || old_value || '|' || journal_no FROM price_history WHERE product_code = 'P001'")
                .Should().Be("2026-12-21|202612|550000|500000|" + r.IdempotencyKey);
            _source.RowOf(r.Id).AppliedAt.Should().NotBeNull();
            Scalar("SELECT COUNT(*) FROM applied_requests WHERE request_kind = 'PRICE_CHANGE'").Should().Be(1);
            Scalar("SELECT COUNT(*) FROM stock_movements").Should().Be(0, "a price moves no stock");
        }

        [Test]
        public async Task only_the_selling_price_moves()
        {
            Change("P001", 550000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            Text("SELECT price1 || '|' || price2 || '|' || price3 || '|' || price4 || '|' || buying_price || '|' || cost_price || '|' || qty_break2 || '|' || name || '|' || status FROM products WHERE product_code = 'P001'")
                .Should().Be("480000|450000|430000|400000|300000|310000|6|P001|A");
            PriceOf("P002").Should().Be(500000);
        }

        [Test]
        public async Task the_till_sells_at_the_new_price()
        {
            Change("P001", 550000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            var product = new ProductRepository(_db).GetByCode("P001");
            new PricingEngine().GetUnitPrice(product, 1).Should().Be(550000);
            new PricingEngine().GetUnitPrice(product, 6).Should().Be(450000, "the quantity-break tier is a separate price level and stays");
        }

        [Test]
        public async Task the_changed_row_is_queued_for_lan_sync_and_the_cloud_push()
        {
            long before = Scalar("SELECT COUNT(*) FROM sync_queue WHERE table_name = 'products' AND record_key = 'P001' AND operation = 'U'");
            Change("P001", 550000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            Scalar("SELECT COUNT(*) FROM sync_queue WHERE table_name = 'products' AND record_key = 'P001' AND operation = 'U'")
                .Should().Be(before + 1);
        }

        [Test]
        public async Task replay_after_a_lost_mark_changes_nothing_and_is_re_marked()
        {
            var r = Change("P001", 550000, At(9));
            _source.FailMarks = 1;
            Func<Task> first = () => _pull.TickAsync(CancellationToken.None);
            await first.Should().ThrowAsync<PullMarkException>();
            PriceOf("P001").Should().Be(550000);
            long queued = Scalar("SELECT COUNT(*) FROM sync_queue WHERE record_key = 'P001'");

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);

            _pull.LastResult.Remarked.Should().Equal(r.Id);
            _source.RowOf(r.Id).AppliedAt.Should().NotBeNull();
            Scalar("SELECT COUNT(*) FROM price_history WHERE product_code = 'P001'").Should().Be(1);
            Scalar("SELECT COUNT(*) FROM sync_queue WHERE record_key = 'P001'").Should().Be(queued);
        }

        [Test]
        public void applying_the_same_request_twice_writes_once()
        {
            var r = Change("P001", 550000, At(9));
            var applier = new PosRequestApplier(_db);

            applier.Apply(r).Should().Be(ApplyOutcome.Applied);
            applier.Apply(r).Should().Be(ApplyOutcome.AlreadyApplied);

            PriceOf("P001").Should().Be(550000);
            Scalar("SELECT COUNT(*) FROM price_history WHERE product_code = 'P001'").Should().Be(1);
        }

        [Test]
        public async Task a_crash_between_the_price_write_and_the_applied_row_leaves_nothing()
        {
            // The price, the history row and applied_requests commit together or not at all.
            var r = Change("P001", 550000, At(9));
            SqlHelper.ExecuteNonQuery(_db, "DROP TABLE applied_requests");
            SqlHelper.ExecuteNonQuery(_db,
                "CREATE TABLE applied_requests (request_kind TEXT NOT NULL, idempotency_key TEXT NOT NULL, request_id TEXT, journal_no TEXT, applied_at TEXT, CHECK (request_kind <> 'PRICE_CHANGE'))");

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);

            PriceOf("P001").Should().Be(500000, "the price write rolled back with the failed applied row");
            Scalar("SELECT COUNT(*) FROM price_history WHERE product_code = 'P001'").Should().Be(0);
            _source.RowOf(r.Id).AppliedAt.Should().BeNull();
        }

        [Test]
        public async Task two_changes_in_one_tick_end_on_the_latest_with_two_history_rows()
        {
            Change("P001", 520000, At(9));
            Change("P001", 560000, At(10), oldPrice: 520000);

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(2);

            PriceOf("P001").Should().Be(560000);
            Scalar("SELECT COUNT(*) FROM price_history WHERE product_code = 'P001'").Should().Be(2);
        }

        [Test]
        public async Task an_older_change_arriving_after_a_newer_one_is_a_marked_no_op()
        {
            var newer = Change("P001", 560000, At(11));
            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);

            // The older change reaches the till late (it was failing to apply before).
            var older = Change("P001", 520000, At(9));
            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);

            PriceOf("P001").Should().Be(560000, "an old price must never come back");
            _source.RowOf(older.Id).AppliedAt.Should().NotBeNull("marked applied: superseded");
            _source.RowOf(newer.Id).AppliedAt.Should().NotBeNull();
            Scalar("SELECT COUNT(*) FROM price_history WHERE product_code = 'P001'").Should().Be(1, "the superseded change wrote no history");
        }

        [Test]
        public async Task newer_is_judged_per_product()
        {
            Change("P002", 560000, At(11));
            await _pull.TickAsync(CancellationToken.None);

            Change("P001", 520000, At(9));
            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(520000, "a newer change on another product does not block this one");
        }

        [Test]
        public async Task the_price_it_already_has_is_a_marked_no_op()
        {
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET price = 550000 WHERE product_code = 'P001'");
            long queued = Scalar("SELECT COUNT(*) FROM sync_queue WHERE record_key = 'P001'");
            var r = Change("P001", 550000, At(9));

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);

            _source.RowOf(r.Id).AppliedAt.Should().NotBeNull();
            Scalar("SELECT COUNT(*) FROM price_history WHERE product_code = 'P001'").Should().Be(0);
            Scalar("SELECT COUNT(*) FROM sync_queue WHERE record_key = 'P001'").Should().Be(queued, "nothing changed");
        }

        [Test]
        public async Task a_price_the_till_had_changed_meanwhile_is_replaced_and_the_history_keeps_what_was_replaced()
        {
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET price = 510000 WHERE product_code = 'P001'");
            Change("P001", 550000, At(9), oldPrice: 500000);

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(550000);
            Text("SELECT old_value || '>' || value FROM price_history WHERE product_code = 'P001'").Should().Be("510000>550000");
        }

        [Test]
        public async Task an_unknown_product_waits()
        {
            var r = Change("P404", 550000, At(9));

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);

            _pull.LastResult.Failed.Should().Equal(r.Id);
            _source.RowOf(r.Id).AppliedAt.Should().BeNull();
            _source.RowOf(r.Id).FailedAt.Should().BeNull("waiting is not a rejection");
        }

        [Test]
        public async Task an_np_code_waits_for_its_new_product_then_applies_after_it()
        {
            var change = Change("NP0021", 260000, At(9), oldPrice: 250000);
            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);
            _pull.LastResult.Failed.Should().Equal(change.Id);

            _source.Add(new PosStockRequest
            {
                RequestKind = PosRequestKinds.NewProduct, IdempotencyKey = "NEW_PRODUCT:NP0021", ProductCode = "NP0021",
                PayloadJson = "{\"name\":\"MIE BARU\",\"unit\":\"PCS\",\"price\":250000,\"cost_price\":150000}",
                HappenedAt = At(8), CreatedAt = At(8)
            });
            (await _pull.TickAsync(CancellationToken.None)).Should().Be(2);

            PriceOf("NP0021").Should().Be(260000);
        }

        [Test]
        public async Task a_non_stock_code_is_rejected_for_good()
        {
            var r = Change("1", 550000, At(9));

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);

            _pull.LastResult.Rejected.Should().Equal(r.Id);
            _source.RowOf(r.Id).FailedReason.Should().Contain("is not a stock item");
            PriceOf("1").Should().Be(500000);
        }

        [TestCase("{\"price_level\":1,\"new_price\":550000,\"old_price\":500000}", "price level 1 is not supported")]
        [TestCase("{\"price_level\":4,\"new_price\":550000}", "price level 4 is not supported")]
        [TestCase("{\"new_price\":550000,\"old_price\":500000}", "payload.price_level is required")]
        [TestCase("{\"price_level\":0,\"old_price\":500000}", "payload.new_price (x100 whole rupiah) is required")]
        [TestCase("{\"price_level\":0,\"new_price\":0}", "payload.new_price must be more than 0")]
        [TestCase("{\"price_level\":0,\"new_price\":-100}", "payload.new_price must be more than 0")]
        [TestCase("{\"price_level\":0,\"new_price\":550050}", "payload.new_price must be a whole rupiah (a multiple of 100)")]
        [TestCase("{\"price_level\":0,\"new_price\":10000000100}", "payload.new_price is above Rp 100.000.000")]
        [TestCase("{\"price_level\":0,\"new_price\":\"abc\"}", "payload.new_price must be an integer (x100)")]
        [TestCase("{\"price_level\":0,\"new_price\":1.5}", "payload.new_price must be an integer (x100)")]
        [TestCase("{\"price_level\":0,\"new_price\":true}", "payload.new_price must be an integer (x100)")]
        [TestCase("{\"price_level\":0,\"new_price\":1e999}", "payload.new_price must be an integer (x100)")]
        // More than Int64.MaxValue: Json.NET reads it as a BigInteger and Value<long>() throws InvalidCastException.
        [TestCase("{\"price_level\":0,\"new_price\":123456789012345678901234567890}", "payload.new_price is too large (more than 64 bits)")]
        [TestCase("{\"price_level\":0,\"new_price\":-123456789012345678901234567890}", "payload.new_price is too large (more than 64 bits)")]
        [TestCase("{\"price_level\":99999999999999999999999,\"new_price\":550000}", "payload.price_level is too large (more than 64 bits)")]
        public async Task a_price_the_till_can_never_apply_is_rejected_with_the_reason_and_writes_nothing(string payload, string reason)
        {
            var r = Change("P001", 0, At(9), payload: payload);

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);

            _pull.LastResult.Rejected.Should().Equal(r.Id);
            _source.RowOf(r.Id).FailedReason.Should().EndWith(reason);
            _source.RowOf(r.Id).AppliedAt.Should().BeNull();
            PriceOf("P001").Should().Be(500000);
            Scalar("SELECT COUNT(*) FROM price_history").Should().Be(0);
            Scalar("SELECT COUNT(*) FROM applied_requests WHERE request_kind = 'PRICE_CHANGE'").Should().Be(0);
        }

        [TestCase("not json")]
        [TestCase("{not json")]
        [TestCase("[1,2]")]
        [TestCase("null")]
        [TestCase("{\"price_level\":0,\"new_price\":")]
        public async Task a_payload_that_is_not_a_json_object_is_rejected_like_any_price_it_can_never_apply(string payload)
        {
            var r = Change("P001", 0, At(9), payload: payload);

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);

            _pull.LastResult.Rejected.Should().Equal(new[] { r.Id }, "it would otherwise be retried every tick for ever");
            _pull.LastResult.Failed.Should().BeEmpty();
            _source.RowOf(r.Id).FailedReason.Should().Contain("payload is not a JSON object");
            PriceOf("P001").Should().Be(500000);
        }

        [Test]
        public async Task a_malformed_price_change_never_holds_back_the_stock_requests_of_its_product()
        {
            var bad = Change("P001", 0, At(9), payload: "{\"price_level\":0,\"new_price\":123456789012345678901234567890}");
            var purchase = _source.Add(new PosStockRequest
            {
                RequestKind = PosRequestKinds.Purchase, IdempotencyKey = "PURCHASE:line-1", ProductCode = "P001",
                Qty = 600, UnitCost = 300000, VendorCode = "V001", DocNo = "RCV-0001",
                PayloadJson = "{}", HappenedAt = At(10), CreatedAt = At(10)
            });

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);

            _pull.LastResult.Rejected.Should().Equal(bad.Id);
            _pull.LastResult.HeldBack.Should().BeEmpty();
            _pull.LastResult.Failed.Should().BeEmpty();
            _source.RowOf(purchase.Id).AppliedAt.Should().NotBeNull("the receipt of the same product is applied the same tick");
            _source.RowOf(bad.Id).FailedAt.Should().NotBeNull();

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);
            _pull.LastResult.Fetched.Should().Be(0, "the refused change is not fetched again");
        }

        [TestCase("99")]
        [TestCase("099")]
        [TestCase("KLR-99")]
        public async Task register_99_never_pulls_and_its_stored_prices_stay(string registerId)
        {
            new ConfigRepository(_db).Set("register_id", registerId);
            var r = Change("P001", 550000, At(9));

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0);

            _source.FetchCalls.Should().Be(0);
            PriceOf("P001").Should().Be(500000);
            _source.RowOf(r.Id).AppliedAt.Should().BeNull();
            _source.RowOf(r.Id).FailedAt.Should().BeNull();
        }

        [Test]
        public void even_called_directly_the_applier_leaves_register_99_prices_alone_and_waits()
        {
            new ConfigRepository(_db).Set("register_id", "99");
            var r = Change("P001", 550000, At(9));

            var ex = Assert.Throws<PosRequestApplyException>(() => new PosRequestApplier(_db).Apply(r));

            ex.Deferred.Should().BeTrue("a practice till must not mark the real request failed");
            ex.Rejected.Should().BeFalse();
            PriceOf("P001").Should().Be(500000);
            Scalar("SELECT COUNT(*) FROM applied_requests").Should().Be(0);
        }

        [Test]
        public void the_repository_price_write_is_blocked_on_register_99()
        {
            new ConfigRepository(_db).Set("register_id", "99");

            Assert.Throws<PriceChangeBlockedException>(() => new ProductRepository(_db).UpdateSellingPrice("P001", 550000, 0, "2026-12-21 09:00:00"));

            PriceOf("P001").Should().Be(500000);
        }

        [Test]
        public void price_change_sorts_with_product_status_and_waits_like_stock_on_np_codes()
        {
            PosRequestKinds.Priority(PosRequestKinds.PriceChange).Should().Be(PosRequestKinds.Priority(PosRequestKinds.ProductStatus));
            PosRequestKinds.Priority(PosRequestKinds.PriceChange).Should().BeLessThan(PosRequestKinds.Priority(PosRequestKinds.Purchase));
            PosRequestKinds.NeedsDashboardProduct(PosRequestKinds.PriceChange).Should().BeTrue();
            PosRequestKinds.MovesStock(PosRequestKinds.PriceChange).Should().BeFalse();
            PostgresPosRequestSource.PendingSql.Should().Contain("WHEN 'PRICE_CHANGE' THEN 1");
        }

        // ---------- what the till reports back ----------

        [Test]
        public async Task a_change_that_set_the_price_reports_no_outcome()
        {
            var r = Change("P001", 550000, At(9));
            await _pull.TickAsync(CancellationToken.None);
            _source.RowOf(r.Id).AppliedOutcome.Should().BeNull();
        }

        [Test]
        public async Task a_change_older_than_an_applied_one_is_reported_superseded()
        {
            Change("P001", 560000, At(11));
            await _pull.TickAsync(CancellationToken.None);
            var older = Change("P001", 520000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            _source.RowOf(older.Id).AppliedAt.Should().NotBeNull();
            _source.RowOf(older.Id).AppliedOutcome.Should().Be("superseded");
        }

        [Test]
        public async Task the_price_it_already_has_is_reported_same_price()
        {
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET price = 550000 WHERE product_code = 'P001'");
            var r = Change("P001", 550000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            _source.RowOf(r.Id).AppliedOutcome.Should().Be("same_price");
        }

        [Test]
        public async Task another_kind_never_carries_an_outcome()
        {
            var r = _source.Add(new PosStockRequest
            {
                RequestKind = PosRequestKinds.ProductStatus, IdempotencyKey = "PRODUCT_STATUS:P001:x", ProductCode = "P001",
                PayloadJson = "{\"status\":\"I\"}", HappenedAt = At(9), CreatedAt = At(9)
            });

            await _pull.TickAsync(CancellationToken.None);

            _source.RowOf(r.Id).AppliedOutcome.Should().BeNull();
        }

        // ---------- a till restored from an older snapshot ----------

        // The website's applied price changes, as the dashboard keeps them: applied there, never fetched as
        // pending. The product's price on the website is taken to be the newest one given.
        private PosStockRequest AppliedOnTheWebsite(string code, long newPrice, DateTimeOffset at)
        {
            var r = Change(code, newPrice, at);
            _source.RowOf(r.Id).AppliedAt = at;
            _source.RowOf(r.Id).AppliedBy = "01";
            _source.WebsitePrices[code] = newPrice;
            return r;
        }

        // A till just restored from a cloud snapshot: the marker the restore leaves in config, and every
        // product row as the snapshot carries it (the website's UTC time, an hour before the restore, and the
        // user who last edited it: user 1).
        private DateTime Restored(DateTime? at = null)
        {
            var restoredAt = at ?? DateTime.Now;
            new ConfigRepository(_db).Set(PullService.PriceCatchUpPendingKey, LocalStamp(restoredAt));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_at = @t, changed_by = 1",
                SqlHelper.Param("@t", CloudStamp(restoredAt.AddHours(-1))));
            return restoredAt;
        }

        // What a person editing the price on the till writes: the user's id and the till's own local time.
        private void CashierEdits(string code, long price, DateTime at, int userId = 1) =>
            SqlHelper.ExecuteNonQuery(_db,
                "UPDATE products SET price = @p, changed_at = @t, changed_by = @u WHERE product_code = @c",
                SqlHelper.Param("@p", price), SqlHelper.Param("@t", LocalStamp(at)),
                SqlHelper.Param("@u", userId), SqlHelper.Param("@c", code));

        private static string CloudStamp(DateTime local) =>
            local.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        private static string LocalStamp(DateTime local) => local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        private string Marker => new ConfigRepository(_db).Get(PullService.PriceCatchUpPendingKey);
        private long HistoryRows(string code) => Scalar($"SELECT COUNT(*) FROM price_history WHERE product_code = '{code}'");
        private long AppliedRows() => Scalar("SELECT COUNT(*) FROM applied_requests WHERE request_kind = 'PRICE_CHANGE'");

        [Test]
        public async Task a_restored_till_gets_the_price_the_website_holds_once()
        {
            // Snapshot price Rp 5.000; the website went on to 5.500 and 5.700 and the old till applied both.
            Restored();
            AppliedOnTheWebsite("P001", 550000, At(9));
            var latest = AppliedOnTheWebsite("P001", 570000, At(11));

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(0, "nothing is pending");

            PriceOf("P001").Should().Be(570000);
            _pull.LastResult.PriceCatchUp.Should().Equal(latest.Id);
            Text("SELECT old_value || '>' || value || ' ' || journal_no FROM price_history WHERE product_code = 'P001'")
                .Should().Be("500000>570000 " + latest.IdempotencyKey, "one history row, for the price it ended on");
            Scalar($"SELECT COUNT(*) FROM applied_requests WHERE idempotency_key = '{latest.IdempotencyKey}'")
                .Should().Be(1, "the caught-up change is recorded as applied here");
            _source.RowOf(latest.Id).MarkCalls.Should().Be(0, "an applied request is never marked again");
            Marker.Should().BeEmpty("done: later starts ask nothing");

            await _pull.TickAsync(CancellationToken.None);
            _source.FetchAppliedCalls.Should().Be(1, "asked once");
            HistoryRows("P001").Should().Be(1);
        }

        [Test]
        public async Task an_ordinary_start_asks_the_website_nothing_and_changes_nothing()
        {
            Change("P001", 550000, At(9));
            await _pull.TickAsync(CancellationToken.None);
            // the till's own price screen moved the price afterwards; a restart must not undo that here
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET price = 580000 WHERE product_code = 'P001'");
            // and the website holds a price this till does not
            _source.WebsitePrices["P001"] = 550000;

            var restarted = NewPull();
            await restarted.TickAsync(CancellationToken.None);
            await restarted.TickAsync(CancellationToken.None);

            _source.FetchAppliedCalls.Should().Be(0, "no restore marker, no question for the website");
            restarted.LastResult.PriceCatchUp.Should().BeEmpty();
            PriceOf("P001").Should().Be(580000);
            HistoryRows("P001").Should().Be(1);
        }

        [Test]
        public async Task a_change_applied_long_before_the_snapshot_was_built_is_still_caught_up()
        {
            // Nothing bounds the catch-up by age: a restore with an older marker format, or a snapshot built on a
            // clock that disagrees with the website's, must not make it miss a price. (A leftover built_at key is ignored.)
            Restored();
            new ConfigRepository(_db).Set("price_catchup_built_at", "2026-12-20T00:00:00.000Z");
            AppliedOnTheWebsite("P001", 570000, new DateTimeOffset(2020, 1, 1, 3, 0, 0, TimeSpan.Zero));

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000);
            _source.LastCodes.Should().BeNull("the first pass asks for every product");
        }

        // ---- the price never moves the wrong way

        [Test]
        public async Task a_change_the_website_has_moved_on_from_is_never_replayed()
        {
            // The website's newest applied change asked for 5.700, but its price now is 6.000: a newer change is
            // still waiting for this till. Replaying 5.700 would put a price on the till the website no longer has.
            Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            _source.WebsitePrices["P001"] = 600000;
            Change("P001", 600000, At(11));

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);

            PriceOf("P001").Should().Be(600000);
            HistoryRows("P001").Should().Be(1, "only the pending change wrote; 5.700 was never put on the till");
            _pull.LastResult.PriceCatchUp.Should().BeEmpty();

            // looked at once more (its newer change was waiting), now settled: that change is the newest applied
            Marker.Should().NotBeEmpty();
            await _pull.TickAsync(CancellationToken.None);
            Marker.Should().BeEmpty();
            PriceOf("P001").Should().Be(600000);
            HistoryRows("P001").Should().Be(1);
        }

        [Test]
        public async Task a_product_whose_newer_change_is_still_waiting_is_looked_at_again_in_case_it_is_refused()
        {
            // 5.500 was applied on the website; 5.700 was asked for after that and the website shows it, but this till
            // has not got that request yet and refuses it (a price level it cannot apply). The website then puts 5.500
            // back, and the till, which never had 5.500, must still be brought to it.
            Restored();
            AppliedOnTheWebsite("P001", 550000, At(9));
            var second = Change("P001", 570000, At(11), payload: "{\"price_level\":1,\"new_price\":570000,\"old_price\":550000}");
            _source.WebsitePrices["P001"] = 570000;

            await _pull.TickAsync(CancellationToken.None);

            _pull.LastResult.Rejected.Should().Equal(second.Id);
            PriceOf("P001").Should().Be(500000, "the website was showing 5.700 when this was looked at");
            Marker.Should().NotBeEmpty("the product is looked at again");

            _source.WebsitePrices["P001"] = 550000; // what the website does when a change is refused
            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(550000);
            Marker.Should().BeEmpty();
        }

        [Test]
        public async Task a_price_the_website_put_back_after_a_refusal_is_what_the_till_gets()
        {
            // 5.500 applied, then 5.800 refused by the old till: the website put 5.500 back and still holds it.
            // The till restored from a snapshot taken while 5.800 was shown must not be moved BACK to anything else.
            Restored();
            AppliedOnTheWebsite("P001", 550000, At(9));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET price = 580000 WHERE product_code = 'P001'");

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(550000, "the website holds 5.500 and the change asking for it is the newest applied");
            Text("SELECT old_value || '>' || value FROM price_history WHERE product_code = 'P001'").Should().Be("580000>550000");
        }

        [Test]
        public async Task an_old_applied_change_is_not_replayed_when_a_newer_one_set_the_price_the_till_already_holds()
        {
            // The snapshot already holds the website's current price 5.700; an older change (5.500) is applied on
            // the website too. Only the newest is looked at, and it is already held: nothing moves.
            Restored();
            AppliedOnTheWebsite("P001", 550000, At(9));
            AppliedOnTheWebsite("P001", 570000, At(11));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET price = 570000 WHERE product_code = 'P001'");

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000);
            HistoryRows("P001").Should().Be(0);
            _pull.LastResult.PriceCatchUp.Should().BeEmpty();
        }

        [Test]
        public async Task a_price_edited_on_the_till_after_the_restore_is_left_alone()
        {
            var restoredAt = Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            // the cashier set 5.200 on the till's own price screen after the restore
            CashierEdits("P001", 520000, restoredAt.AddMinutes(5));

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(520000, "a price changed on the till since the restore is never overwritten");
            HistoryRows("P001").Should().Be(0);
            AppliedRows().Should().Be(0, "the website's price is not claimed to be held");
            _pull.LastResult.PriceCatchUp.Should().BeEmpty();
        }

        [Test]
        public async Task a_restored_row_written_the_same_day_as_the_restore_is_not_an_edit()
        {
            // The snapshot's own timestamp is UTC text with a "T" and a "Z"; a plain text comparison with the
            // local "yyyy-MM-dd HH:mm:ss" of the restore would call it newer on the same day.
            var restoredAt = Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_at = @t WHERE product_code = 'P001'",
                SqlHelper.Param("@t", CloudStamp(restoredAt.AddMinutes(-1))));

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000);
        }

        [Test]
        public async Task a_product_with_no_edit_time_is_not_an_edit_and_one_with_unreadable_text_is()
        {
            Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            AppliedOnTheWebsite("P002", 570000, At(9));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_at = NULL WHERE product_code = 'P001'");
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_at = 'sometime' WHERE product_code = 'P002'");

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000);
            PriceOf("P002").Should().Be(500000, "text that cannot be read is treated as an edit: the safe answer is to leave the price");
        }

        // ---- what counts as an edit on this till

        // A row from the snapshot carries the website's clock with an offset ("...Z", "+08:00"); a till writes its own
        // clock without one. The first is never an edit, whatever this till's clock says: it may be a quarter hour
        // slow, years off, or in another time zone, which puts the snapshot's time after the restore time.
        [TestCase(10, 0)]
        [TestCase(10, 8)]
        [TestCase(10, -5)]
        [TestCase(15, 0)]
        [TestCase(60 * 24 * 365 * 7, 0)]
        public async Task a_row_from_the_snapshot_is_not_an_edit_whatever_this_tills_clock_says(int minutesAfterRestore, int offsetHours)
        {
            var restoredAt = Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            var instant = new DateTimeOffset(DateTime.SpecifyKind(restoredAt, DateTimeKind.Local)).AddMinutes(minutesAfterRestore);
            string text = offsetHours == 0
                ? instant.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
                : instant.ToOffset(TimeSpan.FromHours(offsetHours)).ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_at = @t WHERE product_code = 'P001'", SqlHelper.Param("@t", text));

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000, "the row came from the snapshot (" + text + "), not from a cashier");
        }

        [Test]
        public async Task a_row_with_no_user_recorded_that_was_written_after_the_restore_is_an_edit()
        {
            var restoredAt = Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            CashierEdits("P001", 520000, restoredAt.AddMinutes(5));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_by = NULL WHERE product_code = 'P001'");

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(520000, "only the pull's own user id (0) is evidence that no person wrote it");
        }

        // The pull's own writes after the restore (changed_by 0, the till's local time) are not a cashier's edit.
        [Test]
        public async Task a_product_the_pull_creates_after_the_restore_gets_the_price_and_its_own_write_is_not_an_edit()
        {
            Restored();
            AppliedOnTheWebsite("NP0021", 570000, At(9));
            _source.Add(new PosStockRequest
            {
                RequestKind = PosRequestKinds.NewProduct, IdempotencyKey = "NEW_PRODUCT:NP0021", ProductCode = "NP0021",
                PayloadJson = "{\"name\":\"MIE BARU\",\"unit\":\"PCS\",\"price\":250000,\"cost_price\":150000}",
                HappenedAt = At(8), CreatedAt = At(8)
            });

            // tick 1: the product is not here, then the pull creates it
            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);
            PriceOf("NP0021").Should().Be(250000);
            Marker.Should().NotBeEmpty();

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("NP0021").Should().Be(570000);
            Marker.Should().BeEmpty();
        }

        [TestCase("status")]
        [TestCase("pack")]
        public async Task a_status_or_pack_change_the_pull_wrote_after_the_restore_is_not_an_edit(string kind)
        {
            Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            SqlHelper.ExecuteNonQuery(_db,
                "CREATE TRIGGER refuse_p001 BEFORE UPDATE OF price ON products WHEN NEW.product_code = 'P001' BEGIN SELECT RAISE(ABORT, 'database is locked'); END");
            _source.Add(kind == "status"
                ? new PosStockRequest
                {
                    RequestKind = PosRequestKinds.ProductStatus, IdempotencyKey = "PRODUCT_STATUS:P001:x", ProductCode = "P001",
                    PayloadJson = "{\"status\":\"I\"}", HappenedAt = At(9), CreatedAt = At(9)
                }
                : new PosStockRequest
                {
                    RequestKind = PosRequestKinds.ProductPack, IdempotencyKey = "PRODUCT_PACK:P001:20261221010000000000", ProductCode = "P001",
                    PayloadJson = "{\"unit2\":\"dus\",\"conversion1\":2400,\"previous_unit2\":null,\"previous_conversion1\":100,\"source\":\"opname\"}",
                    HappenedAt = At(9), CreatedAt = At(9)
                });

            // tick 1: the catch-up cannot write the price (busy), then the pull writes the product's row
            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1);
            Scalar("SELECT changed_by FROM products WHERE product_code = 'P001'").Should().Be(0, "the pull wrote the row");
            PriceOf("P001").Should().Be(500000);

            SqlHelper.ExecuteNonQuery(_db, "DROP TRIGGER refuse_p001");
            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000);
            Marker.Should().BeEmpty();
        }

        [Test]
        public async Task a_product_a_cashier_creates_on_the_till_after_the_restore_is_left_alone()
        {
            Restored();
            AppliedOnTheWebsite("P404", 570000, At(9));
            await _pull.TickAsync(CancellationToken.None);
            Marker.Should().NotBeEmpty("the product is not here yet");

            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = "P404", Name = "P404", Price = 250000, ChangedBy = 1,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P404").Should().Be(250000, "a person made this product on the till; its price is theirs");
        }

        [Test]
        public async Task a_caught_up_change_makes_an_older_pending_one_a_no_op()
        {
            // 5.500 was requested first and is still pending for this till; 5.700 was requested later and the old till
            // applied it. After the catch-up the older one must not take the price back to 5.500.
            Restored();
            var older = Change("P001", 550000, At(9));
            var newer = AppliedOnTheWebsite("P001", 570000, At(11));

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000);
            _source.RowOf(older.Id).AppliedAt.Should().NotBeNull("marked, as any superseded change");
            _source.RowOf(older.Id).AppliedOutcome.Should().Be("superseded");
            HistoryRows("P001").Should().Be(1);
            newer.Should().NotBeNull();
        }

        [Test]
        public async Task a_price_the_till_already_holds_is_recorded_as_applied_without_a_write_to_the_product()
        {
            Restored();
            var r = AppliedOnTheWebsite("P001", 570000, At(11));
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET price = 570000 WHERE product_code = 'P001'");
            string changedAt = Text("SELECT changed_at FROM products WHERE product_code = 'P001'");
            // an older change that is still pending must now be a no-op
            var older = Change("P001", 550000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            Scalar($"SELECT COUNT(*) FROM applied_requests WHERE idempotency_key = '{r.IdempotencyKey}'").Should().Be(1);
            Text("SELECT changed_at FROM products WHERE product_code = 'P001'").Should().Be(changedAt);
            HistoryRows("P001").Should().Be(0);
            PriceOf("P001").Should().Be(570000);
            _source.RowOf(older.Id).AppliedOutcome.Should().Be("superseded");
        }

        // ---- not done until every product is done

        [Test]
        public async Task a_product_that_could_not_be_written_is_tried_again_on_later_ticks_and_only_then_is_it_done()
        {
            Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            AppliedOnTheWebsite("P002", 560000, At(9));
            // the database refuses P001's update this time (a busy error in real life)
            SqlHelper.ExecuteNonQuery(_db,
                "CREATE TRIGGER refuse_p001 BEFORE UPDATE OF price ON products WHEN NEW.product_code = 'P001' BEGIN SELECT RAISE(ABORT, 'database is locked'); END");

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P002").Should().Be(560000, "one product failing does not stop the others");
            PriceOf("P001").Should().Be(500000);
            HistoryRows("P001").Should().Be(0, "nothing is half written");
            AppliedRows().Should().Be(1, "only P002's change is recorded");
            Marker.Should().NotBeEmpty("not done: P001 is still to do");

            SqlHelper.ExecuteNonQuery(_db, "DROP TRIGGER refuse_p001");
            await _pull.TickAsync(CancellationToken.None);

            PriceOf("P001").Should().Be(570000);
            _source.FetchAppliedCalls.Should().Be(2);
            _source.LastCodes.Should().BeEquivalentTo(new[] { "P001" }, "the retry asks only for what is left");
            Marker.Should().BeEmpty();
            await _pull.TickAsync(CancellationToken.None);
            _source.FetchAppliedCalls.Should().Be(2, "done");
        }

        [Test]
        public async Task a_product_that_keeps_failing_is_given_up_after_a_bounded_number_of_ticks_and_the_rest_is_done()
        {
            Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            AppliedOnTheWebsite("P002", 560000, At(9));
            SqlHelper.ExecuteNonQuery(_db,
                "CREATE TRIGGER refuse_p001 BEFORE UPDATE OF price ON products WHEN NEW.product_code = 'P001' BEGIN SELECT RAISE(ABORT, 'database is locked'); END");

            for (int i = 0; i < PullService.PriceCatchUpMaxTicks + 3; i++)
                await _pull.TickAsync(CancellationToken.None);

            _source.FetchAppliedCalls.Should().Be(PullService.PriceCatchUpMaxTicks);
            PriceOf("P002").Should().Be(560000);
            PriceOf("P001").Should().Be(500000);
            Marker.Should().BeEmpty("given up (logged), so later starts do not ask again");
        }

        [Test]
        public async Task a_product_that_never_arrives_does_not_keep_the_catch_up_open_for_ever()
        {
            Restored();
            AppliedOnTheWebsite("P404", 570000, At(9));

            for (int i = 0; i < PullService.PriceCatchUpMaxTicks + 2; i++)
                await _pull.TickAsync(CancellationToken.None);

            _source.FetchAppliedCalls.Should().Be(PullService.PriceCatchUpMaxTicks);
            Marker.Should().BeEmpty();
        }

        [Test]
        public async Task a_dashboard_product_in_the_snapshot_is_caught_up_without_its_new_product_request()
        {
            // An NP code made on the website reaches a restored till inside the snapshot; this till never applied its
            // NEW_PRODUCT, and its price change must not wait for one.
            Restored();
            SeedProduct("NP0021");
            SqlHelper.ExecuteNonQuery(_db, "UPDATE products SET changed_at = @t WHERE product_code = 'NP0021'",
                SqlHelper.Param("@t", CloudStamp(DateTime.Now.AddHours(-1))));
            var r = AppliedOnTheWebsite("NP0021", 570000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            PriceOf("NP0021").Should().Be(570000);
            _pull.LastResult.PriceCatchUp.Should().Equal(r.Id);
            Marker.Should().BeEmpty();
        }

        [Test]
        public async Task a_failed_catch_up_read_is_tried_again_next_tick_and_never_blocks_the_pull()
        {
            Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));
            var pending = Change("P002", 550000, At(10));
            _source.FailFetchApplied = true;

            (await _pull.TickAsync(CancellationToken.None)).Should().Be(1, "the pending change applies anyway");
            _source.RowOf(pending.Id).AppliedAt.Should().NotBeNull();
            PriceOf("P001").Should().Be(500000);
            Marker.Should().NotBeEmpty();

            _source.FailFetchApplied = false;
            await _pull.TickAsync(CancellationToken.None);
            PriceOf("P001").Should().Be(570000);
            _source.FetchAppliedCalls.Should().Be(2);
        }

        [Test]
        public async Task register_99_asks_for_nothing_and_changes_nothing()
        {
            new ConfigRepository(_db).Set("register_id", "99");
            Restored();
            AppliedOnTheWebsite("P001", 570000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            _source.FetchAppliedCalls.Should().Be(0);
            PriceOf("P001").Should().Be(500000);
        }

        [Test]
        public async Task an_unreadable_restore_time_skips_the_catch_up_instead_of_guessing()
        {
            Restored();
            new ConfigRepository(_db).Set(PullService.PriceCatchUpPendingKey, "yesterday");
            AppliedOnTheWebsite("P001", 570000, At(9));

            await _pull.TickAsync(CancellationToken.None);

            _source.FetchAppliedCalls.Should().Be(0);
            PriceOf("P001").Should().Be(500000);
            Marker.Should().BeEmpty();
        }

        // ---- the applier's decision for one price

        private static readonly DateTime Restore = new DateTime(2026, 12, 21, 12, 0, 0);

        private PosRequestApplier Applier() => new PosRequestApplier(_db);

        // SQLite connections do not nest transactions: inside an open one, any decision that tried to start its
        // own would throw. Every decision that writes nothing must therefore never start one.
        [Test]
        public void a_price_already_recorded_as_applied_opens_no_write_transaction_and_writes_nothing()
        {
            var r = Change("P001", 570000, At(9));
            SqlHelper.ExecuteNonQuery(_db,
                "INSERT INTO applied_requests (request_kind, idempotency_key, request_id) VALUES ('PRICE_CHANGE', @k, NULL)",
                SqlHelper.Param("@k", r.IdempotencyKey));
            long before = Scalar("SELECT total_changes()");

            using (var outer = _db.BeginTransaction())
            {
                Applier().CatchUpPrice(r, 570000, Restore).Should().Be(PriceCatchUpOutcome.AlreadyApplied);
            }

            Scalar("SELECT total_changes()").Should().Be(before);
        }

        [Test]
        public void no_decision_that_writes_nothing_opens_a_transaction()
        {
            CashierEdits("P002", 500000, Restore.AddMinutes(5));
            using (var outer = _db.BeginTransaction())
            {
                Applier().CatchUpPrice(Change("P001", 570000, At(9)), 600000, Restore).Should().Be(PriceCatchUpOutcome.WebsiteMovedOn);
                Applier().CatchUpPrice(Change("P404", 570000, At(9)), 570000, Restore).Should().Be(PriceCatchUpOutcome.ProductMissing);
                Applier().CatchUpPrice(Change("1", 570000, At(9)), 570000, Restore).Should().Be(PriceCatchUpOutcome.NotApplicable);
                Applier().CatchUpPrice(Change("P002", 570000, At(9)), 570000, Restore).Should().Be(PriceCatchUpOutcome.EditedOnTill);
            }
            PriceOf("P002").Should().Be(500000);
        }

        [Test]
        public void the_applier_names_why_a_price_is_not_written()
        {
            var r = Change("P001", 570000, At(9));
            Applier().CatchUpPrice(r, 600000, Restore).Should().Be(PriceCatchUpOutcome.WebsiteMovedOn);
            Applier().CatchUpPrice(Change("P404", 570000, At(9)), 570000, Restore).Should().Be(PriceCatchUpOutcome.ProductMissing);
            Applier().CatchUpPrice(Change("1", 570000, At(9)), 570000, Restore).Should().Be(PriceCatchUpOutcome.NotApplicable, "a manual price code");
            Applier().CatchUpPrice(Change("P002", 570050, At(10)), 570050, Restore).Should().Be(PriceCatchUpOutcome.NotApplicable, "not whole rupiah");
            Applier().CatchUpPrice(Change("P002", 570000, At(11), payload: "not json"), 570000, Restore).Should().Be(PriceCatchUpOutcome.NotApplicable);
            PriceOf("P001").Should().Be(500000);
            PriceOf("P002").Should().Be(500000);
        }

        // The till application is another process on the same file: its edit can land after the applier looked at
        // the row and before the applier's transaction starts. The row is read again inside the transaction.
        private sealed class HookedConnection : SqliteConnection
        {
            public Action BeforeTransaction;

            public HookedConnection(string connectionString) : base(connectionString) { }

            public override SqliteTransaction BeginTransaction()
            {
                var hook = BeforeTransaction;
                BeforeTransaction = null;
                hook?.Invoke();
                return base.BeginTransaction();
            }
        }

        [Test]
        public void a_price_edited_on_the_till_between_the_first_read_and_the_write_is_not_written_over()
        {
            string path = Path.Combine(Path.GetTempPath(), "kasir-pricecatchup-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var till = TestDb.CreateFile(path))
                using (var worker = new HookedConnection("Data Source=" + path + ";Pooling=False"))
                {
                    worker.Open();
                    new ConfigRepository(till).Set("register_id", "01");
                    SeedProduct("P001", till);
                    SqlHelper.ExecuteNonQuery(till, "UPDATE products SET changed_at = @t, changed_by = 1",
                        SqlHelper.Param("@t", CloudStamp(Restore.AddHours(-1))));
                    worker.BeforeTransaction = () => SqlHelper.ExecuteNonQuery(till,
                        "UPDATE products SET price = 520000, changed_at = @t, changed_by = 1 WHERE product_code = 'P001'",
                        SqlHelper.Param("@t", LocalStamp(Restore.AddMinutes(5))));

                    var outcome = new PosRequestApplier(worker).CatchUpPrice(Change("P001", 570000, At(9)), 570000, Restore);

                    outcome.Should().Be(PriceCatchUpOutcome.EditedOnTill);
                    SqlHelper.ExecuteScalar<long>(till, "SELECT price FROM products WHERE product_code = 'P001'").Should().Be(520000);
                    SqlHelper.ExecuteScalar<long>(till, "SELECT COUNT(*) FROM price_history").Should().Be(0);
                    SqlHelper.ExecuteScalar<long>(till, "SELECT COUNT(*) FROM applied_requests").Should().Be(0);
                }
            }
            finally
            {
                foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                    if (File.Exists(f)) File.Delete(f);
            }
        }
    }
}
