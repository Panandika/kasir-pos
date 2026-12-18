using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Kasir.Models;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Push
{
    // With cloud_upload_enabled and cloud_push_dashboard_movements on: refused stock lines and
    // shifts are resolved (asked again, then re-keyed), website-request movements go up in their
    // own pass, and a hand-changed register id cannot hide the new register's rows behind the
    // old watermark. What the switches off / half on leave alone is in CloudUploadSwitchTests.
    [TestFixture]
    public class ConflictResolutionTests
    {
        private SqliteConnection _db;
        private InMemoryMirrorSink _sink;
        private WatermarkPusher _pusher;
        private ConfigRepository _config;
        private ListLogger _log;
        private long _lo01;
        private long _hi01;

        private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<WatermarkPusher>
        {
            public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Lines { get; } =
                new List<(Microsoft.Extensions.Logging.LogLevel, string)>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Lines.Add((logLevel, formatter(state, exception)));
        }

        private const string SmKey = WatermarkPusher.StockMovementsWatermarkKey;
        private const string DashKey = WatermarkPusher.StockMovementsDashboardWatermarkKey;
        private const string ShKey = WatermarkPusher.ShiftsWatermarkKey;
        private const long Floor = StockMovementRepository.DashboardIdFloor;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _sink = new InMemoryMirrorSink();
            _log = new ListLogger();
            _pusher = new WatermarkPusher(_db, _sink, _log);
            _config = new ConfigRepository(_db);
            _config.Set("register_id", "01");
            _config.Set("cloud_upload_enabled", "true");
            _config.Set("cloud_push_dashboard_movements", "true");
            PosIdRange.TryForRegister("01", out _lo01, out _hi01);
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        // ---------- local rows ----------

        private void InsertMovement(long id, int qtyIn = 0, int qtyOut = 100, string journal = null,
            string product = "P001", string type = "SALE", int archived = 0)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                @"INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code,
                    location_code, qty_in, qty_out, val_in, val_out, cost_price, is_archived, changed_at, created_at)
                  VALUES (@id, @p, @j, @t, '2026-12-16', '202612', 'T', @qi, @qo, 0, 0, 0, @a, '2026-12-16 15:00:00', '2026-12-16 15:00:00')";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@p", product);
            cmd.Parameters.AddWithValue("@j", journal ?? "KLR-01-2612-" + (id % 10000).ToString("0000"));
            cmd.Parameters.AddWithValue("@t", type);
            cmd.Parameters.AddWithValue("@qi", qtyIn);
            cmd.Parameters.AddWithValue("@qo", qtyOut);
            cmd.Parameters.AddWithValue("@a", archived);
            cmd.ExecuteNonQuery();
        }

        private void InsertShift(long id, string status, string openedAt = "2026-12-16 07:00:00", string closedAt = null)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                @"INSERT INTO shifts (id, register_id, shift_number, cashier_id, opened_at, closed_at, opening_cash, status)
                  VALUES (@id, '01', @n, 1, @o, @c, 50000000, @s)";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@n", id.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@o", openedAt);
            cmd.Parameters.AddWithValue("@c", (object)closedAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@s", status);
            cmd.ExecuteNonQuery();
        }

        private void CloseShift(long id)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE shifts SET status = 'C', closed_at = '2026-12-16 21:00:00', closing_cash = 90000000 WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        private List<long> LocalMovementIds() => Ids("SELECT id FROM stock_movements ORDER BY id");
        private List<long> LocalShiftIds() => Ids("SELECT id FROM shifts ORDER BY id");

        private List<long> Ids(string sql)
        {
            var ids = new List<long>();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) ids.Add(rd.GetInt64(0));
            return ids;
        }

        private long Wm(string key) => long.Parse(_config.Get(key) ?? "0", CultureInfo.InvariantCulture);

        // ---------- cloud rows ----------

        private Dictionary<string, IDictionary<string, object>> CloudMovements => _sink.Table("stock_movements");

        private void CloudHasMovement(long id, string journal, long qtyOut = 100, string product = "P001",
            string type = "SALE", string docDate = "2026-12-16")
        {
            CloudMovements[id.ToString(CultureInfo.InvariantCulture)] = new Dictionary<string, object>
            {
                ["id"] = id, ["journal_no"] = journal, ["product_code"] = product, ["movement_type"] = type,
                ["doc_date"] = docDate, ["qty_in"] = 0L, ["qty_out"] = qtyOut
            };
        }

        // A shift of ANOTHER till/history under (register 01, id): different opened_at.
        private void CloudHasShift(long id, string openedAt = "2026-09-01 07:00:00")
        {
            _sink.Table("shifts")[id + "|01"] = new Dictionary<string, object>
            {
                ["id"] = id, ["register_id"] = "01", ["shift_number"] = "1", ["cashier_id"] = 1,
                ["opened_at"] = openedAt, ["closing_cash"] = 111L, ["status"] = "C"
            };
        }

        private Task<PushResult> PushMain() => _pusher.PushTableAsync("stock_movements", SmKey, 100, CancellationToken.None);
        private Task<PushResult> PushDash() => _pusher.PushTableAsync("stock_movements", DashKey, 100, CancellationToken.None);
        private Task<PushResult> PushShifts() => _pusher.PushTableAsync("shifts", ShKey, 100, CancellationToken.None);
        private Task<WatermarkPusher.ConflictResolution> Resolve() => _pusher.ResolveConflictsAsync(CancellationToken.None);

        // ======================= stock lines =======================

        [Test]
        public async Task ARefusedLine_IsAskedAgain_AndReKeyedIntoTheOwnRange_WhenTheCloudStillHoldsADifferentMovement()
        {
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER"); // the cloud's own, different row
            InsertMovement(40, journal: "KLR-01-2612-0001");
            var first = await PushMain();
            first.Conflicts.Should().Equal(40L);
            _config.Get(WatermarkPusher.ConflictsKey).Should().Be("40");

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(1);
            resolution.Failed.Should().BeFalse();
            LocalMovementIds().Should().Equal(_lo01 + 1);
            _config.Get(WatermarkPusher.ConflictsKey).Should().BeEmpty("the id left the list in the same transaction");
            CloudMovements["40"]["journal_no"].Should().Be("KLR-01-2612-9999", "the cloud's row is untouched");
            CloudMovements.Should().HaveCount(1, "the re-keyed line is sent by the next pass, not by the resolver");

            var next = await PushMain();

            next.Pushed.Should().Be(1, "the new id is above the watermark: the normal pass reads it");
            next.Conflicts.Should().BeEmpty();
            CloudMovements.Keys.Should().BeEquivalentTo(new[] { "40", (_lo01 + 1).ToString(CultureInfo.InvariantCulture) });
            CloudMovements[(_lo01 + 1).ToString(CultureInfo.InvariantCulture)]["journal_no"].Should().Be("KLR-01-2612-0001");
        }

        [Test]
        public async Task ASecondAsk_ForTheSameMovement_IsAccepted_NothingIsReKeyed()
        {
            InsertMovement(40, journal: "KLR-01-2612-0007");
            (await PushMain()).Pushed.Should().Be(1); // the cloud now holds exactly this movement
            // An earlier build recorded id 40 as refused (the cloud then held another row); the list outlived that.
            _config.Set(WatermarkPusher.ConflictsKey, "40");

            var resolution = await Resolve();

            resolution.Accepted.Should().Be(1);
            resolution.Rekeyed.Should().Be(0);
            LocalMovementIds().Should().Equal(40L);
            _config.Get(WatermarkPusher.ConflictsKey).Should().BeEmpty();
            CloudMovements.Should().HaveCount(1);
        }

        [Test]
        public async Task WhenTheCloudCannotBeAsked_NothingIsChanged_AndTheNextTickAsksAgain()
        {
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(40);
            await PushMain();
            _sink.FailNext = true; // the link drops: no identity proof

            var failed = await Resolve();

            failed.Failed.Should().BeTrue();
            failed.Rekeyed.Should().Be(0);
            LocalMovementIds().Should().Equal(40L); // never re-keyed without a proof
            _config.Get(WatermarkPusher.ConflictsKey).Should().Be("40");

            var again = await Resolve();

            again.Rekeyed.Should().Be(1);
            LocalMovementIds().Should().Equal(_lo01 + 1);
        }

        [Test]
        public async Task ConflictsAlreadyInTheList_AtStart_ArePickedUp()
        {
            // As left by the build before this one: a list in config, no push needed first.
            CloudHasMovement(41, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(41);
            _config.Set(WatermarkPusher.ConflictsKey, "41");

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(1);
            _config.Get(WatermarkPusher.ConflictsKey).Should().BeEmpty();
        }

        [Test]
        public async Task SeveralRefusedLines_GetDistinctAscendingNewIds_AboveWhatTheRangeAlreadyHolds()
        {
            InsertMovement(_lo01 + 10, journal: "KLR-01-2612-0100"); // already in the own range
            foreach (long id in new long[] { 40, 41, 42 })
            {
                CloudHasMovement(id, "KLR-01-2612-9" + id, product: "OTHER");
                InsertMovement(id, journal: "KLR-01-2612-0" + id);
            }
            await PushMain();

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(3);
            LocalMovementIds().Should().Equal(_lo01 + 10, _lo01 + 11, _lo01 + 12, _lo01 + 13);
        }

        [Test]
        public async Task TheNextSale_ContinuesAboveTheReKeyedLine_NoIdIsIssuedTwice()
        {
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(40);
            await PushMain();
            await Resolve();

            long next = new StockMovementRepository(_db).Insert(new StockMovement
            {
                ProductCode = "P001", JournalNo = "KLR-01-2612-0050", MovementType = "SALE", DocDate = "2026-12-16",
                PeriodCode = "202612", QtyOut = 100
            });

            next.Should().Be(_lo01 + 2);
        }

        [Test]
        public async Task LegacyAndArchivedRows_AreNotReKeyed_TheyStayInTheList()
        {
            CloudHasMovement(40, "GHIST-X", product: "OTHER");
            InsertMovement(40, journal: "GHIST-20260101", archived: 1);
            CloudHasMovement(41, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(41, journal: "GSMRY-0001");
            await PushMain();

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(0);
            resolution.Waiting.Should().Be(2, "reported through the existing list, never moved");
            LocalMovementIds().Should().Equal(40L, 41L);
            _config.Get(WatermarkPusher.ConflictsKey).Should().Be("40,41");
        }

        [Test]
        public async Task WhileTheRegisterIdIsInvalid_NothingIsReKeyed()
        {
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(40);
            await PushMain();
            _config.Set("register_id", "ABC");

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(0);
            resolution.Waiting.Should().Be(1);
            LocalMovementIds().Should().Equal(40L);
        }

        [Test]
        public async Task AnIdThatNoLongerExistsLocally_LeavesTheList()
        {
            _config.Set(WatermarkPusher.ConflictsKey, "77");

            var resolution = await Resolve();

            resolution.Waiting.Should().Be(0);
            _config.Get(WatermarkPusher.ConflictsKey).Should().BeEmpty();
        }

        [Test]
        public async Task ThePathologicalCase_IsCapped_AndReportedThroughTheConflictList()
        {
            _config.Set(WatermarkPusher.StockRekeysKey, WatermarkPusher.MaxStockRekeys.ToString(CultureInfo.InvariantCulture));
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(40);
            await PushMain();

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(0, "the till has used all its re-keys");
            resolution.Waiting.Should().Be(1);
            _config.Get(WatermarkPusher.ConflictsKey).Should().Be("40");
            LocalMovementIds().Should().Equal(40L);
        }

        [Test]
        public async Task OnePassLooksAtMostMaxRekeysPerTickLines_TheRestWaitForTheNextTick()
        {
            int n = WatermarkPusher.MaxRekeysPerTick + 5;
            for (int i = 0; i < n; i++)
            {
                long id = 1000 + i;
                CloudHasMovement(id, "KLR-01-2612-9" + id, product: "OTHER");
                InsertMovement(id, journal: "KLR-01-2612-" + id);
            }
            await PushMain();

            var first = await Resolve();
            var second = await Resolve();

            first.Rekeyed.Should().Be(WatermarkPusher.MaxRekeysPerTick);
            first.Waiting.Should().Be(5);
            second.Rekeyed.Should().Be(5);
            second.Waiting.Should().Be(0);
            _config.Get(WatermarkPusher.ConflictsKey).Should().BeEmpty();
        }

        // ---- crash safety ----

        [Test]
        public async Task CrashAfterTheLocalReKey_BeforeAnySend_TheLineIsSentOnce_UnderTheNewId()
        {
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(40, journal: "KLR-01-2612-0001");
            await PushMain();
            await Resolve();
            // The till dies here and restarts: a brand new pusher over the same database.
            var restarted = new WatermarkPusher(_db, _sink, null);

            var r = await restarted.PushTableAsync("stock_movements", SmKey, 100, CancellationToken.None);
            var again = await restarted.PushTableAsync("stock_movements", SmKey, 100, CancellationToken.None);

            r.Pushed.Should().Be(1);
            again.Read.Should().Be(0);
            CloudMovements.Values.Count(m => (string)m["journal_no"] == "KLR-01-2612-0001").Should().Be(1, "no duplicate cloud row");
        }

        [Test]
        public async Task CrashAfterTheCloudCommit_BeforeTheWatermarkWrite_TheResendChangesNothing()
        {
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(40, journal: "KLR-01-2612-0001");
            await PushMain();
            await Resolve();
            await PushMain();
            long newId = _lo01 + 1;
            // The cloud has the row but the till never recorded it: the watermark is back below it.
            _config.Set(SmKey, "40");

            var r = await PushMain();

            r.Conflicts.Should().BeEmpty("the same movement under the same new id matches");
            CloudMovements.Values.Count(m => (string)m["journal_no"] == "KLR-01-2612-0001").Should().Be(1);
            CloudMovements[newId.ToString(CultureInfo.InvariantCulture)]["id"].Should().Be(newId);
            LocalMovementIds().Should().Equal(newId);
        }

        // ======================= website-request range =======================

        [Test]
        public async Task WebsiteRequestMovements_GoUpInTheirOwnPass_FromTheStartOfTheRange()
        {
            InsertMovement(7);
            InsertMovement(Floor, type: "OPNAME", journal: "OPNAME:s1:P001", qtyIn: 300, qtyOut: 0);
            InsertMovement(Floor + 1, type: "PURCHASE", journal: "PURCHASE:r1", qtyIn: 500, qtyOut: 0);

            var main = await PushMain();
            var dash = await PushDash();

            main.Pushed.Should().Be(1, "the main pass never reads the reserved range");
            dash.Pushed.Should().Be(2);
            CloudMovements.Keys.Should().BeEquivalentTo(new[] { "7", Floor.ToString(CultureInfo.InvariantCulture), (Floor + 1).ToString(CultureInfo.InvariantCulture) });
            Wm(DashKey).Should().Be(Floor + 1, "its own watermark");
            Wm(SmKey).Should().Be(7, "the main watermark does not enter the reserved range");
            (await PushDash()).Read.Should().Be(0, "caught up");
        }

        [Test]
        public async Task WebsiteRequestMovements_ARowAddedLater_IsPickedUpByTheNextPass()
        {
            InsertMovement(Floor, type: "PURCHASE", journal: "PURCHASE:r1", qtyIn: 500, qtyOut: 0);
            await PushDash();

            InsertMovement(Floor + 2, type: "RETURN_OUT", journal: "RETURN:r2", qtyIn: 0, qtyOut: 200);
            var dash = await PushDash();

            dash.Pushed.Should().Be(1);
            CloudMovements.Should().ContainKey((Floor + 2).ToString(CultureInfo.InvariantCulture));
        }

        [Test]
        public async Task WebsiteRequestMovements_NeverOverwriteADifferentCloudRow_TheyAreRecordedInTheirOwnList()
        {
            CloudHasMovement(Floor, "PURCHASE:other", product: "OTHER", type: "PURCHASE");
            InsertMovement(Floor, type: "PURCHASE", journal: "PURCHASE:r1", qtyIn: 500, qtyOut: 0);

            var dash = await PushDash();

            dash.Conflicts.Should().Equal(Floor);
            CloudMovements[Floor.ToString(CultureInfo.InvariantCulture)]["journal_no"].Should().Be("PURCHASE:other");
            _config.Get(WatermarkPusher.DashboardConflictsKey).Should().Be(Floor.ToString(CultureInfo.InvariantCulture));
            _config.Get(WatermarkPusher.ConflictsKey).Should().BeNullOrEmpty("the main list is not shared with this range");
        }

        [Test]
        public async Task ARefusedWebsiteRequestMovement_IsReKeyedWithinTheRange_WithNextMovementIdSemantics()
        {
            CloudHasMovement(Floor, "PURCHASE:other", product: "OTHER", type: "PURCHASE");
            InsertMovement(Floor, type: "PURCHASE", journal: "PURCHASE:r1", qtyIn: 500, qtyOut: 0);
            InsertMovement(Floor + 5, type: "PURCHASE", journal: "PURCHASE:r5", qtyIn: 100, qtyOut: 0);
            _config.Set(PosRequestApplier.MovementIdSeqKey, (Floor + 6).ToString(CultureInfo.InvariantCulture));
            await PushDash();

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(1);
            LocalMovementIds().Should().Equal(Floor + 5, Floor + 6); // the stored sequence, never at or below a used id
            _config.Get(PosRequestApplier.MovementIdSeqKey).Should().Be((Floor + 7).ToString(CultureInfo.InvariantCulture));
            _config.Get(WatermarkPusher.DashboardConflictsKey).Should().BeEmpty();

            var dash = await PushDash();

            dash.Pushed.Should().Be(1);
            CloudMovements[(Floor + 6).ToString(CultureInfo.InvariantCulture)]["journal_no"].Should().Be("PURCHASE:r1");
            CloudMovements[Floor.ToString(CultureInfo.InvariantCulture)]["journal_no"].Should().Be("PURCHASE:other");
        }

        // ======================= shifts =======================

        [Test]
        public async Task RestoredTillThatOpenedShift1BeforeItsFirstReconcile_EndsWithThatShiftInTheCloudUnderANewId()
        {
            CloudHasShift(1); // the cloud's own shift 1 of register 01
            InsertShift(1, "O"); // the restored till restarted its ids and opened "shift 1"
            var pushed = await PushShifts();
            pushed.Conflicts.Should().Equal(1L);
            _config.Set(Kasir.Data.Repositories.ShiftRepository.IdFloorKey, "1"); // the reconcile that came after

            var whileOpen = await Resolve();

            whileOpen.Rekeyed.Should().Be(0, "an open shift keeps its id: the screen closes it by that id");
            whileOpen.Waiting.Should().Be(1);
            LocalShiftIds().Should().Equal(1L);

            CloseShift(1);
            var closed = await Resolve();

            closed.Rekeyed.Should().Be(1);
            LocalShiftIds().Should().Equal(2L);
            _config.Get(WatermarkPusher.ShiftConflictsKey).Should().BeEmpty();

            var next = await PushShifts();

            next.Pushed.Should().Be(1, "the new id is above the shift watermark");
            _sink.Table("shifts").Keys.Should().BeEquivalentTo(new[] { "1|01", "2|01" });
            _sink.Table("shifts")["2|01"]["status"].Should().Be("C");
            _sink.Table("shifts")["2|01"]["opened_at"].Should().NotBe("2026-09-01 07:00:00");
            _sink.Table("shifts")["1|01"]["opened_at"].Should().Be("2026-09-01 07:00:00");
            _sink.Table("shifts")["1|01"]["closing_cash"].Should().Be(111L);
        }

        [Test]
        public async Task AShiftTheCloudAcceptsOnASecondAsk_IsTheSameShift_NotReKeyed()
        {
            InsertShift(1, "C", closedAt: "2026-12-16 21:00:00");
            (await PushShifts()).Pushed.Should().Be(1);
            _config.Set(WatermarkPusher.ShiftConflictsKey, "1"); // left over from a time the cloud held another shift 1

            var resolution = await Resolve();

            resolution.Accepted.Should().Be(1);
            resolution.Rekeyed.Should().Be(0);
            LocalShiftIds().Should().Equal(1L);
            _config.Get(WatermarkPusher.ShiftConflictsKey).Should().BeEmpty();
        }

        [Test]
        public async Task ShiftsWhenTheCloudCannotBeAsked_NothingIsChanged()
        {
            CloudHasShift(1);
            InsertShift(1, "C", closedAt: "2026-12-16 21:00:00");
            await PushShifts();
            _sink.FailNext = true;

            var failed = await Resolve();

            failed.Failed.Should().BeTrue();
            LocalShiftIds().Should().Equal(1L);
            _config.Get(WatermarkPusher.ShiftConflictsKey).Should().Be("1");
        }

        [Test]
        public async Task TheShiftReKeyCap_LeavesTheRestInTheList()
        {
            _config.Set(WatermarkPusher.ShiftRekeysKey, WatermarkPusher.MaxShiftRekeys.ToString(CultureInfo.InvariantCulture));
            CloudHasShift(1);
            InsertShift(1, "C", closedAt: "2026-12-16 21:00:00");
            await PushShifts();

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(0);
            resolution.Waiting.Should().Be(1);
            LocalShiftIds().Should().Equal(1L);
        }

        // ======================= register id changed by hand =======================

        [Test]
        public async Task RegisterIdChangedByHand_TheOldWatermarkDoesNotHideTheNewRegistersRows()
        {
            _config.Set("register_id", "02");
            PosIdRange.TryForRegister("02", out long lo02, out _);
            InsertMovement(lo02 + 1, journal: "KLR-02-2612-0001");
            await PushMain();
            Wm(SmKey).Should().Be(lo02 + 1);

            // Someone edits register_id to 01 by hand; register 01's range lies BELOW the watermark.
            _config.Set("register_id", "01");
            InsertMovement(_lo01 + 5, journal: "KLR-01-2612-0005");

            var r = await PushMain();

            r.Pushed.Should().Be(1);
            CloudMovements.Should().ContainKey((_lo01 + 5).ToString(CultureInfo.InvariantCulture));
            Wm(SmKey).Should().Be(_lo01 + 5, "the watermark was pulled back to the new range, then moved on");
        }

        [Test]
        public async Task RegisterIdUnchanged_TheWatermarkIsNeverMovedBack()
        {
            InsertMovement(_lo01 + 1);
            InsertMovement(_lo01 + 2);
            await PushMain();
            await PushMain();

            var again = await PushMain();

            again.Read.Should().Be(0);
            Wm(SmKey).Should().Be(_lo01 + 2);
        }

        [Test]
        public async Task AnExistingTill_FirstPushAfterTheUpgrade_AdoptsTheRegisterWithoutMovingTheWatermark()
        {
            // A till that pushed before this build: a watermark, nothing remembered about its register.
            InsertMovement(_lo01 + 1);
            InsertMovement(_lo01 + 2);
            _config.Set(SmKey, (_lo01 + 1).ToString(CultureInfo.InvariantCulture));

            var r = await PushMain();

            r.Pushed.Should().Be(1, "only the row above the watermark");
            CloudMovements.Keys.Should().BeEquivalentTo(new[] { (_lo01 + 2).ToString(CultureInfo.InvariantCulture) });
            _config.Get(WatermarkPusher.StockWatermarkRegisterKey).Should().Be("01");
        }

        [Test]
        public async Task AnInvalidRegisterId_DoesNotChangeWhatIsRemembered()
        {
            InsertMovement(_lo01 + 1);
            await PushMain();
            _config.Set("register_id", "ABC");

            await PushMain();

            _config.Get(WatermarkPusher.StockWatermarkRegisterKey).Should().Be("01");
            Wm(SmKey).Should().Be(_lo01 + 1);
        }

        [Test]
        public async Task ARegisterChange_IsNamedInOneLoudWarning_OnceNotOnEveryPass()
        {
            _config.Set("register_id", "02");
            PosIdRange.TryForRegister("02", out long lo02, out _);
            InsertMovement(lo02 + 1, journal: "KLR-02-2612-0001");
            await PushMain();
            _config.Set("register_id", "01");

            await PushMain();
            await PushMain();
            await PushMain();

            var warnings = _log.Lines.Where(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && l.Message.Contains("register_id was changed from 02 to 01")).ToList();
            warnings.Should().ContainSingle();
            warnings[0].Message.Should().Contain("re-pair").And.Contain("Stock lines").And.Contain("NOT uploaded any more")
                .And.Contain("sales").And.Contain("unsent count stays above zero");
        }

        // ======================= another process got there first =======================

        [Test]
        public async Task AStockLineMovedByAnotherProcessDuringTheProof_IsLeftAlone_NoRekeyIsCountedOrClaimed()
        {
            CloudHasMovement(40, "KLR-01-2612-9999", product: "OTHER");
            InsertMovement(40, journal: "KLR-01-2612-0001");
            await PushMain();
            // While the cloud is being asked, the other uploader re-keys the same line first.
            _sink.OnUpsertMatching = () =>
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "UPDATE stock_movements SET id = @n WHERE id = 40";
                cmd.Parameters.AddWithValue("@n", _lo01 + 77);
                cmd.ExecuteNonQuery();
            };

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(0);
            _config.Get(WatermarkPusher.StockRekeysKey).Should().BeNull("this process moved nothing: no counter bump");
            LocalMovementIds().Should().Equal(_lo01 + 77); // the other process's id stands
            _log.Lines.Should().NotContain(l => l.Message.Contains("re-keyed to"));
            _log.Lines.Should().Contain(l => l.Message.Contains("moved by another process"));

            _sink.OnUpsertMatching = null;
            var next = await Resolve();
            _config.Get(WatermarkPusher.ConflictsKey).Should().BeEmpty("the id is gone locally, so it leaves the list");
            next.Rekeyed.Should().Be(0);
        }

        [Test]
        public async Task AShiftMovedByAnotherProcessDuringTheProof_IsLeftAlone_NoRekeyIsCountedOrClaimed()
        {
            CloudHasShift(3);
            InsertShift(3, "C", closedAt: "2026-12-16 20:00:00");
            await PushShifts();
            _config.Get(WatermarkPusher.ShiftConflictsKey).Should().Be("3");
            _sink.OnUpsertMatching = () =>
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "UPDATE shifts SET id = 90 WHERE id = 3";
                cmd.ExecuteNonQuery();
            };

            var resolution = await Resolve();

            resolution.Rekeyed.Should().Be(0);
            _config.Get(WatermarkPusher.ShiftRekeysKey).Should().BeNull();
            LocalShiftIds().Should().Equal(90L);
            _log.Lines.Should().NotContain(l => l.Message.Contains("re-keyed to"));
        }
    }
}
