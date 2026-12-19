using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Outbox;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Outbox
{
    // With cloud_upload_enabled on, a sale goes up as header AND lines, one transaction per sale,
    // with the quantity x100 and line ids given by the cloud; lines are insert-once, and only
    // the sales this till wrote go up. In-memory stand-in for the cloud; the same behaviour
    // against a real Postgres is in E2E/Step1UploadCorePostgresTests.
    [TestFixture]
    public class SaleLinesUploadTests
    {
        private SqliteConnection _db;
        private InMemoryMirrorSink _sink;
        private SyncQueueRepository _queue;
        private ListLogger _log;
        private TestClock _clock;

        private sealed class ListLogger : ILogger<OutboxRouter>
        {
            public List<(LogLevel Level, string Message)> Lines { get; } = new List<(LogLevel, string)>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Lines.Add((logLevel, formatter(state, exception)));
        }

        private sealed class TestClock : IClock
        {
            public DateTime UtcNow { get; set; } = new DateTime(2026, 12, 16, 3, 0, 0, DateTimeKind.Utc);
            public DateTime Now => UtcNow.AddHours(8);
        }

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 12, 16, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-8);
        }

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _sink = new InMemoryMirrorSink();
            _queue = new SyncQueueRepository(_db);
            _log = new ListLogger();
            _clock = new TestClock();
            var config = new ConfigRepository(_db);
            config.Set("register_id", "01");
            config.Set("cloud_upload_enabled", "true");
            foreach (var code in new[] { "P001", "P002", "P003" })
                new ProductRepository(_db).InsertFromSystem(new Product
                {
                    ProductCode = code, Name = "ITEM " + code, Price = 2500000, CostPrice = 1800000,
                    Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
                });
        }

        [TearDown]
        public void TearDown() { _db?.Close(); _db?.Dispose(); }

        private SalesService Sales()
        {
            var sales = new SalesService(_db, new FixedClock());
            sales.SetCashier("ADM", 1);
            return sales;
        }

        private Sale MakeSale(params (string Code, int Qty)[] lines)
        {
            var sales = Sales();
            foreach (var (code, qty) in lines) sales.AddItem(code, qty);
            return sales.CompleteSale(1000000000, 0, 0, "", "", "");
        }

        private OutboxRouter Router(InMemoryMirrorSink sink = null) =>
            new OutboxRouter(_db, _queue, sink ?? _sink, _log, new[] { "sales" }, _clock);

        private void Exec(string sql)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private List<IDictionary<string, object>> CloudLines(string journalNo) =>
            _sink.Table("sale_items").Values
                .Where(l => (string)l["journal_no"] == journalNo)
                .OrderBy(l => Convert.ToInt64(l["id"]))
                .ToList();

        private string LastErrorOf(string journalNo)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT last_error FROM sync_queue WHERE table_name = 'sales' AND record_key = @k ORDER BY id DESC LIMIT 1";
            cmd.Parameters.AddWithValue("@k", journalNo);
            return cmd.ExecuteScalar() as string;
        }

        private long CountWhere(string where)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sync_queue WHERE " + where;
            return (long)cmd.ExecuteScalar();
        }

        private List<SyncQueueEntry> PendingSales() => _queue.GetPendingCloud(100, new[] { "sales" });

        [Test]
        public async Task ASaleWithNLines_UploadsTheHeaderAndNLines_InOrder_WithTheQuantityTimes100()
        {
            var sale = MakeSale(("P001", 3), ("P002", 1), ("P003", 12));

            int shipped = await Router().TickAsync(100, CancellationToken.None);

            shipped.Should().Be(1);
            _sink.Table("sales").Keys.Should().Equal(sale.JournalNo);
            var lines = CloudLines(sale.JournalNo);
            lines.Select(l => (string)l["product_code"]).Should().Equal("P001", "P002", "P003");
            // The till holds plain units, the cloud x100.
            lines.Select(l => Convert.ToInt64(l["quantity"])).Should().Equal(300L, 100L, 1200L);
            // Money is x100 on both sides: not rescaled.
            lines.Select(l => Convert.ToInt64(l["value"])).Should().Equal(
                3 * 2500000L, 2500000L, 12 * 2500000L);
            // The cloud assigns the ids; the till sends none.
            lines.Select(l => Convert.ToInt64(l["id"])).Should().Equal(
                InMemoryMirrorSink.FirstLineId, InMemoryMirrorSink.FirstLineId + 1, InMemoryMirrorSink.FirstLineId + 2);
            PendingSales().Should().BeEmpty("marked sent after the transaction committed");
        }

        [Test]
        public async Task TheTillSendsNoLineId()
        {
            MakeSale(("P001", 1));
            var captured = new List<IDictionary<string, object>>();
            var spy = new SpySink(_sink, captured);

            await new OutboxRouter(_db, _queue, spy, NullLogger<OutboxRouter>.Instance, new[] { "sales" })
                .TickAsync(100, CancellationToken.None);

            captured.Should().ContainSingle();
            captured[0].Keys.Should().NotContain("id");
        }

        [Test]
        public async Task SendingTheSameSaleTwice_ChangesNothing_NeitherRowsNorLineIds()
        {
            var sale = MakeSale(("P001", 2), ("P002", 5));
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            var firstIds = CloudLines(sale.JournalNo).Select(l => Convert.ToInt64(l["id"])).ToList();
            long nextIdAfterFirst = _sink.NextLineId;

            // A print count update re-queues the sale (UPDATE trigger): a second upload.
            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            PendingSales().Should().HaveCount(1);
            await router.TickAsync(100, CancellationToken.None);

            CloudLines(sale.JournalNo).Select(l => Convert.ToInt64(l["id"])).Should().Equal(firstIds, "no churn");
            _sink.NextLineId.Should().Be(nextIdAfterFirst, "no line was inserted again");
            _sink.LineInsertStatements.Should().Be(1, "only the first send wrote lines");
            _sink.Table("sales").Should().HaveCount(1);
            _sink.Table("sale_items").Should().HaveCount(2);
        }

        [Test]
        public async Task ACrashBetweenTheCloudCommitAndTheLocalMark_ResendChangesNothing()
        {
            var sale = MakeSale(("P001", 4), ("P003", 1));
            await Router().TickAsync(100, CancellationToken.None);
            var before = CloudLines(sale.JournalNo).Select(l => (Convert.ToInt64(l["id"]), Convert.ToInt64(l["quantity"]))).ToList();

            // The process died after the cloud committed and before the local mark: the queue
            // row is still unsent although the cloud has the sale.
            Exec("UPDATE sync_queue SET cloud_synced = 0, cloud_synced_at = NULL WHERE table_name = 'sales'");
            PendingSales().Should().NotBeEmpty();
            await Router().TickAsync(100, CancellationToken.None);

            CloudLines(sale.JournalNo).Select(l => (Convert.ToInt64(l["id"]), Convert.ToInt64(l["quantity"]))).Should().Equal(before);
            _sink.Table("sales").Should().HaveCount(1);
            _sink.LineInsertStatements.Should().Be(1, "the re-send compared the lines and wrote none");
            PendingSales().Should().BeEmpty();
        }

        [Test]
        public async Task TheSaleIsMarkedSentRightAfterItsOwnTransaction_NotAtTheEndOfTheBatch()
        {
            var first = MakeSale(("P001", 1));
            var second = MakeSale(("P002", 1));
            _sink.FailAfterSales = 1; // the link drops after the first sale committed

            await Router().TickAsync(100, CancellationToken.None);

            // The first sale was marked the moment its transaction ended; the second stays unsent.
            PendingSales().Select(e => e.RecordKey).Should().Equal(new[] { second.JournalNo });
            _sink.Table("sales").Keys.Should().Equal(first.JournalNo);
        }

        [Test]
        public async Task ChangedLines_AreRefused_AndTheCloudLinesAreLeftAsTheyWere()
        {
            var sale = MakeSale(("P001", 2), ("P002", 1));
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            var before = CloudLines(sale.JournalNo).Select(l => (Convert.ToInt64(l["id"]), Convert.ToInt64(l["quantity"]))).ToList();
            long nextId = _sink.NextLineId;
            var headerBefore = new Dictionary<string, object>(_sink.Table("sales")[sale.JournalNo]);

            Exec($"UPDATE sale_items SET quantity = 7, value = 7 * unit_price WHERE journal_no = '{sale.JournalNo}' AND product_code = 'P001'");
            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            await router.TickAsync(100, CancellationToken.None);

            CloudLines(sale.JournalNo).Select(l => (Convert.ToInt64(l["id"]), Convert.ToInt64(l["quantity"]))).Should().Equal(before);
            _sink.NextLineId.Should().Be(nextId, "nothing was inserted");
            _sink.Table("sale_items").Should().HaveCount(2, "nothing was deleted either");
            _sink.Table("sales")[sale.JournalNo]["print_count"].Should().Be(headerBefore["print_count"],
                "the header was rolled back with the lines: the sale is refused whole");
            router.LastTickRefused.Should().Be(1);
            _queue.CountCloudJournalConflicts().Should().Be(1);
            PendingSales().Should().ContainSingle();
            LastErrorOf(sale.JournalNo).Should().StartWith("journal_conflict").And.Contain("lines_conflict");
            _log.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Message.Contains("lines_conflict") && l.Message.Contains(sale.JournalNo));
        }

        [Test]
        public async Task ALinesConflict_IsAskedAgainOnTheSlowSchedule_NotEveryTick()
        {
            var sale = MakeSale(("P001", 2));
            await Router().TickAsync(100, CancellationToken.None);
            Exec($"UPDATE sale_items SET quantity = 9, value = 9 * unit_price WHERE journal_no = '{sale.JournalNo}'");
            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            int callsAfterRefusal = _sink.UploadSalesCalls;

            await router.TickAsync(100, CancellationToken.None);
            _sink.UploadSalesCalls.Should().Be(callsAfterRefusal, "a refused sale is not asked on every tick");

            _clock.UtcNow = _clock.UtcNow.Add(OutboxRouter.RefusedRetryInterval).AddSeconds(1);
            await router.TickAsync(100, CancellationToken.None);
            _sink.UploadSalesCalls.Should().Be(callsAfterRefusal + 1, "asked again once the retry interval has passed");
            _log.Lines.Count(l => l.Message.Contains("lines_conflict") && l.Message.Contains("REFUSED"))
                .Should().Be(1, "named once; later retries are covered by the count line");
        }

        [Test]
        public async Task ALinesConflict_ThatTheCloudSideSettles_IsSentOnTheNextRetry()
        {
            var sale = MakeSale(("P001", 2));
            await Router().TickAsync(100, CancellationToken.None);
            var cloud = _sink.Table("sale_items").Values.Single();
            cloud["quantity"] = 999L; // somebody changed the cloud line
            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            router.LastTickRefused.Should().Be(1);

            cloud["quantity"] = 200L; // the cloud line is back to what the till sold
            _clock.UtcNow = _clock.UtcNow.Add(OutboxRouter.RefusedRetryInterval).AddSeconds(1);
            await router.TickAsync(100, CancellationToken.None);

            PendingSales().Should().BeEmpty();
            _queue.CountCloudJournalConflicts().Should().Be(0);
            _sink.Table("sale_items").Should().HaveCount(1);
        }

        [Test]
        public async Task AVoid_ChangesTheHeaderControl_AndLeavesTheLinesAlone()
        {
            var sale = MakeSale(("P001", 2), ("P002", 3));
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            var before = CloudLines(sale.JournalNo).Select(l => (Convert.ToInt64(l["id"]), Convert.ToInt64(l["quantity"]))).ToList();
            long nextId = _sink.NextLineId;

            Sales().VoidSale(sale.JournalNo);
            await router.TickAsync(100, CancellationToken.None);

            Convert.ToInt32(_sink.Table("sales")[sale.JournalNo]["control"]).Should().Be(3);
            CloudLines(sale.JournalNo).Select(l => (Convert.ToInt64(l["id"]), Convert.ToInt64(l["quantity"]))).Should().Equal(before);
            _sink.NextLineId.Should().Be(nextId);
            router.LastTickRefused.Should().Be(0, "a void passes the guard");
            PendingSales().Should().BeEmpty();
        }

        [Test]
        public async Task ARefusedHeader_WritesNoLinesAndStaysUnsent()
        {
            var sale = MakeSale(("P001", 2));
            _sink.Table("sales")[sale.JournalNo] = new Dictionary<string, object>
            {
                ["journal_no"] = sale.JournalNo, ["doc_date"] = "2020-01-01", ["total_value"] = 1L
            };

            var router = Router();
            await router.TickAsync(100, CancellationToken.None);

            router.LastTickRefused.Should().Be(1);
            _sink.Table("sale_items").Should().BeEmpty("a refused header writes nothing else for the sale");
            _sink.Table("sales")[sale.JournalNo]["doc_date"].Should().Be("2020-01-01", "the real sale is not overwritten");
            _queue.CountCloudJournalConflicts().Should().Be(1);
            PendingSales().Should().ContainSingle();
        }

        [Test]
        public async Task ARefusedSale_DoesNotHoldBackTheNextSale()
        {
            var bad = MakeSale(("P001", 1));
            var good = MakeSale(("P002", 1));
            _sink.Table("sales")[bad.JournalNo] = new Dictionary<string, object>
            {
                ["journal_no"] = bad.JournalNo, ["doc_date"] = "2020-01-01", ["total_value"] = 1L
            };

            await Router().TickAsync(100, CancellationToken.None);

            CloudLines(good.JournalNo).Should().ContainSingle();
            CloudLines(bad.JournalNo).Should().BeEmpty();
        }

        [Test]
        public async Task ASaleTheCloudRejects_IsRolledBack_HeldBack_AndDoesNotStopTheOthers()
        {
            var rejected = MakeSale(("P003", 1));
            var fine = MakeSale(("P001", 1));
            _sink.RejectedProducts.Add("P003");

            var router = Router();
            await router.TickAsync(100, CancellationToken.None);

            // The rejected sale left no header behind.
            _sink.Table("sales").Keys.Should().Equal(new[] { fine.JournalNo });
            CloudLines(rejected.JournalNo).Should().BeEmpty();
            router.LastTickRefused.Should().Be(1);
            _queue.CountCloudJournalConflicts().Should().Be(1);
            PendingSales().Should().ContainSingle(e => e.RecordKey == rejected.JournalNo);
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT last_error FROM sync_queue WHERE record_key = @k AND cloud_synced = 0";
            cmd.Parameters.AddWithValue("@k", rejected.JournalNo);
            ((string)cmd.ExecuteScalar()).Should().Contain("rejected").And.Contain("23503");
        }

        [Test]
        public async Task ARejectedSale_IsSentOnceTheCloudAcceptsIt()
        {
            var sale = MakeSale(("P003", 2));
            _sink.RejectedProducts.Add("P003");
            var clock = new RetryClock();
            var router = new OutboxRouter(_db, _queue, _sink, NullLogger<OutboxRouter>.Instance, new[] { "sales" }, clock);
            await router.TickAsync(100, CancellationToken.None);
            CloudLines(sale.JournalNo).Should().BeEmpty();

            _sink.RejectedProducts.Clear(); // the cloud learned the product
            clock.UtcNow = clock.UtcNow.Add(OutboxRouter.RefusedRetryInterval).AddSeconds(1);
            await router.TickAsync(100, CancellationToken.None);

            CloudLines(sale.JournalNo).Should().ContainSingle().Which["quantity"].Should().Be(200L);
            PendingSales().Should().BeEmpty();
            _queue.CountCloudJournalConflicts().Should().Be(0);
        }

        private sealed class RetryClock : IClock
        {
            public DateTime UtcNow { get; set; } = new DateTime(2026, 12, 16, 3, 0, 0, DateTimeKind.Utc);
            public DateTime Now => UtcNow.AddHours(8);
        }

        [Test]
        public async Task ASaleWithNoLocalLines_NeverDeletesTheCloudLines()
        {
            var sale = MakeSale(("P001", 2));
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            var before = CloudLines(sale.JournalNo).Select(l => Convert.ToInt64(l["id"])).ToList();

            Exec($"DELETE FROM sale_items WHERE journal_no = '{sale.JournalNo}'");
            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            await router.TickAsync(100, CancellationToken.None);

            CloudLines(sale.JournalNo).Select(l => Convert.ToInt64(l["id"])).Should().Equal(before,
                "nothing local to say about the lines: the cloud keeps what it has");
        }

        [Test]
        public async Task TwentyOfflineSales_AreAllInTheCloudAfterTheLinkReturns()
        {
            var made = Enumerable.Range(0, 20).Select(_ => MakeSale(("P001", 1), ("P002", 2))).ToList();
            _sink.FailNext = true; // offline
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            PendingSales().Should().HaveCount(20);
            _sink.Table("sales").Should().BeEmpty();

            await router.TickAsync(100, CancellationToken.None); // back online

            _sink.Table("sales").Keys.Should().BeEquivalentTo(made.Select(s => s.JournalNo));
            _sink.Table("sale_items").Should().HaveCount(40);
            PendingSales().Should().BeEmpty();
        }

        [Test]
        public async Task ASingleTill_UploadsWithoutTheLanPush()
        {
            var sale = MakeSale(("P001", 1));
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sync_queue WHERE table_name = 'sales' AND status = 'pending'";
                ((long)cmd.ExecuteScalar()).Should().BeGreaterThan(0, "nothing marked it status='synced'");
            }

            await Router().TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(sale.JournalNo);
        }

        [Test]
        public async Task ALanRegister_StillWaitsForTheLanPush()
        {
            var cfg = new ConfigRepository(_db);
            cfg.Set("sync_enabled", "true");
            cfg.Set("sync_hub_share", "C:\\kasir\\sync");
            MakeSale(("P001", 1));

            await Router().TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Should().BeEmpty("multi-register behaviour is unchanged");
            Exec("UPDATE sync_queue SET status = 'synced'");
            await Router().TickAsync(100, CancellationToken.None);
            _sink.Table("sales").Should().HaveCount(1);
        }

        // ---- own journals only (a till uploads only the sales it wrote) ----

        private void QueueARowForJournal(string journalNo)
        {
            Exec("INSERT INTO sync_queue (register_id, table_name, record_key, operation) " +
                 $"VALUES ('01', 'sales', '{journalNo}', 'I')");
        }

        [Test]
        public async Task ALegacyJournal_IsNeverUploaded_AndIsMarkedNotForUpload()
        {
            var own = MakeSale(("P001", 1));
            QueueARowForJournal("GHIST-20260101");
            QueueARowForJournal("RKL-2612-0001");

            await Router().TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(own.JournalNo);
            _sink.Table("sale_items").Values.Select(l => (string)l["journal_no"]).Distinct().Should().Equal(own.JournalNo);
            CountWhere("table_name = 'sales' AND cloud_synced = 2").Should().Be(2);
            CountWhere("table_name = 'sales' AND cloud_synced = 0").Should().Be(0, "nothing stays unsent forever");
            LastErrorOf("GHIST-20260101").Should().StartWith("not_for_upload").And.Contain("GHIST-20260101");
            CountWhere("record_key = 'GHIST-20260101' AND cloud_synced_at IS NOT NULL").Should().Be(0,
                "a row never uploaded does not claim an upload time");
            _queue.CountCloudJournalConflicts().Should().Be(0);
            _log.Lines.Should().Contain(l => l.Level == LogLevel.Information && l.Message.Contains("not for upload") && l.Message.Contains("2 queued"));
            _log.Lines.Should().NotContain(l => l.Level == LogLevel.Warning, "a legacy journal is not a sale of this till");
        }

        [Test]
        public async Task AnotherRegistersReceipt_IsNeverUploaded_StaysUnsent_AndIsNamedInOneWarning()
        {
            var own = MakeSale(("P001", 1));
            QueueARowForJournal("KLR-02-2612-0001");
            var router = Router();

            await router.TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(own.JournalNo);
            _sink.Table("sale_items").Values.Select(l => (string)l["journal_no"]).Distinct().Should().Equal(own.JournalNo);
            CountWhere("record_key = 'KLR-02-2612-0001' AND cloud_synced = 0").Should().Be(1,
                "possibly this till's own sale under an old register number: never dropped");
            CountWhere("cloud_synced = 2").Should().Be(0, "a till receipt is never marked not for upload");
            LastErrorOf("KLR-02-2612-0001").Should().StartWith(SyncQueueRepository.ForeignRegisterMarker).And.Contain("KLR-02-2612-0001");
            _queue.CountCloudUnsent(new[] { "sales" }).Should().Be(1, "stays above zero until the till is re-paired");
            _queue.CountCloudJournalConflicts().Should().Be(0, "not a refusal by the upload guard");
            var warnings = _log.Lines.Where(l => l.Level == LogLevel.Warning).ToList();
            warnings.Should().ContainSingle();
            warnings[0].Message.Should().Contain("sale").And.Contain("KLR-02-2612-0001").And.Contain("re-pair").And.Contain("01");

            // Said once, not on every tick; again after the interval so a log reader still sees it.
            await router.TickAsync(100, CancellationToken.None);
            await router.TickAsync(100, CancellationToken.None);
            _log.Lines.Count(l => l.Level == LogLevel.Warning).Should().Be(1);
            _clock.UtcNow = _clock.UtcNow.Add(OutboxRouter.RefusedRetryInterval).AddSeconds(1);
            await router.TickAsync(100, CancellationToken.None);
            _log.Lines.Count(l => l.Level == LogLevel.Warning).Should().Be(2);
            _sink.Table("sales").Keys.Should().Equal(own.JournalNo); // the other register's sale is still not uploaded
        }

        [Test]
        public async Task ARegisterChange_KeepsTheOldRegistersSalesUnsent_AndUploadsTheNewOnes()
        {
            var old = MakeSale(("P001", 1));
            new ConfigRepository(_db).Set("register_id", "02");
            var fresh = MakeSale(("P002", 1));
            fresh.JournalNo.Should().StartWith("KLR-02-");

            await Router().TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(fresh.JournalNo);
            CloudLines(old.JournalNo).Should().BeEmpty("no lines for a journal this register did not write");
            CountWhere($"record_key = '{old.JournalNo}' AND cloud_synced = 0").Should().BeGreaterThan(0,
                "the sale the till made before the change is not lost");
            CountWhere("cloud_synced = 2").Should().Be(0);
            _log.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Message.Contains(old.JournalNo));
        }

        [Test]
        public async Task ARegisterChangedBack_UploadsTheHeldSalesAgain_AndClearsTheNote()
        {
            var old = MakeSale(("P001", 1));
            var config = new ConfigRepository(_db);
            config.Set("register_id", "02");
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            _sink.Table("sales").Should().BeEmpty();

            config.Set("register_id", "01");
            await router.TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(old.JournalNo);
            CountWhere($"record_key = '{old.JournalNo}' AND cloud_synced = 1").Should().BeGreaterThan(0);
            LastErrorOf(old.JournalNo).Should().BeNull("the note about another register is gone once it was uploaded");
        }

        [Test]
        public async Task ManyOtherRegisterSales_DoNotStarveTheOwnSalesBehindThem()
        {
            for (int i = 1; i <= 5; i++) QueueARowForJournal($"KLR-02-2612-{i:D4}");
            var own = MakeSale(("P001", 1));
            var router = Router();

            // A batch of 2 holds only other-register rows at first; they sort behind the rest
            // once noted, so the own sale is reached after a few ticks, not never.
            for (int i = 0; i < 4 && _sink.Table("sales").Count == 0; i++)
                await router.TickAsync(2, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(own.JournalNo);
            CountWhere("record_key LIKE 'KLR-02-%' AND cloud_synced = 0").Should().Be(5);
        }

        [Test]
        public async Task AnInvalidRegisterId_UploadsNothing_AndMarksNothing()
        {
            MakeSale(("P001", 1));
            new ConfigRepository(_db).Set("register_id", "main");
            var router = Router();

            await router.TickAsync(100, CancellationToken.None);
            await router.TickAsync(100, CancellationToken.None);

            _sink.UploadSalesCalls.Should().Be(0);
            _sink.Table("sales").Should().BeEmpty();
            CountWhere("cloud_synced = 2").Should().Be(0, "nothing could be classified");
            PendingSales().Should().NotBeEmpty();
            _log.Lines.Count(l => l.Level == LogLevel.Error && l.Message.Contains("register_id 'main'"))
                .Should().Be(1, "said once, not on every tick");
        }

        [Test]
        public async Task ANotForUploadRow_NeverComesBack_EvenOnceTheRetryIntervalPasses()
        {
            QueueARowForJournal("GHIST-20260101");
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);

            _clock.UtcNow = _clock.UtcNow.Add(OutboxRouter.RefusedRetryInterval).AddSeconds(1);
            await router.TickAsync(100, CancellationToken.None);

            _sink.UploadSalesCalls.Should().Be(0);
            CountWhere("cloud_synced = 2").Should().Be(1);
        }

        // ---- a missing privilege in the cloud database (SQLSTATE 42501) ----

        [Test]
        public async Task AMissingPrivilege_IsOneClearLogLine_AndTheSalesStayUnsent()
        {
            MakeSale(("P001", 1));
            _sink.PermissionDeniedMessage =
                "permission denied for sequence sale_items_id_seq: the cloud role needs USAGE on public.sale_items_id_seq";
            var router = Router();

            await router.TickAsync(100, CancellationToken.None);
            await router.TickAsync(100, CancellationToken.None);
            await router.TickAsync(100, CancellationToken.None);

            var errors = _log.Lines.Where(l => l.Level == LogLevel.Error).ToList();
            errors.Should().ContainSingle("the same grant problem is not repeated every tick");
            errors[0].Message.Should().Contain("sale_items_id_seq").And.Contain("USAGE");
            PendingSales().Should().ContainSingle("unsent, to be retried once the grant is fixed");
            _queue.CountCloudJournalConflicts().Should().Be(0, "not the sale's fault");

            _clock.UtcNow = _clock.UtcNow.Add(OutboxRouter.RefusedRetryInterval).AddSeconds(1);
            await router.TickAsync(100, CancellationToken.None);
            _log.Lines.Count(l => l.Level == LogLevel.Error).Should().Be(2, "repeated after the interval, so a log reader still sees it");

            _sink.PermissionDeniedMessage = null;
            await router.TickAsync(100, CancellationToken.None);
            PendingSales().Should().BeEmpty();
        }

        // ---- the switch: without cloud_upload_enabled a sale goes up as it always did ----

        [Test]
        public async Task WithoutTheSwitch_ASaleGoesUpAsHeaderOnly_ThroughTheGuard_AndNoLines()
        {
            new ConfigRepository(_db).Set("cloud_upload_enabled", "false");
            var sale = MakeSale(("P001", 1));
            Exec("UPDATE sync_queue SET status = 'synced'"); // what the LAN push does

            await Router().TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(sale.JournalNo);
            _sink.Table("sale_items").Should().BeEmpty("lines go up only with the switch on");
            _sink.UploadSalesCalls.Should().Be(0);
        }

        [Test]
        public async Task WithoutTheSwitch_AnotherRegistersJournal_IsNotMarkedNotForUpload()
        {
            new ConfigRepository(_db).Set("cloud_upload_enabled", "false");
            QueueARowForJournal("GHIST-20260101");
            Exec("UPDATE sync_queue SET status = 'synced'"); // read by the strict reader

            await Router().TickAsync(100, CancellationToken.None);

            CountWhere("cloud_synced = 2").Should().Be(0, "the own-journal rule belongs to the switch");
        }

        // Records every sale's lines the router hands to the sink.
        private sealed class SpySink : Kasir.CloudSync.Sinks.IMirrorSink
        {
            private readonly InMemoryMirrorSink _inner;
            private readonly List<IDictionary<string, object>> _lines;
            public SpySink(InMemoryMirrorSink inner, List<IDictionary<string, object>> lines) { _inner = inner; _lines = lines; }

            public Task<int> UpsertAsync(Kasir.CloudSync.Generation.TableMapping mapping,
                IReadOnlyCollection<IDictionary<string, object>> rows, CancellationToken ct) =>
                _inner.UpsertAsync(mapping, rows, ct);

            public Task<IReadOnlyCollection<long>> UpsertMatchingAsync(Kasir.CloudSync.Generation.TableMapping mapping,
                IReadOnlyCollection<IDictionary<string, object>> rows, IReadOnlyList<string> identityColumns,
                string returningColumn, CancellationToken ct) =>
                _inner.UpsertMatchingAsync(mapping, rows, identityColumns, returningColumn, ct);

            public Task<IReadOnlyCollection<string>> UpsertGuardedAsync(Kasir.CloudSync.Generation.TableMapping mapping,
                IReadOnlyCollection<IDictionary<string, object>> rows, IReadOnlyList<string> identityColumns,
                CancellationToken ct) =>
                _inner.UpsertGuardedAsync(mapping, rows, identityColumns, ct);

            public Task UploadSalesAsync(Kasir.CloudSync.Generation.TableMapping headerMapping,
                Kasir.CloudSync.Generation.TableMapping lineMapping,
                IReadOnlyList<Kasir.CloudSync.Sinks.SaleUpload> sales, IReadOnlyList<string> identityColumns,
                Action<Kasir.CloudSync.Sinks.SaleUploadResult> onResult, CancellationToken ct)
            {
                foreach (var s in sales) _lines.AddRange(s.Lines);
                return _inner.UploadSalesAsync(headerMapping, lineMapping, sales, identityColumns, onResult, ct);
            }
        }
    }
}
