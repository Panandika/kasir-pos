using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Health;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Health
{
    // What a beat reports about the till's database: the switch, the register, what is unsent
    // (sales + stock lines) and what is refused. Real database FILE, because the reader opens it by
    // path on its own connection, like the uploader does.
    [TestFixture]
    public class AliveStateReaderTests
    {
        private string _dir;
        private string _dbPath;
        private SqliteConnection _till; // the "sale screen" connection
        private ConfigRepository _config;
        private SyncQueueRepository _queue;

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 12, 16, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-8);
        }

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "kasir-alivestate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _dbPath = Path.Combine(_dir, "kasir.db");
            _till = TestDb.CreateFile(_dbPath);
            _config = new ConfigRepository(_till);
            _queue = new SyncQueueRepository(_till);
            _config.Set("register_id", "01");
            _config.Set(Kasir.Sync.SyncConfig.CloudUploadEnabledKey, "true");
            new ProductRepository(_till).InsertFromSystem(new Product
            {
                ProductCode = "P001", Name = "LAMPU 10W", Price = 2500000, CostPrice = 1800000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
        }

        [TearDown]
        public void TearDown()
        {
            _till?.Close();
            _till?.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_dir, true); } catch { /* temp folder; best effort */ }
        }

        private AliveState Read() => new AliveStateReader(_dbPath, new CloudSyncConfig().OutboxTableList()).Read();

        private sealed class CapturingLogger : ILogger
        {
            public readonly List<(LogLevel Level, string Text)> Entries = new List<(LogLevel, string)>();
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Entries.Add((logLevel, formatter(state, exception)));
        }

        private void Exec(string sql)
        {
            using var cmd = _till.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private string Sell()
        {
            var sales = new SalesService(_till, new FixedClock());
            sales.SetCashier("ADM", 1);
            sales.AddItem("P001", 2);
            return sales.CompleteSale(100000000, 0, 0, "", "", "").JournalNo;
        }

        private void InsertMovement(long id, int qtyIn = 0, int qtyOut = 100)
        {
            using var cmd = _till.CreateCommand();
            cmd.CommandText =
                @"INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code,
                    location_code, qty_in, qty_out, val_in, val_out, cost_price, changed_at, created_at)
                  VALUES (@id, 'P001', @j, 'SALE', '2026-10-09', '202610', 'T', @qi, @qo, 0, 0, 0, '2026-10-09 15:00:00', '2026-10-09 15:00:00')";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@j", "J-" + id);
            cmd.Parameters.AddWithValue("@qi", qtyIn);
            cmd.Parameters.AddWithValue("@qo", qtyOut);
            cmd.ExecuteNonQuery();
        }

        private static long Own(int n) => PosIdRange.Base + PosIdRange.PerRegister + n;       // register 01
        private static long Unregistered(int n) => PosIdRange.UnregisteredLo + n;
        private static long Dashboard(int n) => StockMovementRepository.DashboardIdFloor + n;

        private async Task DrainAllStockPasses()
        {
            var sink = new InMemoryMirrorSink();
            var pusher = new WatermarkPusher(_till, sink, NullLogger<WatermarkPusher>.Instance);
            foreach (var key in new[]
            {
                WatermarkPusher.StockMovementsWatermarkKey,
                WatermarkPusher.StockMovementsUnregisteredWatermarkKey,
                WatermarkPusher.StockMovementsDashboardWatermarkKey
            })
                await pusher.DrainAsync(WatermarkPusher.StockMovementsTable, key, 100, 10, CancellationToken.None);
        }

        // ---------------- switch and register ----------------

        [TestCase(null)]
        [TestCase("false")]
        [TestCase("0")]
        [TestCase("")]
        public void SwitchOff_IsReportedOff_AndNothingElseIsRead(string value)
        {
            if (value == null)
            {
                using var cmd = _till.CreateCommand();
                cmd.CommandText = "DELETE FROM config WHERE key = 'cloud_upload_enabled'";
                cmd.ExecuteNonQuery();
            }
            else
            {
                _config.Set(Kasir.Sync.SyncConfig.CloudUploadEnabledKey, value);
            }
            Sell();

            var state = Read();

            state.Enabled.Should().BeFalse();
            state.Unsent.Should().BeNull("an off switch reads nothing more");
            state.IdConflicts.Should().BeNull();
        }

        [Test]
        public void SwitchOn_ReportsTheRegisterAsConfigured()
        {
            _config.Set("register_id", "KLR-01");

            var state = Read();

            state.Enabled.Should().BeTrue();
            state.RegisterId.Should().Be("KLR-01");
        }

        [Test]
        public void ANewTill_HasNothingUnsentAndNoConflicts()
        {
            var state = Read();

            state.Unsent.Should().Be(0);
            state.IdConflicts.Should().Be(0);
        }

        // ---------------- unsent ----------------

        [Test]
        public void ASaleAndItsStockLine_AreBothUnsent_UntilTheyAreSent()
        {
            Sell();

            Read().Unsent.Should().Be(2, "one sale in the queue and one stock line behind the watermark");

            // The sale reaches the cloud: its queue row is marked; the stock line is still waiting.
            foreach (var e in _queue.GetPendingCloud(100, new[] { "sales" })) _queue.MarkCloudSynced(e.Id);
            Read().Unsent.Should().Be(1);
        }

        [Test]
        public async Task TheStockLineCount_AgreesWithWhatTheRealPushWouldSend_InEveryRange()
        {
            _config.Set(Kasir.Sync.SyncConfig.CloudPushDashboardMovementsKey, "true");
            InsertMovement(Own(1));
            InsertMovement(Own(2));
            InsertMovement(Own(3), qtyIn: 0, qtyOut: 0);          // not a stock line: never pushed
            InsertMovement(PosIdRange.Base - 10);                  // legacy ledger id: pushed by the main pass
            InsertMovement(PosIdRange.Base + 2 * PosIdRange.PerRegister + 4); // another register's range: not ours
            InsertMovement(Unregistered(1));
            InsertMovement(Dashboard(1));
            InsertMovement(Dashboard(2));

            Read().Unsent.Should().Be(2 + 1 + 1 + 2, "own range 2 + legacy 1 + unregistered 1 + website range 2");

            await DrainAllStockPasses();

            Read().Unsent.Should().Be(0, "once the real pusher has sent everything it would send, nothing is unsent");
        }

        [Test]
        public void TheWebsiteRangeIsNotCounted_WhileItsSwitchIsOff()
        {
            InsertMovement(Dashboard(1));
            InsertMovement(Own(1));

            Read().Unsent.Should().Be(1, "the pusher does not touch the website range until cloud_push_dashboard_movements is on");
        }

        [Test]
        public void ARefusedStockLine_IsAClash_NotAlsoUnsent()
        {
            InsertMovement(Own(1));
            // The push moved the watermark past it and remembered it as refused.
            _config.Set(WatermarkPusher.StockMovementsWatermarkKey, Own(1).ToString());
            _config.Set(WatermarkPusher.ConflictsKey, Own(1).ToString());

            var state = Read();

            state.Unsent.Should().Be(0);
            state.IdConflicts.Should().Be(1);
        }

        // ---------------- clashes ----------------

        [Test]
        public void IdConflicts_AreRefusedSales_PlusEveryRememberedStockLineAndShift_EachCountedOnce()
        {
            var j1 = Sell();
            var j2 = Sell();
            foreach (var e in _queue.GetPendingCloud(100, new[] { "sales" }))
                if (e.RecordKey == j1) _queue.MarkCloudConflict(e.Id, "another sale holds this receipt number");
            _config.Set(WatermarkPusher.ConflictsKey, "5, 6,6,not-a-number,");
            _config.Set(WatermarkPusher.DashboardConflictsKey, "5000000007");
            _config.Set(WatermarkPusher.ShiftConflictsKey, "3");

            var state = Read();

            state.IdConflicts.Should().Be(1 + 2 + 1 + 1, "one refused sale, two distinct stock ids, one website-range id, one shift");
            state.Unsent.Should().BeGreaterThan(0);
            j2.Should().NotBe(j1);
        }

        // A sale the uploader will never send as it stands must not make every beat "stuck" or
        // inflate the unsent count: it is reported as a clash instead, with its own advice.
        [Test]
        public void ARefusedSale_IsAClash_NotUnsent_AndDoesNotHoldTheOldestIdStill()
        {
            var refused = Sell();
            Sell();
            foreach (var e in _queue.GetPendingCloud(100, new[] { "sales" }))
                if (e.RecordKey == refused) _queue.MarkCloudConflict(e.Id, "another sale holds this receipt number");
            var waiting = _queue.GetPendingCloud(100, new[] { "sales" }).Where(e => e.RecordKey != refused).OrderBy(e => e.Id).First();

            var state = Read();

            state.IdConflicts.Should().Be(1);
            state.Unsent.Should().Be(1 + 2, "the second sale and the two stock lines; not the refused sale");
            state.OldestUnsent[0].Should().Be(waiting.Id, "the refused sale is older, but it is not what the uploader is waiting to send");
        }

        [Test]
        public void AnotherRegistersReceipt_IsAClash_NotUnsent()
        {
            var foreign = Sell();
            foreach (var e in _queue.GetPendingCloud(100, new[] { "sales" }))
                if (e.RecordKey == foreign) _queue.MarkCloudForeignRegister(e.Id, "journal belongs to another register");
            Exec("DELETE FROM stock_movements");

            var state = Read();

            state.IdConflicts.Should().Be(1, "one receipt that needs a person");
            state.Unsent.Should().Be(0);
            state.OldestUnsent[0].Should().Be(0);
        }

        // ---------------- oldest unsent (is it waiting, or just going out?) ----------------

        // The lanes, in this order: sales, own/legacy stock lines, unregistered stock lines, website stock lines.
        [Test]
        public void TheOldestUnsentId_OfEachKind_IsReported_AndZeroWhenNothingOfThatKindWaits()
        {
            Read().OldestUnsent.Should().Equal(0L, 0L, 0L, 0L);

            _config.Set(Kasir.Sync.SyncConfig.CloudPushDashboardMovementsKey, "true");
            Sell();
            Sell();
            var firstSale = _queue.GetPendingCloud(10, new[] { "sales" }).OrderBy(e => e.Id).First();
            InsertMovement(Own(5));
            InsertMovement(Own(7));
            InsertMovement(Unregistered(3));
            InsertMovement(Dashboard(9));

            // The sales also wrote their own stock lines (low ids, counted with the first stock lane).
            var state = Read();
            state.OldestUnsent.Should().HaveCount(4);
            state.OldestUnsent[0].Should().Be(firstSale.Id, "the oldest of the two waiting sales, not the newest");
            state.OldestUnsent[1].Should().BeGreaterThan(0).And.BeLessOrEqualTo(Own(5), "the sale's own line or Own(5), whichever is lower");
            state.OldestUnsent[2].Should().Be(Unregistered(3));
            state.OldestUnsent[3].Should().Be(Dashboard(9));
        }

        [Test]
        public async Task TheOldestUnsentId_MovesOn_AsTheOldestItemLeaves()
        {
            InsertMovement(Own(1));
            InsertMovement(Own(2));
            Read().OldestUnsent[1].Should().Be(Own(1));

            _config.Set(WatermarkPusher.StockMovementsWatermarkKey, Own(1).ToString());

            Read().OldestUnsent[1].Should().Be(Own(2), "the first line left: the oldest one waiting is now the next");

            await DrainAllStockPasses();
            Read().OldestUnsent.Should().Equal(0L, 0L, 0L, 0L);
        }

        [Test]
        public void TheWebsiteLane_IsNotWatched_WhileItsSwitchIsOff()
        {
            InsertMovement(Dashboard(1));

            Read().OldestUnsent[3].Should().Be(0, "the pusher does not touch that range until its switch is on, so it is not waiting");
        }

        // ---------------- how the database is opened ----------------

        [Test]
        public void TheReader_CannotWrite_AndWaitsOnlyBrieflyForALock()
        {
            using var conn = new AliveStateReader(_dbPath, new CloudSyncConfig().OutboxTableList()).Open();

            Action write = () =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO config (key, value) VALUES ('x', 'y')";
                cmd.ExecuteNonQuery();
            };

            write.Should().Throw<SqliteException>().Which.Message.Should().Contain("readonly");
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout";
            Convert.ToInt32(pragma.ExecuteScalar()).Should().BeInRange(1, 3000, "a beat never waits long on the sale screen's lock");
            conn.DefaultTimeout.Should().BeLessOrEqualTo(10);
        }

        [Test]
        public void AMissingRegisterId_IsRegisterOne_LikeEveryPusher()
        {
            // The schema guards the row against deletion; this is a database where it is not there.
            Exec("DROP TRIGGER trg_config_protect_register_id");
            Exec("DELETE FROM config WHERE key = 'register_id'");

            Read().RegisterId.Should().Be("01");
        }

        [Test]
        public void AnEmptyRegisterId_IsReportedAsItIs_SoTheServiceCanSayWhatIsWrong()
        {
            _config.Set("register_id", "");

            Read().RegisterId.Should().Be("");
        }

        // ---------------- failures ----------------

        [Test]
        public void AFailingCount_IsLoggedOncePerStreak_AndItsRecoveryOnce()
        {
            var log = new CapturingLogger();
            var reader = new AliveStateReader(_dbPath, new CloudSyncConfig().OutboxTableList(), log);
            Exec("ALTER TABLE sync_queue RENAME TO sync_queue_away");

            reader.Read();
            reader.Read();
            reader.Read();

            log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Text).Should().HaveCount(2,
                "one line for the unsent count and one for the clash count, each at the first failure only")
                .And.Contain(x => x.Contains("unsent")).And.Contain(x => x.Contains("refused"));

            Exec("ALTER TABLE sync_queue_away RENAME TO sync_queue");
            reader.Read();
            reader.Read();

            log.Entries.Where(e => e.Level == LogLevel.Information).Should().HaveCount(2, "each count says once that it reads again");

            Exec("ALTER TABLE sync_queue RENAME TO sync_queue_away");
            reader.Read();

            log.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(4, "a new streak is logged at its first failure again");
        }

        [Test]
        public void WhenTheCountFails_TheOldestIdsAreUnknownToo()
        {
            Exec("DROP TABLE sync_queue");

            var state = Read();

            state.Unsent.Should().BeNull();
            state.OldestUnsent.Should().BeNull("the count and the ids come from the same look: both known or both not");
        }

        [Test]
        public void AFailingCount_IsUnknown_NotZero_ButTheSwitchAndRegisterStillCome()
        {
            using (var cmd = _till.CreateCommand())
            {
                cmd.CommandText = "DROP TABLE sync_queue";
                cmd.ExecuteNonQuery();
            }

            var state = Read();

            state.Enabled.Should().BeTrue();
            state.RegisterId.Should().Be("01");
            state.Unsent.Should().BeNull("a count that failed is not 'nothing unsent'");
            state.IdConflicts.Should().BeNull();
        }

        [Test]
        public void ADatabaseThatCannotBeOpened_Throws_SoTheBeatIsSkipped()
        {
            var reader = new AliveStateReader(Path.Combine(_dir, "missing", "kasir.db"), new CloudSyncConfig().OutboxTableList());

            Action act = () => reader.Read();

            act.Should().Throw<Exception>();
        }
    }
}
