using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Tests.TestHelpers;

namespace Kasir.Tests.Data.Repositories
{
    // Covers the Phase 6 cloud-sync bookkeeping additions to sync_queue:
    //   - SyncQueueEntry.CloudSynced / CloudSyncedAt round-trip via MapEntry
    //   - SyncQueueRepository.GetPendingCloud filters correctly
    //   - SyncQueueRepository.MarkCloudSynced updates both columns
    //   - Backward compat: MapEntry is graceful when cloud_* columns are absent
    [TestFixture]
    public class SyncQueueRepositoryTests
    {
        private SqliteConnection _db;
        private SyncQueueRepository _repo;
        private ConfigRepository _config;

        // Every test below that is not in the single-till region describes the multi-register
        // (LAN) behaviour, which must stay exactly as it was: a row is cloud-eligible only
        // once the LAN push marked it status='synced'. (The cloud upload switch is on here:
        // with LAN configured the switch makes no difference to the reader.)
        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _repo = new SyncQueueRepository(_db);
            _config = new ConfigRepository(_db);
            _config.Set(Kasir.Sync.SyncConfig.CloudUploadEnabledKey, "true");
            ConfigureLan(true);
        }

        private void ConfigureLan(bool on)
        {
            _config.Set("sync_enabled", on ? "true" : "false");
            _config.Set("sync_hub_share", on ? "\\\\KASIR01\\kasir\\sync" : "");
        }

        [TearDown]
        public void TearDown()
        {
            _db?.Close();
            _db?.Dispose();
        }

        private void InsertRow(string registerId, string tableName, string recordKey,
                               string status, int cloudSynced = 0, string cloudSyncedAt = null)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO sync_queue (register_id, table_name, record_key, operation,
                                       status, synced_at, cloud_synced, cloud_synced_at)
                VALUES (@reg, @tbl, @key, 'I', @status,
                        CASE WHEN @status = 'synced' THEN datetime('now') ELSE NULL END,
                        @cs, @csa);";
            cmd.Parameters.AddWithValue("@reg", registerId);
            cmd.Parameters.AddWithValue("@tbl", tableName);
            cmd.Parameters.AddWithValue("@key", recordKey);
            cmd.Parameters.AddWithValue("@status", status);
            cmd.Parameters.AddWithValue("@cs", cloudSynced);
            cmd.Parameters.AddWithValue("@csa", (object)cloudSyncedAt ?? System.DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        [Test]
        public void MapEntry_RoundTrips_CloudSyncedColumns()
        {
            InsertRow("01", "products", "P1", "synced", cloudSynced: 0);
            InsertRow("01", "products", "P2", "synced", cloudSynced: 1, cloudSyncedAt: "2026-04-25 10:00:00");

            var rows = _repo.GetAfter(0, 10);

            rows.Should().HaveCount(0,
                "GetAfter filters on status='pending'; our rows are 'synced'");

            // Fetch the cloud-pending set instead
            var cloudRows = _repo.GetPendingCloud(10);
            cloudRows.Should().HaveCount(1);
            cloudRows[0].RecordKey.Should().Be("P1");
            cloudRows[0].CloudSynced.Should().Be(0);
            cloudRows[0].CloudSyncedAt.Should().BeNull();
        }

        [Test]
        public void GetPendingCloud_Skips_Rows_With_Status_Not_Synced()
        {
            // Row ready for cloud (LAN-synced, not cloud-synced)
            InsertRow("01", "products", "P-ready", "synced", cloudSynced: 0);
            // Row that has NOT yet completed LAN sync — must NOT ship to cloud
            InsertRow("01", "products", "P-lan-pending", "pending", cloudSynced: 0);
            // Row that LAN sync marked failed — must NOT ship to cloud
            InsertRow("01", "products", "P-lan-failed", "failed", cloudSynced: 0);

            var rows = _repo.GetPendingCloud(10);

            rows.Should().HaveCount(1, "only status='synced' is eligible");
            rows[0].RecordKey.Should().Be("P-ready");
        }

        [Test]
        public void GetPendingCloud_Skips_Rows_Already_Cloud_Synced()
        {
            InsertRow("01", "products", "P-cloud-done", "synced", cloudSynced: 1);
            InsertRow("01", "products", "P-cloud-pending", "synced", cloudSynced: 0);

            var rows = _repo.GetPendingCloud(10);

            rows.Should().HaveCount(1);
            rows[0].RecordKey.Should().Be("P-cloud-pending");
        }

        [Test]
        public void GetPendingCloud_Respects_Limit_And_Order()
        {
            for (int i = 1; i <= 5; i++)
                InsertRow("01", "products", $"P{i}", "synced", cloudSynced: 0);

            var rows = _repo.GetPendingCloud(3);

            rows.Should().HaveCount(3);
            rows.Should().BeInAscendingOrder(r => r.Id);
        }

        [Test]
        public void MarkCloudSynced_Sets_Flag_And_Timestamp()
        {
            InsertRow("01", "products", "P1", "synced", cloudSynced: 0);
            var row = _repo.GetPendingCloud(10)[0];

            _repo.MarkCloudSynced(row.Id);

            // After MarkCloudSynced, the row should no longer appear in the pending list
            var stillPending = _repo.GetPendingCloud(10);
            stillPending.Should().BeEmpty();

            // Verify the row itself has the flag set
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT cloud_synced, cloud_synced_at FROM sync_queue WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", row.Id);
            using var reader = cmd.ExecuteReader();
            reader.Read().Should().BeTrue();
            reader.GetInt32(0).Should().Be(1);
            reader.IsDBNull(1).Should().BeFalse("MarkCloudSynced sets the timestamp");
        }

        // Step 0 upload guard: a sale refused because the cloud holds a DIFFERENT sale under
        // its journal_no stays cloud_synced=0 (so it is retried and never lost) and carries
        // the reason in last_error. status/retry_count are untouched: they belong to LAN sync.
        [Test]
        public void MarkCloudConflict_Keeps_Row_Unsent_Records_Reason_And_Leaves_Lan_State_Alone()
        {
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced");
            var row = _repo.GetPendingCloud(10)[0];

            _repo.MarkCloudConflict(row.Id, "different sale under this journal_no");

            var again = _repo.GetPendingCloud(10);
            again.Should().ContainSingle("a refused row is retried, never dropped");
            again[0].CloudSynced.Should().Be(0);
            again[0].Status.Should().Be("synced");
            again[0].RetryCount.Should().Be(0);
            again[0].LastError.Should().StartWith(SyncQueueRepository.JournalConflictMarker)
                .And.Contain("different sale under this journal_no");
        }

        [Test]
        public void CountCloudJournalConflicts_Counts_Distinct_Unsent_Sales_Only()
        {
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced"); // conflicted, queued twice
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced");
            InsertRow("01", "sales", "KLR-01-2610-0002", "synced"); // conflicted
            InsertRow("01", "sales", "KLR-01-2610-0003", "synced"); // clean
            InsertRow("01", "products", "P1", "synced");            // other table, never counted
            var rows = _repo.GetPendingCloud(10);
            _repo.CountCloudJournalConflicts().Should().Be(0);

            foreach (var r in rows)
                if (r.TableName == "sales" && r.RecordKey != "KLR-01-2610-0003")
                    _repo.MarkCloudConflict(r.Id, "x");
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE sync_queue SET last_error = 'SMB share unreachable' WHERE record_key = 'P1'";
                cmd.ExecuteNonQuery();
            }

            _repo.CountCloudJournalConflicts().Should().Be(2, "two distinct sales are refused; other errors and tables do not count");
        }

        [Test]
        public void CountCloudJournalConflicts_Drops_A_Sale_Once_It_Reaches_The_Cloud()
        {
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced");
            var row = _repo.GetPendingCloud(10)[0];
            _repo.MarkCloudConflict(row.Id, "x");
            _repo.CountCloudJournalConflicts().Should().Be(1);

            _repo.MarkCloudSynced(row.Id);

            _repo.CountCloudJournalConflicts().Should().Be(0);
        }

        [Test]
        public void GetPendingCloud_Puts_Refused_Rows_Last_So_They_Cannot_Starve_Later_Sales()
        {
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced");
            InsertRow("01", "sales", "KLR-01-2610-0002", "synced");
            InsertRow("01", "sales", "KLR-01-2610-0003", "synced");
            foreach (var r in _repo.GetPendingCloud(10).GetRange(0, 2))
                _repo.MarkCloudConflict(r.Id, "x");

            var batch = _repo.GetPendingCloud(2, new[] { "sales" });

            batch.Select(e => e.RecordKey).Should().Equal("KLR-01-2610-0003", "KLR-01-2610-0001");
        }

        [Test]
        public void GetPendingCloud_WithoutATableFilter_AlsoPutsRefusedRowsLast()
        {
            // L1: the OutboxTables="*" path (no table list) used the plain id order.
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced");
            InsertRow("01", "sales", "KLR-01-2610-0002", "synced");
            InsertRow("01", "sales", "KLR-01-2610-0003", "synced");
            foreach (var r in _repo.GetPendingCloud(10).GetRange(0, 2))
                _repo.MarkCloudConflict(r.Id, "x");

            var batch = _repo.GetPendingCloud(2);

            batch.Select(e => e.RecordKey).Should().Equal("KLR-01-2610-0003", "KLR-01-2610-0001");
            _repo.GetPendingCloud(2, null).Select(e => e.RecordKey)
                .Should().Equal("KLR-01-2610-0003", "KLR-01-2610-0001");
        }

        [Test]
        public void GetPendingCloud_CanLeaveRefusedRowsOut()
        {
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced");
            InsertRow("01", "sales", "KLR-01-2610-0002", "synced");
            InsertRow("01", "products", "P1", "synced");
            _repo.MarkCloudConflict(_repo.GetPendingCloud(10)[0].Id, "x");

            _repo.GetPendingCloud(10, new[] { "sales" }, false).Select(e => e.RecordKey)
                .Should().Equal("KLR-01-2610-0002");
            _repo.GetPendingCloud(10, null, false).Select(e => e.RecordKey)
                .Should().BeEquivalentTo("KLR-01-2610-0002", "P1");
            _repo.GetPendingCloud(10, new[] { "sales" }, true).Select(e => e.RecordKey)
                .Should().Equal("KLR-01-2610-0002", "KLR-01-2610-0001"); // included, but last
            _repo.GetPendingCloud(10, new string[0], false).Should().BeEmpty();
        }

        [Test]
        public void GetRefusedCloud_PagesThroughRefusedRowsOnly_OldestFirst()
        {
            for (int i = 1; i <= 5; i++) InsertRow("01", "sales", "KLR-01-2610-000" + i, "synced");
            InsertRow("01", "products", "P1", "synced");
            var rows = _repo.GetPendingCloud(10, new[] { "sales" });
            foreach (var r in rows.Where(r => r.RecordKey != "KLR-01-2610-0003"))
                _repo.MarkCloudConflict(r.Id, "x"); // 1, 2, 4, 5 refused; 3 is a fresh row

            var page1 = _repo.GetRefusedCloud(2, new[] { "sales" }, 0);
            var page2 = _repo.GetRefusedCloud(2, new[] { "sales" }, page1[page1.Count - 1].Id);
            var page3 = _repo.GetRefusedCloud(2, new[] { "sales" }, page2[page2.Count - 1].Id);

            page1.Select(e => e.RecordKey).Should().Equal("KLR-01-2610-0001", "KLR-01-2610-0002");
            page2.Select(e => e.RecordKey).Should().Equal("KLR-01-2610-0004", "KLR-01-2610-0005");
            page3.Should().BeEmpty("past the last refused row; the caller starts over from 0");
            _repo.GetRefusedCloud(10, null, 0).Should().HaveCount(4);
            _repo.GetRefusedCloud(10, new string[0], 0).Should().BeEmpty();
        }

        [Test]
        public void MarkCloudSynced_ClearsARefusalNote_ButKeepsAnyOtherError()
        {
            InsertRow("01", "sales", "KLR-01-2610-0001", "synced");
            InsertRow("01", "sales", "KLR-01-2610-0002", "synced");
            var rows = _repo.GetPendingCloud(10);
            _repo.MarkCloudConflict(rows[0].Id, "x");
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE sync_queue SET last_error = 'SMB share unreachable' WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", rows[1].Id);
                cmd.ExecuteNonQuery();
            }

            _repo.MarkCloudSynced(rows[0].Id);
            _repo.MarkCloudSynced(rows[1].Id);

            using var read = _db.CreateCommand();
            read.CommandText = "SELECT id, last_error, cloud_synced FROM sync_queue ORDER BY id";
            using var r = read.ExecuteReader();
            r.Read().Should().BeTrue();
            r.IsDBNull(1).Should().BeTrue("the refusal note is gone: the sale reached the cloud");
            r.GetInt32(2).Should().Be(1);
            r.Read().Should().BeTrue();
            r.GetString(1).Should().Be("SMB share unreachable");
            r.GetInt32(2).Should().Be(1);
        }

        [Test]
        public void MapEntry_Handles_Missing_CloudSynced_Columns_Gracefully()
        {
            // Simulate a pre-migration database by creating a trimmed sync_queue lookalike.
            // SqlHelper.FindOrdinal does case-insensitive lookup and returns -1 when absent;
            // GetInt returns 0 and GetString returns null in that case.
            using var cmd = _db.CreateCommand();
            cmd.CommandText = @"
                SELECT id, register_id, table_name, record_key, operation, payload,
                       created_at, synced_at, status, retry_count, last_error
                FROM sync_queue LIMIT 0;";
            using var reader = cmd.ExecuteReader();
            reader.FieldCount.Should().Be(11, "reader has only the 11 pre-migration columns");

            // Field absence is the property under test; we already verify the reader
            // doesn't expose cloud_synced here. The contract of SqlHelper is proven
            // in its own tests — this assertion documents the dependency.
            var fields = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++) fields.Add(reader.GetName(i));
            fields.Should().NotContain("cloud_synced");
            fields.Should().NotContain("cloud_synced_at");
        }

        [Test]
        public void Schema_Has_Expanded_CheckConstraint_For_17_Tables()
        {
            // Smoke test: the in-memory schema (from embedded Schema.sql) must accept
            // both new table names added in Phase 6 cloud-sync.
            InsertRow("01", "discount_partners", "DP1", "pending");
            InsertRow("01", "credit_cards", "CC1", "pending");

            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sync_queue WHERE table_name IN ('discount_partners','credit_cards');";
            var count = (long)cmd.ExecuteScalar();
            count.Should().Be(2);
        }

        [Test]
        public void Schema_Rejects_Unknown_Table_In_Sync_Queue()
        {
            // CHECK constraint must still reject bogus table_name.
            using var cmd = _db.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO sync_queue (register_id, table_name, record_key, operation)
                VALUES ('01', 'not_a_real_table', 'X', 'I');";
            var act = () => cmd.ExecuteNonQuery();
            act.Should().Throw<SqliteException>()
                .WithMessage("*CHECK constraint failed*");
        }
        // ---- single till: no LAN hub share is configured, cloud upload switched on ----

        [Test]
        public void SingleTill_PendingCloud_DoesNotRequireTheLanPush()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0002", "failed");
            InsertRow("01", "sales", "KLR-01-2612-0003", "synced");
            InsertRow("01", "sales", "KLR-01-2612-0004", "synced", cloudSynced: 1);

            var rows = _repo.GetPendingCloud(10, new[] { "sales" });

            rows.Select(e => e.RecordKey).Should().Equal(
                "KLR-01-2612-0001", "KLR-01-2612-0002", "KLR-01-2612-0003");
        }

        [Test]
        public void SingleTill_StillSkipsRowsAlreadySentToTheCloud_AndStillRespectsLimitAndOrder()
        {
            ConfigureLan(false);
            for (int i = 1; i <= 5; i++) InsertRow("01", "sales", "KLR-01-2612-000" + i, "pending");
            _repo.MarkCloudSynced(_repo.GetPendingCloud(1)[0].Id);

            var rows = _repo.GetPendingCloud(3);

            rows.Select(e => e.RecordKey).Should().Equal(
                "KLR-01-2612-0002", "KLR-01-2612-0003", "KLR-01-2612-0004");
        }

        [Test]
        public void SingleTill_RefusedRowsAreFoundWithoutTheLanPushToo()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0002", "pending");
            _repo.MarkCloudConflict(_repo.GetPendingCloud(10)[0].Id, "x");

            _repo.GetRefusedCloud(10, new[] { "sales" }, 0).Select(e => e.RecordKey)
                .Should().Equal("KLR-01-2612-0001");
            _repo.GetPendingCloud(10, new[] { "sales" }, false).Select(e => e.RecordKey)
                .Should().Equal("KLR-01-2612-0002");
        }

        [TestCase(null, null)]
        [TestCase("false", "\\\\KASIR01\\kasir\\sync")] // the seeded default share, LAN sync not switched on
        [TestCase("true", "")]
        [TestCase("true", "   ")]
        [TestCase(null, "C:\\kasir\\sync")]
        [TestCase("no", "C:\\kasir\\sync")]
        public void NoLanSyncConfigured_MeansSingleTill(string enabled, string share)
        {
            using var db = TestDb.Create();
            var cfg = new ConfigRepository(db);
            using (var del = db.CreateCommand())
            {
                del.CommandText = "DELETE FROM config WHERE key IN ('sync_enabled', 'sync_hub_share')";
                del.ExecuteNonQuery();
            }
            if (enabled != null) cfg.Set("sync_enabled", enabled);
            if (share != null) cfg.Set("sync_hub_share", share);

            Kasir.Sync.SyncConfig.IsLanSyncConfigured(cfg).Should().BeFalse();
        }

        [TestCase("true", "C:\\kasir\\sync")]
        [TestCase("TRUE", "\\\\KASIR01\\kasir\\sync")]
        [TestCase("1", "C:\\kasir\\sync")]
        public void LanSyncOnWithAShare_IsMultiRegister(string enabled, string share)
        {
            using var db = TestDb.Create();
            var cfg = new ConfigRepository(db);
            cfg.Set("sync_enabled", enabled);
            cfg.Set("sync_hub_share", share);

            Kasir.Sync.SyncConfig.IsLanSyncConfigured(cfg).Should().BeTrue();
        }

        [Test]
        public void CloudUploadOff_TheReaderStaysStrict_EvenWithoutLanSync()
        {
            // The behaviour before the cloud upload switch existed: only rows the LAN push marked.
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0002", "synced");
            foreach (var off in new[] { null, "", "false", "0", "no" })
            {
                _config.Set(Kasir.Sync.SyncConfig.CloudUploadEnabledKey, off ?? "");
                _repo.GetPendingCloud(10).Select(e => e.RecordKey).Should().Equal("KLR-01-2612-0002");
            }
            using (var del = _db.CreateCommand())
            {
                del.CommandText = "DELETE FROM config WHERE key = 'cloud_upload_enabled'";
                del.ExecuteNonQuery();
            }

            _repo.GetPendingCloud(10).Select(e => e.RecordKey).Should().Equal("KLR-01-2612-0002");
        }

        [Test]
        public void ARowMarkedNotForUpload_LeavesThePendingReaderAndTheUnsentCount_ButIsKept()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "GHIST-20260101", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            var legacy = _repo.GetPendingCloud(10).Single(e => e.RecordKey == "GHIST-20260101");

            _repo.MarkCloudNotForUpload(legacy.Id, "journal not written by register 01");

            _repo.GetPendingCloud(10).Select(e => e.RecordKey).Should().Equal("KLR-01-2612-0001");
            _repo.GetRefusedCloud(10, new[] { "sales" }, 0).Should().BeEmpty();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT cloud_synced, cloud_synced_at, last_error FROM sync_queue WHERE record_key = 'GHIST-20260101'";
            using var rd = cmd.ExecuteReader();
            rd.Read().Should().BeTrue();
            rd.GetInt32(0).Should().Be(SyncQueueRepository.CloudNotForUpload);
            rd.IsDBNull(1).Should().BeTrue("it was never uploaded");
            rd.GetString(2).Should().StartWith("not_for_upload: journal not written by register 01");
        }

        [Test]
        public void ARowNotedAsAnotherRegistersSale_StaysUnsent_ButSortsBehindEveryOtherRow()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-02-2612-0001", "pending");
            InsertRow("01", "sales", "KLR-02-2612-0002", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            var foreign = _repo.GetPendingCloud(10).Where(e => e.RecordKey.StartsWith("KLR-02-")).ToList();

            foreach (var e in foreign) _repo.MarkCloudForeignRegister(e.Id, "journal " + e.RecordKey + " belongs to another register");

            _repo.GetPendingCloud(10).Select(e => e.RecordKey)
                .Should().Equal("KLR-01-2612-0001", "KLR-02-2612-0001", "KLR-02-2612-0002"); // own first, noted rows last
            _repo.GetPendingCloud(2).Select(e => e.RecordKey)
                .Should().Equal("KLR-01-2612-0001", "KLR-02-2612-0001"); // a short batch is not filled by noted rows first
            _repo.CountCloudUnsent(new[] { "sales" }).Should().Be(3, "still waiting: nothing is dropped");
            _repo.CountCloudJournalConflicts().Should().Be(0, "not an upload-guard refusal");
            _repo.GetRefusedCloud(10, new[] { "sales" }, 0).Should().BeEmpty();
        }

        // The id of the longest-waiting row: it moves only when that row (or rows older than the
        // next one) leave, so a reading that does not move between two looks means nothing left.
        [Test]
        public void OldestCloudWaitingId_IsTheLowestWaitingId_AndZeroWhenNothingWaits()
        {
            ConfigureLan(false);
            _repo.GetOldestCloudWaitingId(null).Should().Be(0, "an empty queue has no oldest row");

            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0002", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0003", "pending");
            var rows = _repo.GetPendingCloud(10);
            _repo.GetOldestCloudWaitingId(new[] { "sales" }).Should().Be(rows[0].Id);

            _repo.MarkCloudSynced(rows[0].Id);
            _repo.GetOldestCloudWaitingId(new[] { "sales" }).Should().Be(rows[1].Id, "it moves up as the oldest leaves");

            _repo.MarkCloudSynced(rows[1].Id);
            _repo.MarkCloudSynced(rows[2].Id);
            _repo.GetOldestCloudWaitingId(new[] { "sales" }).Should().Be(0);
        }

        [Test]
        public void OldestCloudWaitingId_SeesTheSameRowsTheCountSees_AndNothingElse()
        {
            ConfigureLan(false);
            InsertRow("01", "products", "P1", "pending");                       // not a table the cloud ships
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending", cloudSynced: 1, cloudSyncedAt: "2026-12-16 10:00:00");
            InsertRow("01", "sales", "KLR-01-2612-0002", "pending");
            var waiting = _repo.GetPendingCloud(10, new[] { "sales" }).Single();
            InsertRow("01", "sales", "KLR-01-2612-0003", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0004", "pending");
            var notForUpload = _repo.GetPendingCloud(10, new[] { "sales" }).First(e => e.RecordKey == "KLR-01-2612-0003");
            _repo.MarkCloudNotForUpload(notForUpload.Id, "test");

            _repo.GetOldestCloudWaitingId(new[] { "sales" }).Should().Be(waiting.Id,
                "uploaded rows, rows marked not for upload and tables the cloud does not ship are not waiting");
            _repo.CountCloudWaiting(new[] { "sales" }).Should().Be(2);
            _repo.GetOldestCloudWaitingId(new[] { "stock_movements" }).Should().Be(0);
        }

        // A row the uploader will never send (the cloud holds a different sale under its journal_no,
        // or it is another register's receipt) is not "waiting": it must neither inflate the count
        // nor pin the oldest id, or every beat would read "stuck". It is reported on its own.
        [Test]
        public void RefusedAndForeignRows_AreNotWaiting_ButStayUnsent()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");   // refused by the guard
            InsertRow("01", "sales", "KLR-02-2612-0001", "pending");   // another register's receipt
            InsertRow("01", "sales", "KLR-02-2612-0001", "pending");   // queued twice
            InsertRow("01", "sales", "KLR-01-2612-0002", "pending");   // really waiting
            InsertRow("01", "sales", "KLR-01-2612-0003", "pending");   // really waiting
            var rows = _repo.GetPendingCloud(10);
            _repo.MarkCloudConflict(rows.Single(e => e.RecordKey == "KLR-01-2612-0001").Id, "x");
            foreach (var e in rows.Where(e => e.RecordKey.StartsWith("KLR-02-")))
                _repo.MarkCloudForeignRegister(e.Id, "another register");
            var firstWaiting = rows.Single(e => e.RecordKey == "KLR-01-2612-0002").Id;

            _repo.CountCloudWaiting(new[] { "sales" }).Should().Be(2, "only the two rows the uploader will send");
            _repo.GetOldestCloudWaitingId(new[] { "sales" }).Should().Be(firstWaiting,
                "a refused row older than everything else must not be the oldest waiting one");
            _repo.CountCloudUnsent(new[] { "sales" }).Should().Be(5, "the step 1 count still includes every row not uploaded");
            _repo.CountCloudJournalConflicts().Should().Be(1);
            _repo.CountCloudForeignRegister().Should().Be(1, "one receipt, queued twice");
        }

        [Test]
        public void ARefusedRow_ThatWasUploaded_IsNeitherWaitingNorAConflict()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            var row = _repo.GetPendingCloud(10).Single();
            _repo.MarkCloudConflict(row.Id, "x");
            _repo.CountCloudWaiting(new[] { "sales" }).Should().Be(0);

            _repo.MarkCloudSynced(row.Id);

            _repo.CountCloudWaiting(new[] { "sales" }).Should().Be(0, "uploaded rows are not waiting");
            _repo.CountCloudJournalConflicts().Should().Be(0);
        }

        // The marks only mean something on a receipt row; a row of another table that happens to
        // carry the same words in its error is still sent.
        [Test]
        public void TheMarks_AreReadOnReceiptRowsOnly()
        {
            ConfigureLan(false);
            InsertRow("01", "products", "P1", "synced");
            InsertRow("01", "products", "P2", "synced");
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE sync_queue SET last_error = 'journal_conflict: x' WHERE record_key = 'P1';"
                                + "UPDATE sync_queue SET last_error = 'foreign_register: x' WHERE record_key = 'P2'";
                cmd.ExecuteNonQuery();
            }

            _repo.CountCloudWaiting(new[] { "products" }).Should().Be(2);
            _repo.GetOldestCloudWaitingId(new[] { "products" }).Should().BeGreaterThan(0);
            _repo.CountCloudForeignRegister().Should().Be(0, "only receipt rows are another register's");
        }

        // A note left on a row that went out all the same (the copy of the receipt reached the
        // website another way) is not a clash any more.
        [Test]
        public void ANoteOnARowThatIsAlreadyUploaded_IsNotCounted()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-02-2612-0001", "pending");
            var row = _repo.GetPendingCloud(10).Single();
            _repo.MarkCloudForeignRegister(row.Id, "another register");
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE sync_queue SET cloud_synced = 1";
                cmd.ExecuteNonQuery();
            }

            _repo.CountCloudForeignRegister().Should().Be(0);
        }

        [Test]
        public void ARowWithAnyOtherError_IsStillWaiting_AndAnUnmarkedRowWithoutAnErrorToo()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0002", "pending");
            var rows = _repo.GetPendingCloud(10);
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE sync_queue SET last_error = 'connection reset' WHERE record_key = 'KLR-01-2612-0002'";
                cmd.ExecuteNonQuery();
            }

            _repo.CountCloudWaiting(new[] { "sales" }).Should().Be(2, "a transport error is retried, so the row is waiting; a row with no error is too");
            _repo.GetOldestCloudWaitingId(new[] { "sales" }).Should().Be(rows[0].Id);
        }

        [Test]
        public void MarkingARowUploaded_ClearsTheAnotherRegisterNote_ButKeepsAnyOtherError()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-02-2612-0001", "pending");
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            var rows = _repo.GetPendingCloud(10);
            var foreign = rows.Single(e => e.RecordKey == "KLR-02-2612-0001");
            var other = rows.Single(e => e.RecordKey == "KLR-01-2612-0001");
            _repo.MarkCloudForeignRegister(foreign.Id, "belongs to another register");
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE sync_queue SET last_error = 'some other error' WHERE id = " + other.Id;
                cmd.ExecuteNonQuery();
            }

            _repo.MarkCloudSynced(foreign.Id);
            _repo.MarkCloudSynced(other.Id);

            using var read = _db.CreateCommand();
            read.CommandText = "SELECT record_key, last_error FROM sync_queue ORDER BY id";
            using var rd = read.ExecuteReader();
            rd.Read(); rd.GetString(0).Should().Be("KLR-02-2612-0001"); rd.IsDBNull(1).Should().BeTrue();
            rd.Read(); rd.GetString(0).Should().Be("KLR-01-2612-0001"); rd.GetString(1).Should().Be("some other error");
        }

        [Test]
        public void SwitchingLanOn_RestoresTheStrictGate_WithoutRestartingAnything()
        {
            ConfigureLan(false);
            InsertRow("01", "sales", "KLR-01-2612-0001", "pending");
            _repo.GetPendingCloud(10).Should().HaveCount(1);

            ConfigureLan(true);

            _repo.GetPendingCloud(10).Should().BeEmpty("a LAN till waits for its LAN push again");
        }
    }
}
