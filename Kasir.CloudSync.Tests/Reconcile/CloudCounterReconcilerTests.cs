using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Reconcile;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Reconcile
{
    // Step 0 safety: before any push, the worker raises this till's counters to what the
    // cloud already holds, so a restored (or re-commissioned) till never reissues a receipt
    // number, a stock-movement id or a dashboard-range id. Everything only moves upward.
    [TestFixture]
    public class CloudCounterReconcilerTests
    {
        private SqliteConnection _db;
        private FakeCloudCounterSource _source;
        private ConfigRepository _config;
        private DateTime _utcNow;

        private sealed class FixedClock : IClock
        {
            private readonly Func<DateTime> _utc;
            public FixedClock(Func<DateTime> utc) { _utc = utc; }
            public DateTime Now => _utc().AddHours(8);
            public DateTime UtcNow => _utc();
        }

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _config = new ConfigRepository(_db);
            _config.Set("register_id", "01");
            _source = new FakeCloudCounterSource();
            _utcNow = new DateTime(2026, 10, 9, 3, 0, 0, DateTimeKind.Utc); // 11:00 store time (UTC+8)
            StoreTimeZone.Configure(null); // default Asia/Makassar, UTC+08:00
        }

        [TearDown]
        public void TearDown() { _db.Close(); _db.Dispose(); }

        private CloudCounterReconciler Reconciler() =>
            new CloudCounterReconciler(_db, _source, NullLogger<CloudCounterReconciler>.Instance,
                new FixedClock(() => _utcNow));

        private long Counter(string prefix = "KLR", string reg = "01") =>
            SqlHelper.ExecuteScalar<long>(_db,
                "SELECT COALESCE((SELECT current_value FROM counters WHERE prefix = @p AND register_id = @r), 0)",
                SqlHelper.Param("@p", prefix), SqlHelper.Param("@r", reg));

        private static StockMovement Sale(string journal) => new StockMovement
        {
            ProductCode = "P001", JournalNo = journal, MovementType = "SALE",
            DocDate = "2026-10-09", PeriodCode = "202610", QtyOut = 100, LocationCode = "T"
        };

        // ---- receipt counter ----

        [Test]
        public async Task ReceiptCounter_IsRaisedToTheCloudMaximum_AndTheNextNumberIsOneAbove()
        {
            var counters = new CounterRepository(_db);
            counters.RaiseTo("KLR", "01", 5);
            _source.Values = new CloudCounters { MaxReceiptSequence = 40 };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            Counter().Should().Be(40);
            Numbering.TryParseReceiptSequence(counters.GetNext("KLR", "01"), "01", out int seq).Should().BeTrue();
            seq.Should().Be(41);
            _source.Calls.Should().Equal("01");
        }

        [Test]
        public async Task ReceiptCounter_IsNeverLowered()
        {
            new CounterRepository(_db).RaiseTo("KLR", "01", 100);
            _source.Values = new CloudCounters { MaxReceiptSequence = 40 };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            Counter().Should().Be(100);
        }

        // ---- stock movement ids (register 01 owns 4,301,967,296 .. 4,308,967,295) ----

        private const long Lo01 = 4_301_967_295L;
        private const long Hi01 = 4_308_967_295L;

        [Test]
        public async Task PosIdFloor_IsRaisedFromTheCloud_AndTheNextPosIdRespectsLocalMaxBaseAndFloor()
        {
            var repo = new StockMovementRepository(_db);
            repo.InsertWithId(Sale("SEED"), Lo01 + 100, "2026-10-09 09:00:00");
            _source.Values = new CloudCounters { MaxPosMovementId = Lo01 + 5_000 };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            _config.Get(StockMovementRepository.PosIdFloorKey).Should().Be((Lo01 + 5_000).ToString());
            repo.Insert(Sale("A")).Should().Be(Lo01 + 5_001, "the cloud floor beats the local max");
        }

        [Test]
        public async Task PosIdFloor_IsNeverLowered_AndALocalMaxAboveItStillWins()
        {
            _config.Set(StockMovementRepository.PosIdFloorKey, (Lo01 + 7_000).ToString());
            var repo = new StockMovementRepository(_db);
            repo.InsertWithId(Sale("SEED"), Lo01 + 9_000, "2026-10-09 09:00:00");
            _source.Values = new CloudCounters { MaxPosMovementId = Lo01 + 3_000 };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            _config.Get(StockMovementRepository.PosIdFloorKey).Should().Be((Lo01 + 7_000).ToString());
            repo.Insert(Sale("A")).Should().Be(Lo01 + 9_001);
        }

        [Test]
        public async Task PosIdFloor_ACloudValueOutsideThisRegistersRange_IsIgnored()
        {
            _source.Values = new CloudCounters { MaxPosMovementId = 1_234_567L }; // legacy hash id

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            _config.Get(StockMovementRepository.PosIdFloorKey).Should().BeNull();
            new StockMovementRepository(_db).Insert(Sale("A")).Should().Be(Lo01 + 1);
        }

        [Test]
        public async Task PosIdFloor_StoredForAnotherRange_IsReplacedNotKept()
        {
            // The till was re-paired from register 99 to 01: the old floor is above this
            // register's range, so a raise-only rule would have kept it and never stored
            // the cloud value that actually applies here.
            _config.Set(StockMovementRepository.PosIdFloorKey, "4990000000");
            _source.Values = new CloudCounters { MaxPosMovementId = Lo01 + 40 };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            _config.Get(StockMovementRepository.PosIdFloorKey).Should().Be((Lo01 + 40).ToString());
            new StockMovementRepository(_db).Insert(Sale("A")).Should().Be(Lo01 + 41);
        }

        [Test]
        public async Task PosIdFloor_ACloudValueAboveThisRegistersRange_IsIgnored()
        {
            // The source only reports this register's range; if it ever returned another
            // register's id the reconciler would still not store it.
            _source.Values = new CloudCounters { MaxPosMovementId = Hi01 + 123 };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            _config.Get(StockMovementRepository.PosIdFloorKey).Should().BeNull();
        }

        [Test]
        public async Task DashboardSequence_IsRaisedToTheCloudMaximumPlusOne_AndNeverLowered()
        {
            _source.Values = new CloudCounters { MaxDashboardMovementId = 5_000_000_300L };
            await Reconciler().ReconcileAsync(CancellationToken.None);
            _config.Get(PosRequestApplier.MovementIdSeqKey).Should().Be("5000000301");
            new PosRequestApplier(_db).NextMovementId().Should().Be(5_000_000_301L);

            _source.Values = new CloudCounters { MaxDashboardMovementId = 5_000_000_100L }; // cloud behind us
            await Reconciler().ReconcileAsync(CancellationToken.None);

            long seq = long.Parse(_config.Get(PosRequestApplier.MovementIdSeqKey));
            seq.Should().BeGreaterThanOrEqualTo(5_000_000_302L, "the sequence never moves down");
        }

        [Test]
        public async Task DashboardSequence_IsLeftAlone_WhenTheCloudHasNoDashboardRows()
        {
            _source.Values = new CloudCounters { MaxPosMovementId = 4_300_000_000L };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            _config.Get(PosRequestApplier.MovementIdSeqKey).Should().Be("5000000000", "the Schema.sql seed");
        }

        // ---- cutover -> cost engine flag ----

        [TestCase("2026-10-09", true)]   // store today
        [TestCase("2026-10-08", true)]   // past
        [TestCase("2026-10-10", false)]  // tomorrow
        [TestCase("2099-01-01", false)]  // the dashboard default: not cut over
        public async Task CostEngineFlag_IsSetOnlyWhenTheCutoverDateIsReached(string cutover, bool expected)
        {
            _source.Values = new CloudCounters { PosCutoverDate = cutover };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            _config.Get(InventoryService.CostEngineOwnsCostPriceKey).Should().Be(expected ? "true" : null);
        }

        [Test]
        public async Task CostEngineFlag_UsesTheStoreDate_NotTheUtcDate()
        {
            _utcNow = new DateTime(2026, 10, 9, 17, 0, 0, DateTimeKind.Utc); // 01:00 on 10-10 in WITA
            _source.Values = new CloudCounters { PosCutoverDate = "2026-10-10" };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            _config.Get(InventoryService.CostEngineOwnsCostPriceKey).Should().Be("true");
        }

        [Test]
        public async Task CostEngineFlag_IsNeverSetBackToFalse()
        {
            _config.Set(InventoryService.CostEngineOwnsCostPriceKey, "true");
            _source.Values = new CloudCounters { PosCutoverDate = "2099-01-01" };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            _config.Get(InventoryService.CostEngineOwnsCostPriceKey).Should().Be("true");
        }

        [TestCase("")]
        [TestCase("not a date")]
        [TestCase("2026-13-40")]
        [TestCase("09/10/2026")]
        public async Task CostEngineFlag_IgnoresAnUnreadableCutoverDate_WithoutFailingTheReconcile(string cutover)
        {
            _source.Values = new CloudCounters { PosCutoverDate = cutover, MaxReceiptSequence = 7 };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            _config.Get(InventoryService.CostEngineOwnsCostPriceKey).Should().BeNull();
            Counter().Should().Be(7, "the other counters are still raised");
        }

        [Test]
        public async Task WhenTheCutoverLookupFails_TheCountersAreStillReconciled_AndTheCostFlagIsLeftAlone()
        {
            _source.Values = new CloudCounters
            {
                MaxReceiptSequence = 12,
                MaxShiftId = 4,
                PosCutoverError = "permission denied for table store_settings",
                PosCutoverDate = "2026-01-01" // must not be used when the lookup failed
            };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            Counter().Should().Be(12);
            _config.Get(ShiftRepository.IdFloorKey).Should().Be("4");
            _config.Get(InventoryService.CostEngineOwnsCostPriceKey).Should().BeNull();
        }

        // ---- shifts ----

        [Test]
        public async Task ShiftFloor_IsRaisedToTheCloudMaximum_AndTheShiftPushWatermarkIsLeftAlone()
        {
            _config.Set(WatermarkPusher.ShiftsWatermarkKey, "2");
            _source.Values = new CloudCounters { MaxShiftId = 57 };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            _config.Get(ShiftRepository.IdFloorKey).Should().Be("57");
            _config.Get(WatermarkPusher.ShiftsWatermarkKey).Should().Be("2",
                "raising it would hide a shift opened before this reconcile instead of letting the guard refuse and record it");
            new ShiftRepository(_db).OpenShift(new Shift { ShiftNumber = "SHF-01-2610-0001", CashierId = 1, RegisterId = "01", OpenedAt = "2026-10-09 08:00:00", Status = "OPEN" })
                .Should().Be(58, "the restored till continues above the cloud's shifts");
        }

        [Test]
        public async Task ShiftFloor_IsNeverLowered()
        {
            _config.Set(ShiftRepository.IdFloorKey, "90");
            _source.Values = new CloudCounters { MaxShiftId = 57 };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            _config.Get(ShiftRepository.IdFloorKey).Should().Be("90");
        }

        [Test]
        public async Task NoCloudShifts_LeavesTheShiftSettingsAlone()
        {
            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            _config.Get(ShiftRepository.IdFloorKey).Should().BeNull();
            _config.Get(WatermarkPusher.ShiftsWatermarkKey).Should().Be("0", "the Schema.sql seed");
        }

        // ---- other document counters ----

        [Test]
        public async Task DocumentCounters_AreRaisedFromTheCloudPerPrefix_AndNeverLowered()
        {
            var counters = new CounterRepository(_db);
            counters.RaiseTo("BPB", "01", 90);
            _source.Values = new CloudCounters
            {
                MaxDocumentSequences = new Dictionary<string, long> { ["OPN"] = 14, ["BPB"] = 20, ["TRM"] = 3 }
            };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            Counter("OPN").Should().Be(14);
            Counter("TRM").Should().Be(3);
            Counter("BPB").Should().Be(90, "a local counter above the cloud is kept");
            Numbering.TryParseDocumentNumber(counters.GetNext("OPN", "01"), "01", out _, out int next).Should().BeTrue();
            next.Should().Be(15);
        }

        [Test]
        public async Task ReceiptCounter_TakesTheHigherOfCloudSalesAndCloudSaleLines()
        {
            _source.Values = new CloudCounters
            {
                MaxReceiptSequence = 40,
                MaxDocumentSequences = new Dictionary<string, long> { ["KLR"] = 52 }
            };

            await Reconciler().ReconcileAsync(CancellationToken.None);

            Counter().Should().Be(52);
        }

        [Test]
        public async Task ADocumentSequenceThatDoesNotFitTheCounter_FailsTheReconcile_AndChangesNothing()
        {
            _source.Values = new CloudCounters
            {
                MaxReceiptSequence = 7,
                MaxDocumentSequences = new Dictionary<string, long> { ["OPN"] = 3_000_000_000L }
            };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeFalse();

            Counter().Should().Be(0, "one transaction: nothing was applied");
        }

        // ---- failure ----

        [Test]
        public async Task WhenTheCloudCannotBeRead_ReturnsFalse_AndChangesNothing()
        {
            _source.Throw = true;
            _source.Values = new CloudCounters { MaxReceiptSequence = 99, MaxPosMovementId = 4_900_000_000L };

            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeFalse();

            Counter().Should().Be(0);
            _config.Get(StockMovementRepository.PosIdFloorKey).Should().BeNull();
        }

        [Test]
        public async Task AMissingRegisterId_MeansRegister01_LikeTheRestOfTheApp()
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE config SET value = NULL WHERE key = 'register_id'";
                cmd.ExecuteNonQuery();
            }
            _config.Get("register_id").Should().BeNull("precondition: the row has no value");
            _source.Values = new CloudCounters { MaxReceiptSequence = 12 };
            var reconciler = Reconciler();

            (await reconciler.ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            _source.Calls.Should().Equal("01");
            Counter().Should().Be(12);
            reconciler.LastError.Should().BeNull();
        }

        // Present but not a register number: permanent. (A missing id is register 01, see above.)
        [TestCase("")]
        [TestCase("0x")]
        [TestCase("100")]
        [TestCase("-1")]
        public async Task AnInvalidRegisterId_IsAPermanentError_AndNeverQueriesTheCloud(string registerId)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "UPDATE config SET value = @v WHERE key = 'register_id'";
                cmd.Parameters.AddWithValue("@v", registerId);
                cmd.ExecuteNonQuery();
            }
            var reconciler = Reconciler();

            (await reconciler.ReconcileAsync(CancellationToken.None)).Should().BeFalse();

            _source.Calls.Should().BeEmpty();
            reconciler.SucceededSinceStart.Should().BeFalse();
            reconciler.LastErrorIsPermanent.Should().BeTrue();
            reconciler.LastError.Should().Contain("register_id").And.Contain("permanent");
        }

        [Test]
        public async Task ATemporaryFailure_IsNotPermanent()
        {
            var reconciler = Reconciler();
            _source.Throw = true;

            (await reconciler.ReconcileAsync(CancellationToken.None)).Should().BeFalse();

            reconciler.LastErrorIsPermanent.Should().BeFalse();
            reconciler.LastError.Should().Contain("simulated Supabase outage");
        }

        // ---- status for the worker / the later heartbeat ----

        [Test]
        public async Task Status_NeverReconciledUntilOneAttemptSucceeds_AndLastErrorFollowsTheLatestAttempt()
        {
            var reconciler = Reconciler();
            reconciler.SucceededSinceStart.Should().BeFalse("nothing was attempted yet");
            reconciler.LastError.Should().BeNull();

            _source.Throw = true;
            await reconciler.ReconcileAsync(CancellationToken.None);
            reconciler.SucceededSinceStart.Should().BeFalse();
            reconciler.LastError.Should().NotBeNull();

            _source.Throw = false;
            await reconciler.ReconcileAsync(CancellationToken.None);
            reconciler.SucceededSinceStart.Should().BeTrue();
            reconciler.LastError.Should().BeNull("a success clears the error");

            _source.Throw = true;
            await reconciler.ReconcileAsync(CancellationToken.None);
            reconciler.SucceededSinceStart.Should().BeTrue("one success since start is remembered");
            reconciler.LastError.Should().NotBeNull();
        }

        // ---- which register the counters were reconciled for (N6) ----

        [Test]
        public async Task CoversCurrentRegister_OnlyWhileTheRegisterIdIsTheOneLastReconciled()
        {
            var reconciler = Reconciler();
            reconciler.CoversCurrentRegister.Should().BeFalse("nothing reconciled yet");
            reconciler.ReconciledRegisterId.Should().BeNull();

            await reconciler.ReconcileAsync(CancellationToken.None);
            reconciler.CoversCurrentRegister.Should().BeTrue();
            reconciler.ReconciledRegisterId.Should().Be("01");

            _config.Set("register_id", "02"); // re-paired under a running worker
            reconciler.CoversCurrentRegister.Should().BeFalse("the counters were raised for register 01, not 02");
            reconciler.SucceededSinceStart.Should().BeTrue("one reconcile did succeed since start; it was for another register");

            _source.Throw = true;
            await reconciler.ReconcileAsync(CancellationToken.None);
            reconciler.CoversCurrentRegister.Should().BeFalse("a failed attempt does not cover the new register");
            reconciler.ReconciledRegisterId.Should().Be("01");

            _source.Throw = false;
            await reconciler.ReconcileAsync(CancellationToken.None);
            reconciler.CoversCurrentRegister.Should().BeTrue();
            reconciler.ReconciledRegisterId.Should().Be("02");
            _source.Calls.Should().Equal("01", "02", "02"); // the failed attempt asked too
        }

        [Test]
        public async Task AnEmptyCloud_ChangesNothing_AndSucceeds()
        {
            (await Reconciler().ReconcileAsync(CancellationToken.None)).Should().BeTrue();

            Counter().Should().Be(0);
            _config.Get(StockMovementRepository.PosIdFloorKey).Should().BeNull();
            _config.Get(PosRequestApplier.MovementIdSeqKey).Should().Be("5000000000");
            _config.Get(InventoryService.CostEngineOwnsCostPriceKey).Should().BeNull();
            _config.Get(ShiftRepository.IdFloorKey).Should().BeNull();
        }

        [Test]
        public async Task Cancellation_IsNotSwallowed()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var source = new CancellingSource();
            var reconciler = new CloudCounterReconciler(_db, source, NullLogger<CloudCounterReconciler>.Instance);

            Func<Task> act = () => reconciler.ReconcileAsync(cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        private sealed class CancellingSource : ICloudCounterSource
        {
            public Task<CloudCounters> ReadAsync(string registerId, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new CloudCounters());
            }
        }
    }
}
