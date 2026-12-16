using System;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Tests.TestHelpers;

namespace Kasir.Tests.Data
{
    // Step 0 safety: POS stock_movements ids live in [2^32, 5,000,000,000). The cloud holds
    // legacy 32-bit row-hash ids below 2^32 and dashboard-originated ids from 5e9 up. Inside
    // the POS band every register owns a 7,000,000-id sub-range (PosIdRange) so registers 01
    // and 99 never issue the same id (the cloud key is the id alone). The next id is
    // max(local max inside the register's range, the range base, cloud floor in range) + 1
    // and never passes the top of the range.
    [TestFixture]
    public class StockMovementIdBandTests
    {
        private const long PosBase = 4_294_967_295L;
        private const long Step = 7_000_000L;
        private SqliteConnection _db;
        private StockMovementRepository _repo;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _repo = new StockMovementRepository(_db);
            SetRegister("01"); // the embedded schema does not seed config register_id
        }

        [TearDown]
        public void TearDown() { _db.Close(); _db.Dispose(); }

        private static long Lo(int register) => PosBase + register * Step;
        private static long Hi(int register) => Lo(register) + Step;

        private static StockMovement Sale(string journal) => new StockMovement
        {
            ProductCode = "P001", JournalNo = journal, MovementType = "SALE",
            DocDate = "2026-10-09", PeriodCode = "202610", QtyOut = 100, LocationCode = "T"
        };

        private void SeedLocalId(long id) =>
            _repo.InsertWithId(Sale("SEED-" + id), id, "2026-10-09 09:00:00");

        private void SetFloor(long value) =>
            new ConfigRepository(_db).Set(StockMovementRepository.PosIdFloorKey, value.ToString());

        private void SetRegister(string id) => new ConfigRepository(_db).Set("register_id", id);

        [Test]
        public void Ranges_AreSevenMillionIdsPerRegister_AndStayBelowTheDashboardFloor()
        {
            StockMovementRepository.PosIdBase.Should().Be(PosBase);

            PosIdRange.TryForRegister("00", out long lo0, out long hi0).Should().BeTrue();
            (lo0, hi0).Should().Be((4_294_967_295L, 4_301_967_295L));
            PosIdRange.TryForRegister("01", out long lo1, out long hi1).Should().BeTrue();
            (lo1, hi1).Should().Be((4_301_967_295L, 4_308_967_295L));
            PosIdRange.TryForRegister("99", out long lo99, out long hi99).Should().BeTrue();
            (lo99, hi99).Should().Be((4_987_967_295L, 4_994_967_295L));
            hi99.Should().BeLessThan(StockMovementRepository.DashboardIdFloor);
            PosIdRange.UnregisteredLo.Should().Be(hi99);
            PosIdRange.UnregisteredHi.Should().Be(4_999_999_999L);
        }

        [TestCase("")]
        [TestCase(null)]
        [TestCase("abc")]
        [TestCase("100")]
        [TestCase("-1")]
        [TestCase("1 ")]
        [TestCase("KLR-01")]
        public void TryForRegister_RejectsAnythingThatIsNotARegisterNumber(string id)
        {
            PosIdRange.TryForRegister(id, out _, out _).Should().BeFalse();
        }

        [Test]
        public void EveryRegisterRange_IsDisjointFromTheNext()
        {
            for (int r = 0; r < 99; r++)
                Hi(r).Should().Be(Lo(r + 1));
        }

        [Test]
        public void FirstId_OfRegister01_IsJustAboveItsBase()
        {
            _repo.Insert(Sale("A")).Should().Be(Lo(1) + 1);
        }

        [Test]
        public void NextId_FollowsTheLocalMaxInTheRegistersRange()
        {
            SeedLocalId(Lo(1) + 4_000L);

            _repo.Insert(Sale("A")).Should().Be(Lo(1) + 4_001L);
            _repo.Insert(Sale("B")).Should().Be(Lo(1) + 4_002L);
        }

        [Test]
        public void NextId_IgnoresLegacyRowsBelowTheBase()
        {
            SeedLocalId(340_000L);          // an old register that numbered from 1
            SeedLocalId(4_290_000_000L);    // a legacy 32-bit hash id

            _repo.Insert(Sale("A")).Should().Be(Lo(1) + 1);
        }

        [Test]
        public void NextId_IgnoresOtherRegistersRanges_EvenWhenTheyHoldHigherIds()
        {
            // A till restored from a snapshot carries other registers' rows.
            SeedLocalId(Lo(2) + 50L);
            SeedLocalId(Lo(99) + 70L);
            SeedLocalId(Lo(0) + 10L);

            _repo.Insert(Sale("A")).Should().Be(Lo(1) + 1);
        }

        [Test]
        public void TwoRegisters_NeverIssueTheSameId()
        {
            var ids = new System.Collections.Generic.HashSet<long>();
            foreach (var reg in new[] { "01", "99", "01", "99" })
            {
                SetRegister(reg);
                ids.Add(_repo.Insert(Sale("J-" + ids.Count))).Should().BeTrue();
            }
            ids.Should().HaveCount(4);
        }

        [Test]
        public void Register99_UsesTheTopRange()
        {
            SetRegister("99");

            _repo.Insert(Sale("A")).Should().Be(Lo(99) + 1);
            (Lo(99) + 1).Should().BeLessThan(StockMovementRepository.DashboardIdFloor);
        }

        [Test]
        public void NextId_RespectsTheCloudFloor_WhenInsideTheRangeAndAboveTheLocalMax()
        {
            SeedLocalId(Lo(1) + 100L);
            SetFloor(Lo(1) + 5_000L);

            _repo.Insert(Sale("A")).Should().Be(Lo(1) + 5_001L);
        }

        [Test]
        public void NextId_IgnoresACloudFloorOutsideTheRegistersRange()
        {
            SeedLocalId(Lo(1) + 100L);

            SetFloor(1_000L);
            _repo.Insert(Sale("A")).Should().Be(Lo(1) + 101L);

            SetFloor(Lo(2) + 9L); // left over from when this till was another register
            _repo.Insert(Sale("B")).Should().Be(Lo(1) + 102L);
        }

        [Test]
        public void NextId_IgnoresDashboardRangeRows()
        {
            SeedLocalId(Lo(1) + 100L);
            SeedLocalId(StockMovementRepository.DashboardIdFloor + 5);

            _repo.Insert(Sale("A")).Should().Be(Lo(1) + 101L);
        }

        [Test]
        public void NextId_LastValidId_IsTheTopOfTheRange()
        {
            SeedLocalId(Hi(1) - 1);

            _repo.Insert(Sale("A")).Should().Be(Hi(1));
        }

        [Test]
        public void NextId_WhenTheRangeIsExhausted_FailsLoudly_AndWritesNothing_NeverSpillingOver()
        {
            SeedLocalId(Hi(1));
            long before = SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM stock_movements");

            Action act = () => _repo.Insert(Sale("A"));

            act.Should().Throw<InvalidOperationException>().WithMessage("*range exhausted*" + Hi(1) + "*");
            SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM stock_movements").Should().Be(before);
        }

        [Test]
        public void Register99_WhenTheRangeIsExhausted_StopsBeforeTheDashboardRange()
        {
            SetRegister("99");
            SeedLocalId(Hi(99));

            Action act = () => _repo.Insert(Sale("A"));

            act.Should().Throw<InvalidOperationException>();
            Hi(99).Should().BeLessThan(StockMovementRepository.DashboardIdFloor);
        }

        [Test]
        public void NextId_WhenTheCloudFloorExhaustsTheRange_FailsLoudly()
        {
            SetFloor(Hi(1));

            Action act = () => _repo.Insert(Sale("A"));

            act.Should().Throw<InvalidOperationException>();
        }

        [TestCase("abc")]
        [TestCase("100")]
        [TestCase("")]
        public void AnInvalidRegisterId_StillSells_FromTheUnregisteredBand_NeverFromAValidRegistersRange(string id)
        {
            SetRegister(id);

            long first = _repo.Insert(Sale("A"));
            long second = _repo.Insert(Sale("B"));

            first.Should().Be(PosIdRange.UnregisteredLo + 1);
            second.Should().Be(PosIdRange.UnregisteredLo + 2);
            second.Should().BeLessThan(StockMovementRepository.DashboardIdFloor);
        }

        [Test]
        public void ARegisterIdThatIsMissing_MeansRegister01_LikeTheRestOfTheApp_NotTheUnregisteredBand()
        {
            // A trigger forbids deleting config register_id; a bare schema never had one.
            // Everywhere else the app reads it as `Get("register_id") ?? "01"` (receipt numbers
            // are KLR-01-...), so the stock ids must be register 01's too.
            using var bare = TestDb.Create();
            var repo = new StockMovementRepository(bare);

            repo.Insert(Sale("A")).Should().Be(Lo(1) + 1);
            repo.Insert(Sale("B")).Should().Be(Lo(1) + 2);
        }

        [Test]
        public void InsertWithId_InTheDashboardRange_IsNotSubjectToTheRangeCheck()
        {
            SetFloor(Hi(1));

            _repo.InsertWithId(Sale("OPN-DB"), StockMovementRepository.DashboardIdFloor, "2026-10-09 09:00:00")
                .Should().Be(StockMovementRepository.DashboardIdFloor);
        }
    }
}
