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
    // Step 0 safety: the cloud upsert for sales is keyed on journal_no. If a till ever
    // reissues a receipt number, a DIFFERENT sale must not silently overwrite the real one.
    // A different sale = doc_date differs OR total_value (net sale amount) differs. A
    // legitimate re-send (same sale, e.g. a void: only control/changed_by/changed_at move)
    // must pass.
    [TestFixture]
    public class SalesUploadGuardTests
    {
        private SqliteConnection _db;
        private InMemoryMirrorSink _sink;
        private SyncQueueRepository _queue;
        private TestClock _clock;
        private ListLogger _log;

        // The router's own retry schedule for refused sales runs on this clock.
        private sealed class TestClock : IClock
        {
            public DateTime UtcNow { get; set; } = new DateTime(2026, 10, 9, 3, 0, 0, DateTimeKind.Utc);
            public DateTime Now => UtcNow.AddHours(8);
        }

        private sealed class ListLogger : ILogger<OutboxRouter>
        {
            public List<(LogLevel Level, string Message)> Lines { get; } = new List<(LogLevel, string)>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Lines.Add((logLevel, formatter(state, exception)));
        }

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 10, 9, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-7);
        }

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _sink = new InMemoryMirrorSink();
            _queue = new SyncQueueRepository(_db);
            _clock = new TestClock();
            _log = new ListLogger();
            new ConfigRepository(_db).Set("register_id", "01");
            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = "P001", Name = "LAMPU 10W", Price = 2500000, CostPrice = 1800000,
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

        private Sale MakeSale(int qty = 1)
        {
            var sales = Sales();
            sales.AddItem("P001", qty);
            return sales.CompleteSale(100000000, 0, 0, "", "", "");
        }

        private void MarkQueueLanSynced()
        {
            Exec("UPDATE sync_queue SET status = 'synced' WHERE status <> 'synced'");
        }

        private void Exec(string sql)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        // Queue rows still to be sent to the cloud, sales only (the product insert in
        // SetUp queues a products row that is outside the push scope).
        private System.Collections.Generic.List<SyncQueueEntry> PendingSales() =>
            _queue.GetPendingCloud(100, new[] { "sales" });

        private OutboxRouter Router() =>
            new OutboxRouter(_db, _queue, _sink, _log, new[] { "sales" }, _clock);

        private void CloudHoldsADifferentSale(string journalNo)
        {
            _sink.Table("sales")[journalNo] = new Dictionary<string, object>
            {
                ["journal_no"] = journalNo, ["doc_date"] = "2020-01-01", ["total_value"] = 1L
            };
        }

        [Test]
        public async Task SameSaleSentTwice_IsOneCloudRow_AndNoRefusal()
        {
            var sale = MakeSale();
            MarkQueueLanSynced();
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);

            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            MarkQueueLanSynced();
            await router.TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Equal(sale.JournalNo);
            Convert.ToInt32(_sink.Table("sales")[sale.JournalNo]["print_count"]).Should().Be(1, "the legitimate re-send updated the row");
            router.LastTickRefused.Should().Be(0);
            _queue.CountCloudJournalConflicts().Should().Be(0);
            PendingSales().Should().BeEmpty();
        }

        [Test]
        public async Task VoidReSend_Passes_BecauseDateAndTotalAreUnchanged()
        {
            var sale = MakeSale();
            MarkQueueLanSynced();
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            Convert.ToInt32(_sink.Table("sales")[sale.JournalNo]["control"]).Should().Be(1);

            Sales().VoidSale(sale.JournalNo);
            MarkQueueLanSynced();
            await router.TickAsync(100, CancellationToken.None);

            Convert.ToInt32(_sink.Table("sales")[sale.JournalNo]["control"]).Should().Be(3, "the void reached the cloud");
            router.LastTickRefused.Should().Be(0);
            _queue.CountCloudJournalConflicts().Should().Be(0);
            PendingSales().Should().BeEmpty();
        }

        [TestCase("doc_date", "2026-10-08")]
        [TestCase("total_value", "999")]
        public async Task DifferentSaleUnderTheSameJournalNo_IsRefused_CloudRowUnchanged_QueueRowStaysUnsent(
            string column, string cloudValue)
        {
            var sale = MakeSale();
            MarkQueueLanSynced();
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);

            // The cloud already holds ANOTHER sale under this journal_no.
            var cloudRow = _sink.Table("sales")[sale.JournalNo];
            cloudRow[column] = column == "total_value" ? (object)long.Parse(cloudValue) : cloudValue;
            var cloudBefore = new System.Collections.Generic.Dictionary<string, object>(cloudRow);
            // ... and the till sends a (re)issued sale with the same number.
            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            MarkQueueLanSynced();

            await router.TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Should().ContainSingle();
            _sink.Table("sales")[sale.JournalNo].Should().BeEquivalentTo(cloudBefore, "nothing is written for a refused key");
            var pending = PendingSales();
            pending.Should().ContainSingle();
            pending[0].CloudSynced.Should().Be(0);
            pending[0].LastError.Should().StartWith(SyncQueueRepository.JournalConflictMarker);
            router.LastTickRefused.Should().Be(1);
            _queue.CountCloudJournalConflicts().Should().Be(1);
        }

        [Test]
        public async Task RefusalOfOneSale_DoesNotHoldBackTheOthersInTheSameBatch()
        {
            var first = MakeSale();
            var second = MakeSale();
            MarkQueueLanSynced();
            var router = Router();
            // The cloud holds another sale under the FIRST number only.
            await _sink.UpsertAsync(Kasir.CloudSync.Generation.TableMappings.Sales, new[]
            {
                (System.Collections.Generic.IDictionary<string, object>)new System.Collections.Generic.Dictionary<string, object>
                {
                    ["journal_no"] = first.JournalNo, ["doc_date"] = "2020-01-01", ["total_value"] = 1L
                }
            }, CancellationToken.None);

            await router.TickAsync(100, CancellationToken.None);

            _sink.Table("sales")[first.JournalNo]["doc_date"].Should().Be("2020-01-01", "the real cloud sale is untouched");
            _sink.Table("sales").Keys.Should().Contain(second.JournalNo, "the other sale shipped");
            PendingSales().Select(e => e.RecordKey).Should().Equal(first.JournalNo);
            _queue.CountCloudJournalConflicts().Should().Be(1);
        }

        [Test]
        public async Task RefusedSale_IsAskedAgainOnlyEveryTenMinutes_AndShipsOnceTheConflictIsResolved()
        {
            var sale = MakeSale();
            MarkQueueLanSynced();
            var router = Router();
            CloudHoldsADifferentSale(sale.JournalNo);

            await router.TickAsync(100, CancellationToken.None);
            router.LastTickRefused.Should().Be(1);
            int callsAfterFirst = _sink.Calls;

            await router.TickAsync(100, CancellationToken.None);
            _clock.UtcNow = _clock.UtcNow.AddMinutes(9);
            await router.TickAsync(100, CancellationToken.None);

            _sink.Calls.Should().Be(callsAfterFirst, "no ask to the cloud inside the 10-minute wait");
            router.LastTickRefused.Should().Be(0, "a tick that did not ask has nothing to refuse");
            _queue.CountCloudJournalConflicts().Should().Be(1, "still held back, still one sale");

            _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
            await router.TickAsync(100, CancellationToken.None);
            _sink.Calls.Should().Be(callsAfterFirst + 1, "asked again at 10 minutes");
            router.LastTickRefused.Should().Be(1, "the cloud still disagrees");

            _sink.Table("sales").Remove(sale.JournalNo); // the operator resolves the clash in the cloud
            _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
            await router.TickAsync(100, CancellationToken.None);

            _sink.Table("sales")[sale.JournalNo]["doc_date"].Should().Be("2026-10-09");
            router.LastTickRefused.Should().Be(0);
            router.ConflictedSales.Should().Be(0);
            _queue.CountCloudJournalConflicts().Should().Be(0);
            PendingSales().Should().BeEmpty();
            _queue.GetPendingCloud(100, new[] { "sales" }).Should().BeEmpty();
            LastErrorsOfSale(sale.JournalNo).Should().OnlyContain(e => e == null, "the refusal note is cleared once the sale is in the cloud");
        }

        // N4: with more refused sales than one batch, every one of them must still be asked
        // again (the old retry re-read the same first batch forever).
        [Test]
        public async Task MoreRefusedSalesThanOneBatch_AreAllAskedAgain_OnePagePerRetry()
        {
            var sales = Enumerable.Range(0, 5).Select(_ => MakeSale()).ToList();
            MarkQueueLanSynced();
            var router = Router();
            foreach (var sale in sales) CloudHoldsADifferentSale(sale.JournalNo);
            await router.TickAsync(100, CancellationToken.None);
            router.ConflictedSales.Should().Be(5);
            int queueRows = PendingSales().Count;
            queueRows.Should().BeGreaterThanOrEqualTo(5);
            _sink.BatchSizes.Clear();

            // Still refused: pages of 2 walk through all queue rows in order, then wrap around.
            var expected = new System.Collections.Generic.List<int>();
            for (int left = queueRows; left > 0; left -= 2) expected.Add(Math.Min(2, left));
            expected.Add(2); // wrapped: the first page again
            var asked = new System.Collections.Generic.List<int>();
            for (int round = 0; round < expected.Count; round++)
            {
                _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
                await router.TickAsync(2, CancellationToken.None);
                asked.Add(_sink.BatchSizes.Last());
            }
            asked.Should().Equal(expected);
            _queue.CountCloudJournalConflicts().Should().Be(5, "all five are still held back");
        }

        [Test]
        public async Task MoreRefusedSalesThanOneBatch_AllShipOnceTheConflictsAreResolved()
        {
            var sales = Enumerable.Range(0, 5).Select(_ => MakeSale()).ToList();
            MarkQueueLanSynced();
            var router = Router();
            foreach (var sale in sales) CloudHoldsADifferentSale(sale.JournalNo);
            await router.TickAsync(100, CancellationToken.None);
            router.ConflictedSales.Should().Be(5);
            foreach (var sale in sales) _sink.Table("sales").Remove(sale.JournalNo); // the clashes are resolved in the cloud

            int round = 0;
            while (router.ConflictedSales > 0 && round++ < 10)
            {
                _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
                await router.TickAsync(2, CancellationToken.None);
            }

            router.ConflictedSales.Should().Be(0);
            _sink.Table("sales").Keys.Should().BeEquivalentTo(sales.Select(s => s.JournalNo));
            PendingSales().Should().BeEmpty();
            round.Should().BeLessThanOrEqualTo(5, "pages of 2 reach all 5 sales in about three retries, one per 10 minutes");
        }

        [Test]
        public async Task RefusedSale_DoesNotSlowOtherSales_TheyShipOnEveryTick()
        {
            var refused = MakeSale();
            MarkQueueLanSynced();
            var router = Router();
            CloudHoldsADifferentSale(refused.JournalNo);
            await router.TickAsync(100, CancellationToken.None);

            var fresh = MakeSale();
            MarkQueueLanSynced();
            _clock.UtcNow = _clock.UtcNow.AddSeconds(30); // well inside the refused sale's wait
            await router.TickAsync(100, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Contain(fresh.JournalNo);
            router.LastTickRefused.Should().Be(0);
        }

        [Test]
        public async Task RefusedSale_WaitStartsWithTheFirstRefusal_NotBefore()
        {
            // No refused rows yet: idle ticks must not start a wait that would delay a later refusal's retry.
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            await router.TickAsync(100, CancellationToken.None);

            var sale = MakeSale();
            MarkQueueLanSynced();
            CloudHoldsADifferentSale(sale.JournalNo);
            await router.TickAsync(100, CancellationToken.None);
            router.LastTickRefused.Should().Be(1);

            _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
            await router.TickAsync(100, CancellationToken.None);
            router.LastTickRefused.Should().Be(1, "asked again after exactly the interval, counted from the refusal");

            _clock.UtcNow = _clock.UtcNow.AddMinutes(9);
            await router.TickAsync(100, CancellationToken.None);
            router.LastTickRefused.Should().Be(0, "and the wait restarts with every retry");
        }

        [Test]
        public async Task ConflictCount_IsLoggedOncePerChange_NotEveryTick()
        {
            var sale = MakeSale();
            MarkQueueLanSynced();
            var router = Router();
            CloudHoldsADifferentSale(sale.JournalNo);

            await router.TickAsync(100, CancellationToken.None);
            await router.TickAsync(100, CancellationToken.None);
            _clock.UtcNow = _clock.UtcNow.AddMinutes(10);
            await router.TickAsync(100, CancellationToken.None); // asked again, same count
            await router.TickAsync(100, CancellationToken.None);

            _log.Lines.Count(l => l.Level == LogLevel.Error && l.Message.Contains("held back by the upload guard"))
                .Should().Be(1, "one line for the change 0 -> 1, none while it stays 1");
            _log.Lines.Count(l => l.Level == LogLevel.Error && l.Message.Contains("upload REFUSED") && l.Message.Contains(sale.JournalNo))
                .Should().Be(1, "the journal_no is named once, when first refused");

            var second = MakeSale();
            MarkQueueLanSynced();
            CloudHoldsADifferentSale(second.JournalNo);
            await router.TickAsync(100, CancellationToken.None);

            router.ConflictedSales.Should().Be(2);
            _log.Lines.Count(l => l.Message.Contains("held back by the upload guard")).Should().Be(2, "0 -> 1 -> 2");
        }

        private List<string> LastErrorsOfSale(string journalNo)
        {
            var list = new List<string>();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT last_error FROM sync_queue WHERE table_name = 'sales' AND record_key = @k";
            cmd.Parameters.AddWithValue("@k", journalNo);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.IsDBNull(0) ? null : r.GetString(0));
            return list;
        }

        [Test]
        public async Task RefusedSales_AtTheHeadOfTheQueue_DoNotStarveLaterSales()
        {
            var refused = MakeSale();
            await _sink.UpsertAsync(Kasir.CloudSync.Generation.TableMappings.Sales, new[]
            {
                (System.Collections.Generic.IDictionary<string, object>)new System.Collections.Generic.Dictionary<string, object>
                {
                    ["journal_no"] = refused.JournalNo, ["doc_date"] = "2020-01-01", ["total_value"] = 1L
                }
            }, CancellationToken.None);
            MarkQueueLanSynced();
            var router = Router();
            await router.TickAsync(1, CancellationToken.None); // batch of 1: only the refused sale is read
            _queue.CountCloudJournalConflicts().Should().Be(1);

            var later = MakeSale();
            MarkQueueLanSynced();
            await router.TickAsync(1, CancellationToken.None);

            _sink.Table("sales").Keys.Should().Contain(later.JournalNo, "the refused row sorts behind fresh sales");
        }
    }
}
