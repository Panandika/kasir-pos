using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.Auth;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Restore;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Restore
{
    // A cloud snapshot is Schema.sql + mirror tables: no users, roles, counters, and
    // config register_id = NULL. After restore the register must be able to log in and
    // must number documents with the paired register's number.
    [TestFixture]
    public class RestoredDatabasePreparationTests
    {
        private string _dir;
        private string _db;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "restore-prep-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _db = Path.Combine(_dir, "snapshot.db");
            CreateSnapshotShapedDb(_db);
        }

        [TearDown]
        public void TearDown()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        // Schema.sql only, exactly what SnapshotBuilder lays down before copying mirror rows.
        private static void CreateSnapshotShapedDb(string path)
        {
            string schema;
            using (var stream = typeof(DbConnection).Assembly.GetManifestResourceStream("Kasir.Data.Schema.sql"))
            using (var reader = new StreamReader(stream))
                schema = reader.ReadToEnd();

            using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = schema;
            cmd.ExecuteNonQuery();
        }

        private static object Scalar(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        [Test]
        public void Snapshot_without_users_gets_loginable_SM_user_and_roles()
        {
            var summary = new CloudSnapshotRestorer.RestoreSummary();

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", summary);

            summary.SeededDefaultLogin.Should().BeTrue();
            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            Convert.ToInt64(Scalar(conn, "SELECT COUNT(*) FROM roles")).Should().Be(3);
            Convert.ToInt64(Scalar(conn, "SELECT COUNT(*) FROM users WHERE username = 'SM' AND is_active = 1")).Should().Be(1);

            var login = new AuthService(conn).Login("SM", "74121");
            login.Success.Should().BeTrue("the seeded default login must work on a restored register");
        }

        [Test]
        public void Restored_snapshot_passes_the_validator_that_rejected_it_before()
        {
            // Before seeding: no active user, validator rejects the snapshot.
            DatabaseValidator.Validate(_db).Errors.Should().Contain(e => e.Contains("No active users"));

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-01", new CloudSnapshotRestorer.RestoreSummary());
            SqliteConnection.ClearAllPools();

            DatabaseValidator.Validate(_db).Errors.Should().NotContain(e => e.Contains("No active users"));
        }

        [TestCase("KLR-01", "01")]
        [TestCase("KLR-03", "03")]
        [TestCase("KLR-99", "99")]
        [TestCase("02", "02")]
        public void Register_id_is_set_from_pairing(string paired, string expected)
        {
            var summary = new CloudSnapshotRestorer.RestoreSummary();

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, paired, summary);

            summary.RegisterId.Should().Be(expected);
            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            Scalar(conn, "SELECT value FROM config WHERE key = 'register_id'").Should().Be(expected);
        }

        // The price catch-up (PullService) runs only on a till that was just restored: the restore leaves the
        // restore time in config for it.
        [Test]
        public void A_restore_leaves_the_price_catch_up_marker_with_the_restore_time()
        {
            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary(),
                new DateTime(2026, 12, 21, 9, 30, 5));

            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            Scalar(conn, "SELECT value FROM config WHERE key = 'price_catchup_pending'").Should().Be("2026-12-21 09:30:05");
            Scalar(conn, "SELECT COUNT(*) FROM config WHERE key = 'price_catchup_built_at'").Should().Be(0L,
                "the catch-up has no age bound any more, so the snapshot's built time is not kept");
        }

        [Test]
        public void The_marker_defaults_to_the_time_of_the_restore()
        {
            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            DateTime.TryParseExact((string)Scalar(conn, "SELECT value FROM config WHERE key = 'price_catchup_pending'"),
                "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)
                .Should().BeTrue("the catch-up needs the restore time to tell a later edit from the snapshot");
        }

        [Test]
        public void Existing_users_are_kept_and_not_reseeded()
        {
            using (var conn = new SqliteConnection($"Data Source={_db};Pooling=False"))
            {
                conn.Open();
                DbConnection.SeedDefaultData(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE users SET display_name = 'Pemilik' WHERE username = 'SM'";
                cmd.ExecuteNonQuery();
            }
            var summary = new CloudSnapshotRestorer.RestoreSummary();

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-01", summary);

            summary.SeededDefaultLogin.Should().BeFalse();
            using var check = new SqliteConnection($"Data Source={_db};Pooling=False");
            check.Open();
            Scalar(check, "SELECT display_name FROM users WHERE username = 'SM'").Should().Be("Pemilik");
        }

        // ---- Step 0 safety: counters and push watermarks survive a restore ----------------
        // A snapshot carries this register's sales and stock movements as of the snapshot but
        // no counters or config, so a restored till would reissue KLR numbers it already
        // pushed (the cloud upsert is keyed on journal_no) and re-push its whole history.

        private void Exec(string sql)
        {
            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private void InsertSale(string journalNo) => Exec(
            $"INSERT INTO sales (doc_type, journal_no, doc_date, period_code) VALUES ('SALE', '{journalNo}', '2026-10-09', '202610')");

        private void InsertMovement(long id) => Exec(
            $@"INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code, qty_out)
               VALUES ({id}, 'P001', 'J-{id}', 'SALE', '2026-10-09', '202610', 100)");

        private string ConfigValue(string key)
        {
            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            return Scalar(conn, $"SELECT value FROM config WHERE key = '{key}'") as string;
        }

        private long CounterValue(string prefix, string reg)
        {
            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            return Convert.ToInt64(Scalar(conn,
                $"SELECT COALESCE((SELECT current_value FROM counters WHERE prefix = '{prefix}' AND register_id = '{reg}'), 0)"));
        }

        [Test]
        public void Receipt_counter_is_raised_to_the_highest_sequence_of_this_register_and_the_next_number_is_one_above()
        {
            InsertSale("KLR-02-2610-0007");
            InsertSale("KLR-02-2611-0012"); // highest: the counter does not restart each month
            InsertSale("KLR-02-2610-0003");
            InsertSale("KLR-01-2611-0500"); // another register
            InsertSale("GHIST-SALE-0999");  // legacy synthetic number

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            CounterValue("KLR", "02").Should().Be(12);
            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            string next = new CounterRepository(conn).GetNext("KLR", "02");
            Numbering.TryParseReceiptSequence(next, "02", out int seq).Should().BeTrue(next);
            seq.Should().Be(13);
        }

        [Test]
        public void A_snapshot_missing_a_document_table_still_restores_and_raises_the_other_counters()
        {
            InsertSale("KLR-02-2610-0007");
            Exec("PRAGMA foreign_keys=OFF; DROP TABLE cash_transactions;");

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            CounterValue("KLR", "02").Should().Be(7);
        }

        [Test]
        public void Receipt_counter_is_never_lowered_by_the_restore()
        {
            Exec("INSERT INTO counters (prefix, register_id, current_value) VALUES ('KLR', '02', 90)");
            InsertSale("KLR-02-2610-0007");

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            CounterValue("KLR", "02").Should().Be(90);
        }

        [Test]
        public void Receipt_counter_ignores_other_registers_and_legacy_numbers()
        {
            InsertSale("KLR-01-2611-0500");
            InsertSale("GHIST-SALE-0999");

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            CounterValue("KLR", "02").Should().Be(0);
        }

        [Test]
        public void Every_per_register_document_counter_is_raised_from_the_local_maximum()
        {
            InsertSale("KLR-02-2610-0007");
            Exec("INSERT INTO stock_adjustments (journal_no, doc_type, doc_date, period_code) VALUES ('OPN-02-2610-0042', 'OPNAME', '2026-10-09', '202610')");
            Exec("INSERT INTO stock_adjustments (journal_no, doc_type, doc_date, period_code) VALUES ('OTM-02-2611-0003', 'OPNAME', '2026-10-09', '202610')");
            Exec("INSERT INTO purchases (journal_no, doc_type, doc_date, sub_code, period_code) VALUES ('BPB-02-2610-0015', 'RECEIPT', '2026-10-09', 'S1', '202610')");
            Exec("INSERT INTO purchases (journal_no, doc_type, doc_date, sub_code, period_code) VALUES ('MSK-02-2610-0009', 'PURCHASE', '2026-10-09', 'S1', '202610')");
            Exec("INSERT INTO purchases (journal_no, doc_type, doc_date, sub_code, period_code) VALUES ('RMS-02-2610-0002', 'PURCHASE_RETURN', '2026-10-09', 'S1', '202610')");
            Exec("INSERT INTO orders (journal_no, doc_type, doc_date, sub_code, period_code) VALUES ('OMS-02-2610-0021', 'PURCHASE_ORDER', '2026-10-09', 'S1', '202610')");
            Exec("INSERT INTO stock_transfers (journal_no, doc_type, doc_date, period_code) VALUES ('TRM-02-2610-0004', 'TRANSFER', '2026-10-09', '202610')");
            Exec("INSERT INTO memorial_journals (journal_no, doc_type, doc_date, period_code) VALUES ('UMH-02-2610-0031', 'MEMORIAL', '2026-10-09', '202610')");
            Exec("INSERT INTO cash_transactions (journal_no, doc_type, doc_date, period_code) VALUES ('KKL-02-2610-0006', 'CASH_OUT', '2026-10-09', '202610')");
            // Documents that exist only as stock movements (BMC quick intake) are found too.
            Exec(@"INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code, qty_in)
                   VALUES (4300000001, '9001', 'BMC-02-2610-0008', 'PURCHASE', '2026-10-09', '202610', 100)");

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            CounterValue("KLR", "02").Should().Be(7);
            CounterValue("OPN", "02").Should().Be(42);
            CounterValue("OTM", "02").Should().Be(3);
            CounterValue("BPB", "02").Should().Be(15);
            CounterValue("MSK", "02").Should().Be(9);
            CounterValue("RMS", "02").Should().Be(2);
            CounterValue("OMS", "02").Should().Be(21);
            CounterValue("TRM", "02").Should().Be(4);
            CounterValue("UMH", "02").Should().Be(31);
            CounterValue("KKL", "02").Should().Be(6);
            CounterValue("BMC", "02").Should().Be(8);
            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            Numbering.TryParseDocumentNumber(new CounterRepository(conn).GetNext("OPN", "02"), "02", out _, out int next).Should().BeTrue();
            next.Should().Be(43);
        }

        [Test]
        public void Document_counters_of_other_registers_and_legacy_numbers_are_ignored_and_none_is_lowered()
        {
            Exec("INSERT INTO counters (prefix, register_id, current_value) VALUES ('OPN', '02', 90)");
            Exec("INSERT INTO stock_adjustments (journal_no, doc_type, doc_date, period_code) VALUES ('OPN-02-2610-0042', 'OPNAME', '2026-10-09', '202610')");
            Exec("INSERT INTO stock_adjustments (journal_no, doc_type, doc_date, period_code) VALUES ('OPN-01-2610-0500', 'OPNAME', '2026-10-09', '202610')");
            Exec("INSERT INTO purchases (journal_no, doc_type, doc_date, sub_code, period_code) VALUES ('LEGACY-9', 'RECEIPT', '2026-10-09', 'S1', '202610')");

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            CounterValue("OPN", "02").Should().Be(90, "never lowered");
            CounterValue("OPN", "01").Should().Be(0, "another register's numbers do not raise this till's counters");
            CounterValue("BPB", "02").Should().Be(0);
        }

        [Test]
        public void Push_watermarks_are_seeded_to_the_local_pos_band_maximum_only()
        {
            long own = PosIdRange.Base + 2 * PosIdRange.PerRegister + 1;
            InsertMovement(5);
            InsertMovement(own);
            InsertMovement(5_000_000_007L); // dashboard-originated: never part of the push band

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            ConfigValue(WatermarkPusher.StockMovementsWatermarkKey).Should().Be(own.ToString());
        }

        [Test]
        public void Push_watermark_is_seeded_from_legacy_and_own_range_ids_only()
        {
            long own = PosIdRange.Base + 2 * PosIdRange.PerRegister + 40;      // register 02
            long other = PosIdRange.Base + 99 * PosIdRange.PerRegister + 70;   // register 99, higher
            InsertMovement(5);
            InsertMovement(4_290_000_000L);
            InsertMovement(own);
            InsertMovement(other);
            InsertMovement(5_000_000_007L);

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            ConfigValue(WatermarkPusher.StockMovementsWatermarkKey).Should().Be(own.ToString(),
                "another register's higher ids must not push this register's watermark above its own next ids");
        }

        [Test]
        public void Band_watermark_is_seeded_from_band_ids_only_and_never_moves_the_main_one()
        {
            long own = PosIdRange.Base + 2 * PosIdRange.PerRegister + 40;
            InsertMovement(own);
            InsertMovement(PosIdRange.UnregisteredLo + 3);
            InsertMovement(PosIdRange.UnregisteredLo + 9);
            InsertMovement(5_000_000_007L); // dashboard-originated: not part of any pass

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            ConfigValue(WatermarkPusher.StockMovementsUnregisteredWatermarkKey).Should().Be((PosIdRange.UnregisteredLo + 9).ToString());
            ConfigValue(WatermarkPusher.StockMovementsWatermarkKey).Should().Be(own.ToString(),
                "band rows must not lift the main watermark above this register's own next ids");
        }

        // N1 scenario B: once any till has pushed band rows every snapshot contains them. The
        // restored till must still push its own new rows from the first sale on.
        [Test]
        public async Task Restore_with_band_rows_and_other_registers_rows_still_pushes_this_registers_new_rows()
        {
            long own = PosIdRange.Base + 2 * PosIdRange.PerRegister + 40;        // register 02
            long other99 = PosIdRange.Base + 99 * PosIdRange.PerRegister + 70;   // register 99, higher
            InsertMovement(5);
            InsertMovement(own);
            InsertMovement(other99);
            InsertMovement(PosIdRange.UnregisteredLo + 3);
            InsertMovement(PosIdRange.UnregisteredLo + 9);

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            long fresh = new StockMovementRepository(conn).Insert(new Kasir.Models.StockMovement
            {
                ProductCode = "P001", JournalNo = "KLR-02-2610-0001", MovementType = "SALE",
                DocDate = "2026-10-09", PeriodCode = "202610", QtyOut = 100, LocationCode = "T"
            });
            fresh.Should().Be(own + 1, "the till continues in its own range");
            var sink = new InMemoryMirrorSink();
            var pusher = new WatermarkPusher(conn, sink, null);

            await pusher.DrainAsync("stock_movements", WatermarkPusher.StockMovementsWatermarkKey, 100, 5, CancellationToken.None);
            await pusher.DrainAsync("stock_movements", WatermarkPusher.StockMovementsUnregisteredWatermarkKey, 100, 5, CancellationToken.None);

            sink.Table("stock_movements").Keys.Should().BeEquivalentTo(new[] { fresh.ToString() },
                "restored rows are already in the cloud; only the new row goes out");
        }

        [Test]
        public void Push_watermark_falls_back_to_the_legacy_maximum_when_this_register_has_no_rows_yet()
        {
            InsertMovement(5);
            InsertMovement(4_290_000_000L);
            InsertMovement(PosIdRange.Base + 99 * PosIdRange.PerRegister + 70);

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            ConfigValue(WatermarkPusher.StockMovementsWatermarkKey).Should().Be("4290000000");
        }

        [Test]
        public void Shift_watermark_is_seeded_to_the_local_maximum()
        {
            Exec(@"INSERT INTO shifts (id, register_id, shift_number, cashier_id, opened_at, status)
                   VALUES (7, '02', '1', 1, '2026-10-09 07:00:00', 'C')");

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            ConfigValue(WatermarkPusher.ShiftsWatermarkKey).Should().Be("7");
        }

        // N2: the restore seed marks only rows that are already there as pushed. A shift the
        // till opens afterwards gets an id above it, so the seed can never hide it.
        [Test]
        public void A_shift_opened_after_the_restore_is_above_the_seeded_shift_watermark()
        {
            Exec(@"INSERT INTO shifts (id, register_id, shift_number, cashier_id, opened_at, status)
                   VALUES (7, '02', '1', 1, '2026-10-09 07:00:00', 'C')");

            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            using var conn = new SqliteConnection($"Data Source={_db};Pooling=False");
            conn.Open();
            long next = new ShiftRepository(conn).OpenShift(new Kasir.Models.Shift
            {
                ShiftNumber = "2", CashierId = 1, RegisterId = "02", OpenedAt = "2026-10-10 07:00:00", Status = "O"
            });
            next.Should().BeGreaterThan(long.Parse(ConfigValue(WatermarkPusher.ShiftsWatermarkKey)));
        }

        [Test]
        public void Watermarks_stay_at_zero_when_nothing_was_restored_and_are_never_lowered()
        {
            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());
            ConfigValue(WatermarkPusher.StockMovementsWatermarkKey).Should().Be("0", "Schema.sql seeds 0");
            ConfigValue(WatermarkPusher.ShiftsWatermarkKey).Should().Be("0");

            Exec($"UPDATE config SET value = '9000000000' WHERE key = '{WatermarkPusher.StockMovementsWatermarkKey}'");
            InsertMovement(PosIdRange.Base + 2 * PosIdRange.PerRegister + 1);
            CloudSnapshotRestorer.PrepareRestoredDatabase(_db, "KLR-02", new CloudSnapshotRestorer.RestoreSummary());

            ConfigValue(WatermarkPusher.StockMovementsWatermarkKey).Should().Be("9000000000");
        }

        [TestCase("KLR-01", "01")]
        [TestCase("klr-2", "02")]
        [TestCase(" 03 ", "03")]
        [TestCase("KLR", null)]
        [TestCase("", null)]
        [TestCase(null, null)]
        public void NormalizeRegisterId(string input, string expected)
        {
            DbConnection.NormalizeRegisterId(input).Should().Be(expected);
        }
    }
}
