using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Outbox;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Reconcile;
using Kasir.CloudSync.Sinks;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Worker
{
    // WP-02 task 0 + 2: the worker is wired through DI and each tick runs
    // OutboxRouter (sync_queue tables in scope) -> WatermarkPusher (stock_movements,
    // shifts) -> PullService, with one failing step not blocking the others.
    [TestFixture]
    public class CloudSyncWorkerTests
    {
        private SqliteConnection _db;
        private InMemoryMirrorSink _sink;
        private FakeCloudCounterSource _counterSource;
        private CloudCounterReconciler _reconciler;

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 10, 9, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-7);
        }

        private sealed class CountingPull : IPullService
        {
            public int Calls;
            public bool Throw;
            public Task<int> TickAsync(CancellationToken ct)
            {
                Calls++;
                if (Throw) throw new InvalidOperationException("pull down");
                return Task.FromResult(0);
            }
        }

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _sink = new InMemoryMirrorSink();
            _counterSource = new FakeCloudCounterSource();
            new ConfigRepository(_db).Set("register_id", "01");
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        private void SeedProduct(string code)
        {
            new ProductRepository(_db).Insert(new Product
            {
                ProductCode = code, Name = code, Price = 2500000, CostPrice = 1800000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
        }

        private Sale MakeSale(string code, int qty)
        {
            var sales = new SalesService(_db, new FixedClock());
            sales.SetCashier("ADM", 1);
            sales.AddItem(code, qty);
            return sales.CompleteSale(100000000, 0, 0, "", "", "");
        }

        // LAN sync marks queue rows 'synced'; the cloud reader only takes those.
        private void MarkQueueLanSynced()
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE sync_queue SET status = 'synced'";
            cmd.ExecuteNonQuery();
        }

        private CloudSyncWorker Worker(CountingPull pull, IReadOnlyCollection<string> tables = null)
        {
            var cfg = new CloudSyncConfig { BatchSize = 100, PushBatchSize = 100, PushMaxBatchesPerTick = 5 };
            var router = new OutboxRouter(_db, new SyncQueueRepository(_db), _sink,
                NullLogger<OutboxRouter>.Instance, tables ?? cfg.OutboxTableList());
            var pusher = new WatermarkPusher(_db, _sink, NullLogger<WatermarkPusher>.Instance);
            _reconciler = new CloudCounterReconciler(_db, _counterSource, NullLogger<CloudCounterReconciler>.Instance);
            return new CloudSyncWorker(NullLogger<CloudSyncWorker>.Instance, Options.Create(cfg), router, pusher, pull, _reconciler);
        }

        [Test]
        public async Task Tick_PushesSale_StockMovement_Shift_AndRunsPull()
        {
            SeedProduct("P001");
            var sale = MakeSale("P001", 2);
            MarkQueueLanSynced();
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO shifts (register_id, shift_number, cashier_id, opened_at, status) VALUES ('01','1',1,'2026-10-09 07:00:00','O')";
                cmd.ExecuteNonQuery();
            }
            var pull = new CountingPull();

            bool ok = await Worker(pull).TickAsync(CancellationToken.None);

            ok.Should().BeTrue();
            _sink.Table("sales").Keys.Should().Contain(sale.JournalNo);
            _sink.Table("stock_movements").Values.Single()["qty_out"].Should().Be(200L);
            _sink.Table("shifts").Should().HaveCount(1);
            pull.Calls.Should().Be(1);
            _sink.Tables.ContainsKey("products").Should().BeFalse("products are outside the default push scope");
        }

        [Test]
        public async Task Tick_OutboxFailure_DoesNotBlockStockMovements()
        {
            SeedProduct("P001");
            MakeSale("P001", 1);
            MarkQueueLanSynced();
            var pull = new CountingPull { Throw = true };
            _sink.FailNext = true; // first sink call = the outbox sales upsert

            bool ok = await Worker(pull).TickAsync(CancellationToken.None);

            _sink.Table("stock_movements").Should().HaveCount(1, "the movement push still runs");
            pull.Calls.Should().Be(1, "the pull step still runs");
            ok.Should().BeFalse("a failing pull step fails the tick for backoff");
        }

        [Test]
        public async Task Tick_SinkDown_FailsTick_AndKeepsWatermark()
        {
            SeedProduct("P001");
            MakeSale("P001", 1);
            // No LAN-synced queue rows -> the first sink call is the stock_movements push.
            _sink.FailNext = true;

            bool ok = await Worker(new CountingPull()).TickAsync(CancellationToken.None);

            ok.Should().BeFalse();
            new ConfigRepository(_db).Get(WatermarkPusher.StockMovementsWatermarkKey).Should().Be("0");
        }

        [Test]
        public async Task Outbox_ScopeFilter_DoesNotStarveSalesBehindProducts()
        {
            for (int i = 0; i < 5; i++) SeedProduct("P00" + i); // 5 products queue rows first
            var sale = MakeSale("P001", 1);
            MarkQueueLanSynced();
            var router = new OutboxRouter(_db, new SyncQueueRepository(_db), _sink,
                NullLogger<OutboxRouter>.Instance, new[] { "sales" });

            int shipped = await router.TickAsync(2, CancellationToken.None);

            shipped.Should().Be(1);
            _sink.Table("sales").Keys.Should().Equal(sale.JournalNo);
            new SyncQueueRepository(_db).GetPendingCloud(100).Select(e => e.TableName)
                .Should().OnlyContain(t => t == "products", "out-of-scope rows stay queued for a later phase");
        }

        [Test]
        public async Task Outbox_SaleVoidedInSameTick_ShipsOneRow_AndClearsEveryQueueEntry()
        {
            SeedProduct("P001");
            var sale = MakeSale("P001", 1);
            var sales = new SalesService(_db, new FixedClock());
            sales.SetCashier("ADM", 1);
            sales.VoidSale(sale.JournalNo);
            MarkQueueLanSynced();
            var queue = new SyncQueueRepository(_db);
            queue.GetPendingCloud(100, new[] { "sales" }).Count(e => e.RecordKey == sale.JournalNo)
                .Should().BeGreaterThan(1, "insert + void queue the same sale twice");
            var router = new OutboxRouter(_db, queue, _sink, NullLogger<OutboxRouter>.Instance, new[] { "sales" });

            int shipped = await router.TickAsync(100, CancellationToken.None);

            shipped.Should().BeGreaterThan(1, "every queue entry counts as shipped");
            _sink.BatchSizes.Should().Equal(new[] { 1 }, "one row per sale key reaches the sink");
            Convert.ToInt32(_sink.Table("sales")[sale.JournalNo]["control"]).Should().Be(3, "the voided state wins");
            queue.GetPendingCloud(100, new[] { "sales" }).Should().BeEmpty("duplicates are marked synced too, so the table is not stalled");
            (await router.TickAsync(100, CancellationToken.None)).Should().Be(0);
        }

        [Test]
        public void OutboxTableList_Parses()
        {
            new CloudSyncConfig().OutboxTableList().Should().Equal("sales");
            new CloudSyncConfig { OutboxTables = " sales, products ,sales" }.OutboxTableList().Should().Equal("sales", "products");
            new CloudSyncConfig { OutboxTables = "*" }.OutboxTableList().Should().BeNull();
            new CloudSyncConfig { OutboxTables = "" }.OutboxTableList().Should().BeEmpty();
        }

        [Test]
        public void ValidateWorkerConfig_ReportsWhatIsMissing()
        {
            Program.ValidateWorkerConfig(new CloudSyncConfig()).Should().Contain("SupabaseConnectionString");
            Program.ValidateWorkerConfig(new CloudSyncConfig { SupabaseConnectionString = "Host=x" })
                .Should().Contain("KasirDbPath");
            Program.ValidateWorkerConfig(new CloudSyncConfig { SupabaseConnectionString = "Host=x", KasirDbPath = "/nope/kasir.db" })
                .Should().Contain("does not exist");
        }

        // ---- Step 0 safety: reconcile gate (CloudCounterReconciler) ----

        [Test]
        public async Task Tick_ReconcilesBeforeAnyPush_AndRaisesTheCounterFromTheCloud()
        {
            SeedProduct("P001");
            _counterSource.Values = new CloudCounters { MaxReceiptSequence = 40 };
            var worker = Worker(new CountingPull());

            bool ok = await worker.TickAsync(CancellationToken.None);

            ok.Should().BeTrue();
            _counterSource.Calls.Should().Equal("01");
            var next = new CounterRepository(_db).GetNext("KLR", "01");
            next.Should().EndWith("-0041", "the till carries on above the cloud's highest receipt number");
        }

        [Test]
        public async Task Tick_PushesNothing_UntilOneReconcileHasSucceededSinceStart()
        {
            SeedProduct("P001");
            MakeSale("P001", 1);
            MarkQueueLanSynced();
            _counterSource.Throw = true;
            var pull = new CountingPull();
            var worker = Worker(pull);

            bool ok = await worker.TickAsync(CancellationToken.None);

            ok.Should().BeFalse("an unreconciled tick fails, so the existing backoff applies");
            _sink.Calls.Should().Be(0, "no push reaches the cloud before the counters are reconciled");
            pull.Calls.Should().Be(0, "pulled movements take ids from the sequence being reconciled");
            new SyncQueueRepository(_db).GetPendingCloud(100, new[] { "sales" }).Should().HaveCount(1);

            _counterSource.Throw = false;
            ok = await worker.TickAsync(CancellationToken.None);

            ok.Should().BeTrue();
            _sink.Table("sales").Should().HaveCount(1);
            _sink.Table("stock_movements").Should().HaveCount(1);
            pull.Calls.Should().Be(1);
        }

        [Test]
        public async Task Tick_DoesNotReconcileAgainWhileEverythingKeepsSucceeding()
        {
            var worker = Worker(new CountingPull());

            await worker.TickAsync(CancellationToken.None);
            await worker.TickAsync(CancellationToken.None);
            await worker.TickAsync(CancellationToken.None);

            _counterSource.Calls.Should().HaveCount(1, "once at start");
        }

        [Test]
        public async Task Tick_ReconcilesAgain_AfterAFailedTick_BeforePushing()
        {
            SeedProduct("P001");
            var worker = Worker(new CountingPull());
            await worker.TickAsync(CancellationToken.None); // reconcile #1, ok
            MakeSale("P001", 1);
            _sink.FailNext = true;
            (await worker.TickAsync(CancellationToken.None)).Should().BeFalse(); // sink down: disconnected
            _counterSource.Calls.Should().HaveCount(1);
            _counterSource.Values = new CloudCounters { MaxReceiptSequence = 77 };

            (await worker.TickAsync(CancellationToken.None)).Should().BeTrue(); // reconnected

            _counterSource.Calls.Should().HaveCount(2, "reconnect = reconcile again, before the pushes of this tick");
            new CounterRepository(_db).GetNext("KLR", "01").Should().EndWith("-0078");
        }

        [Test]
        public async Task Tick_ReconcileFailureAfterAnEarlierSuccess_StillPushes_ButFailsTheTick()
        {
            SeedProduct("P001");
            var worker = Worker(new CountingPull());
            await worker.TickAsync(CancellationToken.None); // reconcile #1 ok
            MakeSale("P001", 1);
            _sink.FailNext = true;
            await worker.TickAsync(CancellationToken.None); // failed tick -> reconcile due next tick
            _counterSource.Throw = true;

            bool ok = await worker.TickAsync(CancellationToken.None);

            ok.Should().BeFalse();
            _sink.Table("stock_movements").Should().HaveCount(1,
                "the counters were already reconciled once in this process; the sale is not held back");
        }

        // ---- Step 0 safety (N1): the unregistered band has its own pass and watermark ----

        [Test]
        public async Task Tick_PushesUnregisteredBandRowsOnTheirOwnPass_AndOwnRangeRowsStillFollow()
        {
            long band = PosIdRange.UnregisteredLo + 1;
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText =
                    @"INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code, location_code, qty_out)
                      VALUES (@id, 'P001', 'KLR-01-2610-0001', 'SALE', '2026-10-09', '202610', 'T', 100)";
                cmd.Parameters.AddWithValue("@id", band);
                cmd.ExecuteNonQuery();
            }
            var movements = new StockMovementRepository(_db);
            var sale = new StockMovement { ProductCode = "P001", JournalNo = "KLR-01-2610-0002", MovementType = "SALE", DocDate = "2026-10-09", PeriodCode = "202610", QtyOut = 100, LocationCode = "T" };
            long own1 = movements.Insert(sale);
            var worker = Worker(new CountingPull());

            (await worker.TickAsync(CancellationToken.None)).Should().BeTrue();

            _sink.Table("stock_movements").Keys.Should().BeEquivalentTo(new[] { band.ToString(), own1.ToString() });
            var config = new ConfigRepository(_db);
            config.Get(WatermarkPusher.StockMovementsUnregisteredWatermarkKey).Should().Be(band.ToString());
            config.Get(WatermarkPusher.StockMovementsWatermarkKey).Should().Be(own1.ToString());

            sale.JournalNo = "KLR-01-2610-0003";
            long own2 = movements.Insert(sale);
            own2.Should().BeLessThan(band, "own ids sit below the band");
            (await worker.TickAsync(CancellationToken.None)).Should().BeTrue();

            _sink.Table("stock_movements").Keys.Should().Contain(own2.ToString(), "an id below the band is still read after the band was pushed");
        }

        // ---- Step 0 safety (N2): a shift opened before the first reconcile ----

        // A restored till restarts its shift ids at 1 while the cloud already holds register
        // 01's shifts up to id 500. The shift opened BEFORE the worker's first reconcile must
        // not vanish: it is read, refused by the identity guard and recorded for re-keying.
        // Shifts opened after the reconcile continue above the cloud and push normally.
        [Test]
        public async Task Tick_ShiftOpenedBeforeTheFirstReconcile_IsPushedRefusedAndRecorded_NotSilentlySkipped()
        {
            _sink.Table("shifts")["1|01"] = new Dictionary<string, object>
            {
                ["id"] = 1L, ["register_id"] = "01", ["shift_number"] = "1", ["cashier_id"] = 1L,
                ["opened_at"] = "2026-09-01 07:00:00", ["closing_cash"] = 111L, ["status"] = "C"
            };
            _counterSource.Values = new CloudCounters { MaxShiftId = 500 };
            var shifts = new ShiftRepository(_db);
            long before = shifts.OpenShift(new Shift
            {
                ShiftNumber = "SHF-01-2610-0001", CashierId = 1, RegisterId = "01", OpenedAt = "2026-10-09 07:00:00", Status = "O"
            });
            before.Should().Be(1, "no floor yet: the restored till restarts at 1");
            var config = new ConfigRepository(_db);

            bool ok = await Worker(new CountingPull()).TickAsync(CancellationToken.None);

            ok.Should().BeTrue("a refused shift is reported, it does not fail the tick");
            config.Get(ShiftRepository.IdFloorKey).Should().Be("500");
            config.Get(WatermarkPusher.ShiftsWatermarkKey).Should().Be("1", "the shift was read and passed, not skipped");
            config.Get(WatermarkPusher.ShiftConflictsKey).Should().Be("1", "recorded for the re-keying step");
            _sink.Table("shifts")["1|01"]["opened_at"].Should().Be("2026-09-01 07:00:00", "the real cloud shift is untouched");

            long after = shifts.OpenShift(new Shift
            {
                ShiftNumber = "SHF-01-2610-0002", CashierId = 1, RegisterId = "01", OpenedAt = "2026-10-09 15:00:00", Status = "O"
            });
            after.Should().Be(501);

            (await Worker(new CountingPull()).TickAsync(CancellationToken.None)).Should().BeTrue();

            _sink.Table("shifts").Keys.Should().Contain("501|01");
            config.Get(WatermarkPusher.ShiftConflictsKey).Should().Be("1");
        }

        // ---- Step 0 safety: an upload guard refusal is reported, it does not fail the tick ----

        [Test]
        public async Task Tick_RefusedSale_DoesNotFailTheTick_AndDoesNotTriggerAReconcile()
        {
            SeedProduct("P001");
            var sale = MakeSale("P001", 1);
            MarkQueueLanSynced();
            _sink.Table("sales")[sale.JournalNo] = new Dictionary<string, object>
            {
                ["journal_no"] = sale.JournalNo, ["doc_date"] = "2020-01-01", ["total_value"] = 1L
            };
            var pull = new CountingPull();
            var worker = Worker(pull);

            bool first = await worker.TickAsync(CancellationToken.None);
            bool second = await worker.TickAsync(CancellationToken.None);

            first.Should().BeTrue("a refused sale is not a failed tick");
            second.Should().BeTrue();
            new SyncQueueRepository(_db).CountCloudJournalConflicts().Should().Be(1);
            _sink.Table("stock_movements").Should().HaveCount(1, "the other steps still run");
            pull.Calls.Should().Be(2);
            _counterSource.Calls.Should().HaveCount(1, "no reconcile is triggered by a refusal");
        }

        // ---- Step 0 safety: reconcile gate for a register id that can never work ----

        [Test]
        public async Task Tick_InvalidRegisterId_PushesNothing_AndKeepsFailing_WithAPermanentReason()
        {
            SeedProduct("P001");
            MakeSale("P001", 1);
            MarkQueueLanSynced();
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE config SET value = '100' WHERE key = 'register_id'";
                cmd.ExecuteNonQuery();
            }
            var pull = new CountingPull();
            var worker = Worker(pull);

            (await worker.TickAsync(CancellationToken.None)).Should().BeFalse();
            (await worker.TickAsync(CancellationToken.None)).Should().BeFalse();

            _sink.Calls.Should().Be(0);
            pull.Calls.Should().Be(0);
            _counterSource.Calls.Should().BeEmpty();
            _reconciler.SucceededSinceStart.Should().BeFalse();
            _reconciler.LastErrorIsPermanent.Should().BeTrue();
        }

        // N6: the pusher re-reads register_id every tick. If it changes under a running worker
        // (re-pair without a restart) the new range must not be pushed before a reconcile for
        // the NEW id has succeeded.
        [Test]
        public async Task Tick_RegisterIdChangedUnderARunningWorker_PushesNothingUntilAReconcileForTheNewIdSucceeds()
        {
            SeedProduct("P001");
            var pull = new CountingPull();
            var worker = Worker(pull);
            (await worker.TickAsync(CancellationToken.None)).Should().BeTrue(); // reconciled for 01
            _counterSource.Calls.Should().Equal("01");

            new ConfigRepository(_db).Set("register_id", "02");
            MakeSale("P001", 1);
            MarkQueueLanSynced();
            _counterSource.Throw = true;
            int callsBefore = _sink.Calls;
            int pullsBefore = pull.Calls;

            (await worker.TickAsync(CancellationToken.None)).Should().BeFalse();

            _sink.Calls.Should().Be(callsBefore, "nothing is pushed for register 02 before its reconcile succeeded");
            pull.Calls.Should().Be(pullsBefore);

            _counterSource.Throw = false;
            (await worker.TickAsync(CancellationToken.None)).Should().BeTrue();

            _counterSource.Calls.Should().Equal("01", "02", "02");
            _sink.Table("stock_movements").Should().HaveCount(1);
            _sink.Table("sales").Should().HaveCount(1);
        }

        [Test]
        public async Task Tick_CutoverLookupFailure_DoesNotHoldBackTheFirstPushes()
        {
            SeedProduct("P001");
            var sale = MakeSale("P001", 1);
            MarkQueueLanSynced();
            _counterSource.Values = new CloudCounters { PosCutoverError = "permission denied for table store_settings" };

            bool ok = await Worker(new CountingPull()).TickAsync(CancellationToken.None);

            ok.Should().BeTrue();
            _reconciler.SucceededSinceStart.Should().BeTrue();
            _sink.Table("sales").Keys.Should().Contain(sale.JournalNo);
        }

        // Step 0 safety: the worker holds a long-lived WRITE connection to the live till
        // database (queue flags, push watermarks, pulled stock movements). Under WAL a
        // commit is only fsynced with synchronous=FULL (2); it must not rely on the
        // build-time default.
        [Test]
        public void OpenKasirDb_UsesSynchronousFull()
        {
            string path = Path.Combine(Path.GetTempPath(), "step0-sync-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var file = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
                {
                    file.Open();
                    using var cmd = file.CreateCommand();
                    cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE t (id INTEGER PRIMARY KEY);";
                    cmd.ExecuteNonQuery();
                }

                using var conn = Program.OpenKasirDb(path);
                using var pragma = conn.CreateCommand();
                pragma.CommandText = "PRAGMA synchronous;";
                Convert.ToInt64(pragma.ExecuteScalar()).Should().Be(2);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                    try { File.Delete(f); } catch (IOException) { }
            }
        }

        [Test]
        public async Task DependencyInjection_ResolvesTheWorkerGraph()
        {
            string path = Path.Combine(Path.GetTempPath(), "wp02-di-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var file = new SqliteConnection("Data Source=" + path))
                {
                    file.Open();
                    using var cmd = file.CreateCommand();
                    cmd.CommandText = "CREATE TABLE config (id INTEGER PRIMARY KEY, key TEXT UNIQUE, value TEXT, description TEXT);";
                    cmd.ExecuteNonQuery();
                }

                var services = new ServiceCollection();
                services.AddLogging();
                services.Configure<CloudSyncConfig>(c =>
                {
                    c.SupabaseConnectionString = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x";
                    c.KasirDbPath = path;
                });
                Program.AddWorkerServices(services);
                Program.ValidateWorkerConfig(new CloudSyncConfig
                {
                    SupabaseConnectionString = "Host=x", KasirDbPath = path
                }).Should().BeNull();

                await using var sp = services.BuildServiceProvider();
                var hosted = sp.GetServices<IHostedService>().ToList();
                hosted.Should().ContainSingle().Which.Should().BeOfType<CloudSyncWorker>();
                sp.GetRequiredService<IMirrorSink>().Should().BeOfType<GenericSink>();
                sp.GetRequiredService<IPullService>().Should().BeOfType<PullService>("the hub applies dashboard requests (WP-04)");
                sp.GetRequiredService<IPosRequestSource>().Should().BeOfType<PostgresPosRequestSource>();
                sp.GetRequiredService<ICloudCounterSource>().Should().BeOfType<PostgresCloudCounterSource>();
                sp.GetRequiredService<CloudCounterReconciler>().Should().NotBeNull();
                sp.GetRequiredService<OutboxRouter>().AllowedTables.Should().Equal("sales");
                sp.GetRequiredService<SqliteConnection>().State.Should().Be(System.Data.ConnectionState.Open);

                var pushOnly = new ServiceCollection();
                pushOnly.AddLogging();
                pushOnly.Configure<CloudSyncConfig>(c =>
                {
                    c.SupabaseConnectionString = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x";
                    c.KasirDbPath = path;
                    c.PullEnabled = false;
                });
                Program.AddWorkerServices(pushOnly);
                await using var sp2 = pushOnly.BuildServiceProvider();
                sp2.GetRequiredService<IPullService>().Should().BeOfType<NoOpPullService>("CloudSync:PullEnabled=false");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { File.Delete(path); } catch (IOException) { }
            }
        }
    }
}
