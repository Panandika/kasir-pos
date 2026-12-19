using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Generation;
using Kasir.CloudSync.Mappers;
using Kasir.CloudSync.Outbox;
using Kasir.CloudSync.Sinks;
using Kasir.CloudSync.Snapshot;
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
    // The sale upload with cloud_upload_enabled on, against a real (LOCAL) Postgres: a sale uploads
    // as header AND lines in one transaction, the cloud numbers the lines, quantity goes up x100
    // and comes back down /100, lines are insert-once (different cloud lines refuse the sale), and
    // a missing grant on the id sequence is one actionable error. The cloud side mirrors the
    // website as of migration 0093 (sale_items.id default = its own sequence) and, in the
    // foreign-key tests, production's two FKs on sale_items.
    //
    // [Explicit]: needs a LOCAL database, e.g.
    //   docker run -p 127.0.0.1:54399:5432 -e POSTGRES_PASSWORD=postgres postgres:17
    //   export KASIR_CLOUDSYNC_TEST_PG="Host=127.0.0.1;Port=54399;Database=postgres;Username=postgres;Password=postgres"
    //   dotnet test Kasir.CloudSync.Tests --filter "FullyQualifiedName~Step1UploadCorePostgresTests"
    // Each test works in its own throw-away schema; public is never written. Refuses non-local hosts.
    [TestFixture]
    [Explicit("Needs a local Postgres via KASIR_CLOUDSYNC_TEST_PG")]
    public class Step1UploadCorePostgresTests
    {
        private string _baseConn;
        private string _schema;
        private string _sinkConn;
        private SqliteConnection _db;
        private SyncQueueRepository _queue;

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 12, 16, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-8);
        }

        [SetUp]
        public async Task SetUp()
        {
            _baseConn = Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_TEST_PG");
            if (string.IsNullOrWhiteSpace(_baseConn)) Assert.Ignore("KASIR_CLOUDSYNC_TEST_PG not set");
            var csb = new NpgsqlConnectionStringBuilder(_baseConn);
            if (csb.Host != "localhost" && csb.Host != "127.0.0.1") Assert.Ignore("refusing non-local host " + csb.Host);

            _schema = "step1_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            csb.SearchPath = _schema;
            _sinkConn = csb.ToString();

            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"CREATE SCHEMA {_schema};");
            // Production shape: both foreign keys on sale_items. The cloud products are the
            // ones the till sells.
            await CloudSaleTables.CreateAsync(pg, _schema, withForeignKeys: true);
            await ExecAsync(pg, $@"INSERT INTO {_schema}.products (product_code, name) VALUES
                ('P001', 'LAMPU 10W'), ('P002', 'SENTER'), ('P003', 'BATERAI')");

            _db = TestDb.Create();
            _queue = new SyncQueueRepository(_db);
            new ConfigRepository(_db).Set("register_id", "01");
            new ConfigRepository(_db).Set("cloud_upload_enabled", "true");
            foreach (var code in new[] { "P001", "P002", "P003", "PLOCAL" })
                new ProductRepository(_db).InsertFromSystem(new Product
                {
                    ProductCode = code, Name = "ITEM " + code, Price = 2500000, CostPrice = 1800000,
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

        private async Task CloudExec(string sql)
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await ExecAsync(pg, sql);
        }

        private async Task<object> CloudScalar(string sql)
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }

        // (id, product_code, quantity, value) of the cloud lines of a sale, in id order.
        private async Task<List<(long Id, string Product, long Quantity, long Value)>> CloudLines(string journalNo)
        {
            var lines = new List<(long, string, long, long)>();
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = "SELECT id, product_code, quantity, value FROM sale_items WHERE journal_no = @j ORDER BY id";
            cmd.Parameters.AddWithValue("j", journalNo);
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) lines.Add((rd.GetInt64(0), rd.GetString(1), rd.GetInt64(2), rd.GetInt64(3)));
            return lines;
        }

        private SalesService Sales()
        {
            var sales = new SalesService(_db, new FixedClock());
            sales.SetCashier("ADM", 1);
            return sales;
        }

        private Sale Sell(params (string Code, int Qty)[] lines)
        {
            var sales = Sales();
            foreach (var (code, qty) in lines) sales.AddItem(code, qty);
            return sales.CompleteSale(1000000000, 0, 0, "", "", "");
        }

        private OutboxRouter Router() =>
            new OutboxRouter(_db, _queue, new GenericSink(_sinkConn), NullLogger<OutboxRouter>.Instance, new[] { "sales" });

        private void Exec(string sql)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        [Test]
        public async Task ASaleWithNLines_LandsAsHeaderPlusNLines_QuantityX100_AscendingCloudIds_InTheOrderSold()
        {
            var sale = Sell(("P001", 3), ("P002", 1), ("P003", 12));

            (await Router().TickAsync(100, CancellationToken.None)).Should().Be(1);

            (await CloudScalar($"SELECT count(*) FROM sales WHERE journal_no = '{sale.JournalNo}'")).Should().Be(1L);
            var lines = await CloudLines(sale.JournalNo);
            lines.Select(l => l.Product).Should().Equal("P001", "P002", "P003");
            lines.Select(l => l.Quantity).Should().Equal(300L, 100L, 1200L);
            lines.Select(l => l.Value).Should().Equal(3 * 2500000L, 2500000L, 12 * 2500000L);
            lines.Select(l => l.Id).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            lines[0].Id.Should().BeGreaterThanOrEqualTo(1_000_000_000_000L);
            _queue.GetPendingCloud(100, new[] { "sales" }).Should().BeEmpty();
        }

        [Test]
        public async Task SendingTheSameSaleTwice_LeavesTheRowsAndTheirIdsAsTheyWere()
        {
            var sale = Sell(("P001", 2), ("P002", 5));
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            var first = await CloudLines(sale.JournalNo);
            var sequenceAfterFirst = await CloudScalar("SELECT last_value FROM sale_items_id_seq");

            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            await router.TickAsync(100, CancellationToken.None);

            (await CloudLines(sale.JournalNo)).Should().Equal(first, "no churn: same rows, same ids");
            (await CloudScalar("SELECT last_value FROM sale_items_id_seq")).Should().Be(sequenceAfterFirst,
                "an identical re-send takes no new ids");
        }

        [Test]
        public async Task CrashBetweenTheCloudCommitAndTheLocalMark_TheResendChangesNothing()
        {
            var sale = Sell(("P001", 4), ("P003", 1));
            await Router().TickAsync(100, CancellationToken.None);
            var first = await CloudLines(sale.JournalNo);

            // The cloud committed, then the till died before it marked the queue row.
            Exec("UPDATE sync_queue SET cloud_synced = 0, cloud_synced_at = NULL");
            _queue.GetPendingCloud(100, new[] { "sales" }).Should().HaveCount(1);

            (await Router().TickAsync(100, CancellationToken.None)).Should().Be(1);

            (await CloudLines(sale.JournalNo)).Should().Equal(first);
            (await CloudScalar("SELECT count(*) FROM sale_items")).Should().Be(2L);
            _queue.GetPendingCloud(100, new[] { "sales" }).Should().BeEmpty();
        }

        [Test]
        public async Task LinesThatDiffer_RefuseTheSale_TheCloudLinesAreNeverTouched_AndTheHeaderIsRolledBack()
        {
            var sale = Sell(("P001", 1), ("P002", 2), ("P003", 3));
            await Router().TickAsync(100, CancellationToken.None);
            // The cloud got edited: one quantity changed, one line gone.
            await CloudExec($"UPDATE sale_items SET quantity = 999900 WHERE journal_no = '{sale.JournalNo}' AND product_code = 'P002'");
            await CloudExec($"DELETE FROM sale_items WHERE journal_no = '{sale.JournalNo}' AND product_code = 'P003'");
            var cloudBefore = await CloudLines(sale.JournalNo);
            Exec($"UPDATE sales SET print_count = print_count + 1 WHERE journal_no = '{sale.JournalNo}'");
            var router = Router();

            await router.TickAsync(100, CancellationToken.None);

            (await CloudLines(sale.JournalNo)).Should().Equal(cloudBefore, "nothing inserted, nothing deleted, nothing updated");
            (await CloudScalar($"SELECT print_count FROM sales WHERE journal_no = '{sale.JournalNo}'")).Should().Be(0,
                "the header was rolled back with the refused lines");
            router.LastTickRefused.Should().Be(1);
            _queue.CountCloudJournalConflicts().Should().Be(1);
            _queue.GetPendingCloud(100, new[] { "sales" }).Should().ContainSingle()
                .Which.LastError.Should().Contain("lines_conflict");
        }

        [Test]
        public async Task AMissingGrantOnTheIdSequence_IsOneActionableError_AndTheSaleStaysUnsent()
        {
            string role = "step1_till_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            await using (var admin = new NpgsqlConnection(_baseConn))
            {
                await admin.OpenAsync();
                await ExecAsync(admin, $@"CREATE ROLE {role} LOGIN PASSWORD 'till';
                    GRANT USAGE ON SCHEMA {_schema} TO {role};
                    GRANT INSERT, UPDATE, SELECT ON {_schema}.sales TO {role};
                    GRANT INSERT, SELECT ON {_schema}.sale_items TO {role};");
            }
            try
            {
                var csb = new NpgsqlConnectionStringBuilder(_sinkConn) { Username = role, Password = "till" };
                var log = new ListLogger();
                var router = new OutboxRouter(_db, _queue, new GenericSink(csb.ToString()), log, new[] { "sales" });
                var sale = Sell(("P001", 1));

                await router.TickAsync(100, CancellationToken.None);

                var errors = log.Lines.Where(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error).ToList();
                errors.Should().ContainSingle();
                errors[0].Message.Should().Contain("sale_items_id_seq").And.Contain("42501").And.Contain("USAGE")
                    .And.Contain(sale.JournalNo);
                (await CloudScalar("SELECT count(*) FROM sales")).Should().Be(0L, "rolled back");
                _queue.GetPendingCloud(100, new[] { "sales" }).Should().ContainSingle("kept for the retry");
                _queue.CountCloudJournalConflicts().Should().Be(0, "not the sale's fault");
            }
            finally
            {
                await using var admin = new NpgsqlConnection(_baseConn);
                await admin.OpenAsync();
                await ExecAsync(admin, $"DROP SCHEMA IF EXISTS {_schema} CASCADE; DROP ROLE IF EXISTS {role};");
            }
        }

        private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<OutboxRouter>
        {
            public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Lines { get; } =
                new List<(Microsoft.Extensions.Logging.LogLevel, string)>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Lines.Add((logLevel, formatter(state, exception)));
        }

        [Test]
        public async Task AVoid_ReSendsThroughTheGuard_AndLeavesTheLinesAlone()
        {
            var sale = Sell(("P001", 2), ("P002", 1));
            var router = Router();
            await router.TickAsync(100, CancellationToken.None);
            var before = await CloudLines(sale.JournalNo);

            Sales().VoidSale(sale.JournalNo);
            await router.TickAsync(100, CancellationToken.None);

            Convert.ToInt32(await CloudScalar($"SELECT control FROM sales WHERE journal_no = '{sale.JournalNo}'")).Should().Be(3);
            (await CloudLines(sale.JournalNo)).Should().Equal(before);
            router.LastTickRefused.Should().Be(0);
        }

        [Test]
        public async Task ARefusedHeader_WritesNoLines()
        {
            var sale = Sell(("P001", 2));
            await CloudExec($@"INSERT INTO sales (journal_no, id, doc_type, doc_date, total_value, period_code)
                               VALUES ('{sale.JournalNo}', 1, 'SALE', '2020-01-01', 1, '202001')");
            var router = Router();

            await router.TickAsync(100, CancellationToken.None);

            router.LastTickRefused.Should().Be(1);
            (await CloudScalar("SELECT count(*) FROM sale_items")).Should().Be(0L, "a refused sale writes no lines");
            (await CloudScalar($"SELECT doc_date FROM sales WHERE journal_no = '{sale.JournalNo}'")).Should().Be("2020-01-01");
            _queue.CountCloudJournalConflicts().Should().Be(1);
        }

        [Test]
        public async Task ASaleWithAProductTheCloudDoesNotKnow_IsRolledBackWhole_AndTheOtherSalesGoUp()
        {
            var bad = Sell(("P001", 1), ("PLOCAL", 1));
            var good = Sell(("P002", 2));
            var router = Router();

            await router.TickAsync(100, CancellationToken.None);

            (await CloudScalar($"SELECT count(*) FROM sales WHERE journal_no = '{bad.JournalNo}'")).Should().Be(0L,
                "the header of the rejected sale is rolled back with its lines");
            (await CloudLines(bad.JournalNo)).Should().BeEmpty();
            (await CloudLines(good.JournalNo)).Should().HaveCount(1);
            router.LastTickRefused.Should().Be(1);
            _queue.CountCloudJournalConflicts().Should().Be(1);
            _queue.GetPendingCloud(100, new[] { "sales" }).Should().ContainSingle()
                .Which.LastError.Should().Contain("23503");

            // The cloud learns the product; the held-back sale goes up on its next retry.
            await CloudExec("INSERT INTO products (product_code, name) VALUES ('PLOCAL', 'LOCAL ITEM')");
            var later = new OutboxRouter(_db, _queue, new GenericSink(_sinkConn), NullLogger<OutboxRouter>.Instance,
                new[] { "sales" }, new LaterClock());
            await later.TickAsync(100, CancellationToken.None);

            (await CloudLines(bad.JournalNo)).Select(l => l.Product).Should().Equal("P001", "PLOCAL");
            _queue.GetPendingCloud(100, new[] { "sales" }).Should().BeEmpty();
        }

        private sealed class LaterClock : IClock
        {
            public DateTime Now => DateTime.Now.AddDays(1);
            public DateTime UtcNow => DateTime.UtcNow.AddDays(1);
        }

        [Test]
        public async Task TwoSales_GetDistinctCloudIds_EvenThoughTheTillNumbersItsLinesFromOneEachTime()
        {
            var a = Sell(("P001", 1), ("P002", 1));
            var b = Sell(("P001", 1), ("P002", 1));

            await Router().TickAsync(100, CancellationToken.None);

            var ids = (await CloudLines(a.JournalNo)).Concat(await CloudLines(b.JournalNo)).Select(l => l.Id).ToList();
            ids.Should().HaveCount(4).And.OnlyHaveUniqueItems();
        }

        // ---- restore: the other direction ----

        [Test]
        public async Task Restore_DividesTheQuantityBy100_AndKeepsTheCloudLineIds()
        {
            var sale = Sell(("P001", 3), ("P002", 1), ("P003", 12));
            await Router().TickAsync(100, CancellationToken.None);
            var cloud = await CloudLines(sale.JournalNo);

            // What SnapshotBuilder.CopyTableAsync does with each cloud row: ReverseRowMapper,
            // then into the restored till's own database.
            using var restored = TestDb.Create();
            // The snapshot file is built with foreign keys off (tables are copied one by one).
            using (var off = restored.CreateCommand())
            {
                off.CommandText = "PRAGMA foreign_keys = OFF;";
                off.ExecuteNonQuery();
            }
            await using (var pg = new NpgsqlConnection(_sinkConn))
            {
                await pg.OpenAsync();
                await using var cmd = pg.CreateCommand();
                cmd.CommandText = "SELECT * FROM sale_items";
                await using var rd = await cmd.ExecuteReaderAsync();
                var cols = TableMappings.SaleItems.Columns.Select(c => c.Name).ToList();
                var insert = SnapshotBuilder.BuildInsertSql(TableMappings.SaleItems, cols);
                while (await rd.ReadAsync())
                {
                    var row = ReverseRowMapper.FromReader(TableMappings.SaleItems, rd);
                    using var ins = restored.CreateCommand();
                    ins.CommandText = insert;
                    foreach (var c in cols) ins.Parameters.AddWithValue("@" + c, row[c] ?? DBNull.Value);
                    ins.ExecuteNonQuery();
                }
            }

            var items = new SaleRepository(restored).GetItemsByJournalNo(sale.JournalNo);
            items.Select(i => i.ProductCode).Should().Equal("P001", "P002", "P003");
            // The till holds plain units again, and the cloud ids survive (above int.MaxValue).
            items.Select(i => (long)i.Quantity).Should().Equal(3L, 1L, 12L);
            items.Select(i => i.Id).Should().Equal(cloud.Select(l => l.Id));
        }

        [Test]
        public async Task Restore_OfAQuantityThatIsNotAMultipleOf100_FailsLoudly()
        {
            var sale = Sell(("P001", 1));
            await Router().TickAsync(100, CancellationToken.None);
            await CloudExec($"UPDATE sale_items SET quantity = 150 WHERE journal_no = '{sale.JournalNo}'");

            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = "SELECT * FROM sale_items";
            await using var rd = await cmd.ExecuteReaderAsync();
            (await rd.ReadAsync()).Should().BeTrue();

            Action act = () => ReverseRowMapper.FromReader(TableMappings.SaleItems, rd);

            act.Should().Throw<QuantityScaleException>()
                .Which.Message.Should().Contain(sale.JournalNo).And.Contain("150");
        }
    }
}
