using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Outbox;
using Kasir.CloudSync.Reconcile;
using Kasir.CloudSync.Sinks;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.E2E
{
    // Step 0 safety against a real (LOCAL) Postgres: the sales upload guard in
    // GenericSink.UpsertGuardedAsync (one INSERT ... ON CONFLICT DO UPDATE ... WHERE ...
    // RETURNING statement) and the cloud reads of PostgresCloudCounterSource.
    //
    // [Explicit]: needs a LOCAL database, e.g. `supabase start` in sinar-makmur-dashboard
    // or `docker run -p 127.0.0.1:54399:5432 -e POSTGRES_PASSWORD=postgres postgres:17`:
    //   export KASIR_CLOUDSYNC_TEST_PG="Host=127.0.0.1;Port=54399;Database=postgres;Username=postgres;Password=postgres"
    //   dotnet test Kasir.CloudSync.Tests --filter "FullyQualifiedName~Step0SafetyPostgresTests"
    // Each test works in its own throw-away schema (search_path); public is never written.
    // Refuses non-local hosts.
    [TestFixture]
    [Explicit("Needs a local Postgres via KASIR_CLOUDSYNC_TEST_PG")]
    public class Step0SafetyPostgresTests
    {
        private string _baseConn;
        private string _schema;
        private string _sinkConn;
        private SqliteConnection _db;

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 10, 9, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-8);
        }

        [SetUp]
        public async Task SetUp()
        {
            _baseConn = Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_TEST_PG");
            if (string.IsNullOrWhiteSpace(_baseConn)) Assert.Ignore("KASIR_CLOUDSYNC_TEST_PG not set");
            var csb = new NpgsqlConnectionStringBuilder(_baseConn);
            if (csb.Host != "localhost" && csb.Host != "127.0.0.1") Assert.Ignore("refusing non-local host " + csb.Host);

            _schema = "step0_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            csb.SearchPath = _schema;
            _sinkConn = csb.ToString();

            var sqlDir = Path.Combine(TestContext.CurrentContext.TestDirectory,
                "..", "..", "..", "..", "Kasir.CloudSync", "Sql");
            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"CREATE SCHEMA {_schema};");
            foreach (var t in new[] { "stock_movements", "shifts" })
                await ExecAsync(pg, $"SET search_path TO {_schema}; " + File.ReadAllText(Path.Combine(sqlDir, t + ".sql")) + " RESET search_path;");
            // A sale can upload its lines too: sales + sale_items with the cloud's id default.
            await CloudSaleTables.CreateAsync(pg, _schema, withForeignKeys: false);
            // The dashboard's store_settings (migration 0021): jsonb value.
            await ExecAsync(pg, $"CREATE TABLE {_schema}.store_settings (key text PRIMARY KEY, value jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());");

            _db = TestDb.Create();
            new ConfigRepository(_db).Set("register_id", "01");
            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = "P001", Name = "LAMPU 10W", Price = 2500000, CostPrice = 1800000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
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

        private async Task<object> CloudScalar(string sql)
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }

        private async Task CloudExec(string sql)
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await ExecAsync(pg, sql);
        }

        private SalesService Sales()
        {
            var sales = new SalesService(_db, new FixedClock());
            sales.SetCashier("ADM", 1);
            return sales;
        }

        private Sale Sell(int qty = 1)
        {
            var sales = Sales();
            sales.AddItem("P001", qty);
            return sales.CompleteSale(100000000, 0, 0, "", "", "");
        }

        private void LanSynced()
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE sync_queue SET status = 'synced' WHERE status <> 'synced'";
            cmd.ExecuteNonQuery();
        }

        private OutboxRouter Router(SyncQueueRepository queue) =>
            new OutboxRouter(_db, queue, new GenericSink(_sinkConn), NullLogger<OutboxRouter>.Instance, new[] { "sales" });

        // ---- upload guard ----

        [Test]
        public async Task SameSale_SentTwice_IsOneRow_AndAVoidReSendPasses()
        {
            var sale = Sell();
            LanSynced();
            var queue = new SyncQueueRepository(_db);
            var router = Router(queue);
            await router.TickAsync(100, CancellationToken.None);
            (await CloudScalar($"SELECT count(*) FROM sales WHERE journal_no = '{sale.JournalNo}'")).Should().Be(1L);

            Sales().VoidSale(sale.JournalNo);
            LanSynced();
            await router.TickAsync(100, CancellationToken.None);

            (await CloudScalar($"SELECT count(*) FROM sales WHERE journal_no = '{sale.JournalNo}'")).Should().Be(1L);
            Convert.ToInt32(await CloudScalar($"SELECT control FROM sales WHERE journal_no = '{sale.JournalNo}'")).Should().Be(3);
            router.LastTickRefused.Should().Be(0);
            queue.CountCloudJournalConflicts().Should().Be(0);
            queue.GetPendingCloud(100, new[] { "sales" }).Should().BeEmpty();
        }

        [TestCase("doc_date = '2020-01-01'")]
        [TestCase("total_value = 1")]
        public async Task DifferentSale_UnderTheSameJournalNo_IsRefused_CloudRowUnchanged_QueueRowUnsent(string tamper)
        {
            var sale = Sell();
            LanSynced();
            var queue = new SyncQueueRepository(_db);
            var router = Router(queue);
            await router.TickAsync(100, CancellationToken.None);
            await CloudExec($"UPDATE sales SET {tamper}, remark = 'THE REAL SALE' WHERE journal_no = '{sale.JournalNo}'");
            var before = await CloudScalar($"SELECT doc_date || '|' || total_value || '|' || remark FROM sales WHERE journal_no = '{sale.JournalNo}'");

            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = $"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'";
                cmd.ExecuteNonQuery();
            }
            LanSynced();
            await router.TickAsync(100, CancellationToken.None);

            (await CloudScalar($"SELECT doc_date || '|' || total_value || '|' || remark FROM sales WHERE journal_no = '{sale.JournalNo}'"))
                .Should().Be(before, "the real cloud sale is not overwritten");
            (await CloudScalar($"SELECT count(*) FROM sales")).Should().Be(1L);
            router.LastTickRefused.Should().Be(1);
            queue.CountCloudJournalConflicts().Should().Be(1);
            queue.GetPendingCloud(100, new[] { "sales" }).Should().ContainSingle()
                .Which.LastError.Should().StartWith(SyncQueueRepository.JournalConflictMarker);
        }

        [Test]
        public async Task OneRefusedSale_DoesNotHoldBackTheOthersInTheSameStatement()
        {
            var first = Sell();
            var second = Sell();
            LanSynced();
            await CloudExec($@"INSERT INTO sales (journal_no, id, doc_type, doc_date, total_value, period_code)
                               VALUES ('{first.JournalNo}', 1, 'SALE', '2020-01-01', 1, '202001')");
            var queue = new SyncQueueRepository(_db);

            await Router(queue).TickAsync(100, CancellationToken.None);

            (await CloudScalar($"SELECT doc_date FROM sales WHERE journal_no = '{first.JournalNo}'")).Should().Be("2020-01-01");
            (await CloudScalar($"SELECT count(*) FROM sales WHERE journal_no = '{second.JournalNo}'")).Should().Be(1L);
            queue.GetPendingCloud(100, new[] { "sales" }).Select(e => e.RecordKey).Should().Equal(first.JournalNo);
        }

        // ---- cloud counter reads ----

        // Register 01 owns ids 4,301,967,296 .. 4,308,967,295, register 02 the next 7,000,000.
        [Test]
        public async Task CloudCounterSource_ReadsTheHighestReceiptSequence_OwnRangeMovementIds_Shifts_DocumentNumbers_AndTheCutoverDate()
        {
            await CloudExec(@"
                INSERT INTO sales (journal_no, id, doc_type, doc_date, period_code) VALUES
                  ('KLR-01-2610-0007', 1, 'SALE', '2026-10-01', '202610'),
                  ('KLR-01-2611-0042', 2, 'SALE', '2026-11-01', '202611'),
                  ('KLR-01-2611-100000', 3, 'SALE', '2026-11-02', '202611'),
                  ('KLR-02-2611-0900', 4, 'SALE', '2026-11-01', '202611'),
                  ('KLR-01-2611-00x1', 5, 'SALE', '2026-11-01', '202611'),
                  ('GHIST-SALE-0001', 6, 'SALE', '2026-11-01', '202611');
                INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code) VALUES
                  (5, 'P', 'A', 'SALE', '2026-10-01', '202610'),
                  (4301967300, 'P', 'OPN-01-2610-0003', 'OPNAME', '2026-10-01', '202610'),
                  (4301967400, 'P', 'OPN-01-2611-0014', 'OPNAME', '2026-10-01', '202610'),
                  (4301967401, 'P', 'BPB-01-2611-0003', 'RECEIPT', '2026-10-01', '202610'),
                  (4301967402, 'P', 'KKL-01-2611-0099', 'SALE', '2026-10-01', '202610'),
                  (4301967403, 'P', 'OMS-01-2611-0050', 'SALE', '2026-10-01', '202610'),
                  (4301967404, 'P', 'KLR-01-2611-0150', 'SALE', '2026-10-01', '202610'),
                  (4308967296, 'P', 'OPN-02-2611-0777', 'OPNAME', '2026-10-01', '202610'),
                  (4400000000, 'P', 'TRM-01-2611-0005x', 'SALE', '2026-10-01', '202610'),
                  (5000000007, 'P', 'C', 'OPNAME', '2026-10-01', '202610');
                INSERT INTO shifts (id, register_id, cashier_id, opened_at) VALUES
                  (3, '01', 1, '2026-10-01 07:00:00'), (9, '01', 1, '2026-10-02 07:00:00'), (70, '02', 1, '2026-10-02 07:00:00');
                INSERT INTO store_settings (key, value) VALUES ('pos_cutover_date', '""2026-10-09""'::jsonb);");

            var c = await new PostgresCloudCounterSource(_sinkConn).ReadAsync("01", CancellationToken.None);

            c.MaxReceiptSequence.Should().Be(100000, "register 01 only; malformed and legacy numbers ignored");
            c.MaxPosMovementId.Should().Be(4_301_967_404L, "only register 01's sub-range: legacy, register 02 and other ranges do not count");
            c.MaxDashboardMovementId.Should().Be(5_000_000_007L);
            c.MaxShiftId.Should().Be(9, "register 01's shifts only");
            c.MaxDocumentSequences.Should().BeEquivalentTo(new System.Collections.Generic.Dictionary<string, long>
            {
                ["OPN"] = 14, ["BPB"] = 3, ["KLR"] = 150
            }, "KKL and OMS are never raised from the cloud; other registers and malformed numbers do not count");
            c.PosCutoverDate.Should().Be("2026-10-09");
            c.PosCutoverError.Should().BeNull();

            var second = await new PostgresCloudCounterSource(_sinkConn).ReadAsync("02", CancellationToken.None);
            second.MaxReceiptSequence.Should().Be(900);
            second.MaxPosMovementId.Should().Be(4_308_967_296L);
            second.MaxShiftId.Should().Be(70);
            second.MaxDocumentSequences.Should().BeEquivalentTo(new System.Collections.Generic.Dictionary<string, long> { ["OPN"] = 777 });
        }

        [Test]
        public async Task CloudCounterSource_OnAnEmptyCloud_ReturnsNulls()
        {
            var c = await new PostgresCloudCounterSource(_sinkConn).ReadAsync("01", CancellationToken.None);

            c.MaxReceiptSequence.Should().BeNull();
            c.MaxPosMovementId.Should().BeNull();
            c.MaxDashboardMovementId.Should().BeNull();
            c.MaxShiftId.Should().BeNull();
            c.MaxDocumentSequences.Should().BeEmpty();
            c.PosCutoverDate.Should().BeNull();
            c.PosCutoverError.Should().BeNull();
        }

        [Test]
        public async Task CloudCounterSource_AnUnreadableCutoverLookup_ReturnsTheCountersAndTheError()
        {
            await CloudExec(@"
                INSERT INTO sales (journal_no, id, doc_type, doc_date, period_code) VALUES ('KLR-01-2611-0042', 1, 'SALE', '2026-11-01', '202611');
                DROP TABLE store_settings;");

            var c = await new PostgresCloudCounterSource(_sinkConn).ReadAsync("01", CancellationToken.None);

            c.MaxReceiptSequence.Should().Be(42);
            c.PosCutoverDate.Should().BeNull();
            c.PosCutoverError.Should().NotBeNullOrEmpty();
        }

        [Test]
        public async Task CloudCounterSource_RefusesARegisterIdThatIsNotANumber()
        {
            Func<Task> act = () => new PostgresCloudCounterSource(_sinkConn).ReadAsync("1; DROP TABLE sales", CancellationToken.None);

            await act.Should().ThrowAsync<ArgumentException>();
        }

        [Test]
        public async Task Reconcile_AgainstPostgres_RaisesTheTillAboveWhatTheCloudHolds()
        {
            await CloudExec(@"
                INSERT INTO sales (journal_no, id, doc_type, doc_date, period_code) VALUES ('KLR-01-2611-0042', 1, 'SALE', '2026-11-01', '202611');
                INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code) VALUES
                  (4301970000, 'P', 'OPN-01-2611-0014', 'OPNAME', '2026-10-01', '202610');
                INSERT INTO shifts (id, register_id, cashier_id, opened_at) VALUES (12, '01', 1, '2026-10-02 07:00:00');
                INSERT INTO store_settings (key, value) VALUES ('pos_cutover_date', '""2026-10-09""'::jsonb);");
            var reconciler = new CloudCounterReconciler(_db, new PostgresCloudCounterSource(_sinkConn),
                NullLogger<CloudCounterReconciler>.Instance, new FixedClock());

            (await reconciler.ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            var counters = new CounterRepository(_db);
            counters.GetNext("KLR", "01").Should().EndWith("-0043");
            counters.GetNext("OPN", "01").Should().EndWith("-0015");
            var config = new ConfigRepository(_db);
            config.Get(StockMovementRepository.PosIdFloorKey).Should().Be("4301970000");
            config.Get(ShiftRepository.IdFloorKey).Should().Be("12");
            config.Get(Kasir.CloudSync.Push.WatermarkPusher.ShiftsWatermarkKey).Should().Be("0", "the shift push watermark is not raised");
            config.Get(InventoryService.CostEngineOwnsCostPriceKey).Should().Be("true");
            new StockMovementRepository(_db).Insert(new StockMovement
            {
                ProductCode = "P001", JournalNo = "X", MovementType = "SALE", DocDate = "2026-10-09", PeriodCode = "202610", QtyOut = 100, LocationCode = "T"
            }).Should().Be(4_301_970_001L);
        }

        [Test]
        public async Task Reconcile_AgainstPostgres_WhenStoreSettingsIsUnreadable_StillRaisesTheCounters()
        {
            await CloudExec(@"
                INSERT INTO sales (journal_no, id, doc_type, doc_date, period_code) VALUES ('KLR-01-2611-0042', 1, 'SALE', '2026-11-01', '202611');
                DROP TABLE store_settings;");
            var reconciler = new CloudCounterReconciler(_db, new PostgresCloudCounterSource(_sinkConn),
                NullLogger<CloudCounterReconciler>.Instance, new FixedClock());

            (await reconciler.ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            reconciler.SucceededSinceStart.Should().BeTrue();
            new CounterRepository(_db).GetNext("KLR", "01").Should().EndWith("-0043");
            new ConfigRepository(_db).Get(InventoryService.CostEngineOwnsCostPriceKey).Should().BeNull();
        }
    }
}
