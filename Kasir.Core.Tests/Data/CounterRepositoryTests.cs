using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Tests.TestHelpers;

namespace Kasir.Tests.Data
{
    [TestFixture]
    public class CounterRepositoryTests
    {
        private SqliteConnection _db;
        private CounterRepository _repo;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _repo = new CounterRepository(_db);
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        [Test]
        public void GetNext_FirstCall_Returns1()
        {
            string result = _repo.GetNext("KLR", "01");

            result.Should().Contain("KLR");
            result.Should().Contain("01");
            result.Should().Contain("0001");
        }

        [Test]
        public void NextValue_ReturnsTheRawSequence_PerPrefixAndRegister()
        {
            _repo.NextValue("QPC", "01").Should().Be(1);
            _repo.NextValue("QPC", "01").Should().Be(2);
            _repo.NextValue("QPC", "02").Should().Be(1);
            _repo.GetNext("QPC", "01").Should().EndWith("0003", "GetNext shares the same counter");
        }

        [Test]
        public void GetNext_SecondCall_Returns2()
        {
            _repo.GetNext("KLR", "01");
            string result = _repo.GetNext("KLR", "01");

            result.Should().Contain("0002");
        }

        [Test]
        public void GetNext_DifferentPrefixes_IndependentCounters()
        {
            string klr1 = _repo.GetNext("KLR", "01");
            string msk1 = _repo.GetNext("MSK", "01");
            string klr2 = _repo.GetNext("KLR", "01");

            klr1.Should().Contain("KLR").And.Contain("0001");
            msk1.Should().Contain("MSK").And.Contain("0001");
            klr2.Should().Contain("KLR").And.Contain("0002");
        }

        [Test]
        public void GetNext_DifferentRegisters_IndependentCounters()
        {
            string reg01 = _repo.GetNext("KLR", "01");
            string reg02 = _repo.GetNext("KLR", "02");

            reg01.Should().Contain("01").And.Contain("0001");
            reg02.Should().Contain("02").And.Contain("0001");
        }

        [Test]
        public void Reset_SetsCounterToZero()
        {
            _repo.GetNext("KLR", "01");
            _repo.GetNext("KLR", "01");
            _repo.Reset("KLR", "01");

            string result = _repo.GetNext("KLR", "01");
            result.Should().Contain("0001");
        }

        // F52: when GetNext runs inside a caller's transaction that later rolls back, the
        // counter increment must roll back too — otherwise a failed/crashed sale burns a
        // KLR number and leaves a gap. This proves the property SalesService.CompleteSale
        // relies on by allocating the journal number inside the sale transaction.
        [Test]
        public void GetNext_InRolledBackTransaction_DoesNotBurnNumber()
        {
            using (var txn = _db.BeginTransaction())
            {
                _repo.GetNext("KLR", "01").Should().Contain("0001"); // joins the ambient txn
                txn.Rollback();
            }

            // Counter is untouched after the rollback — the next allocation is still 0001.
            new CounterRepository(_db).GetNext("KLR", "01").Should().Contain("0001");
        }

        // F50: the custom-format path (FormatNumber) was untested. A seeded format string
        // with placeholders must render correctly, including a padded sequence.
        [Test]
        public void GetNext_CustomFormat_RendersPlaceholders()
        {
            SqlHelper.ExecuteNonQuery(_db,
                "INSERT INTO counters (prefix, register_id, current_value, format) VALUES ('INV', '03', 0, @fmt)",
                SqlHelper.Param("@fmt", "{prefix}/{REG}/{SEQ:05d}"));

            string first = _repo.GetNext("INV", "03");
            first.Should().Be("INV/03/00001");

            string second = _repo.GetNext("INV", "03");
            second.Should().Be("INV/03/00002");
        }

        [Test]
        public void GetNext_Sequential_NoDuplicates()
        {
            var numbers = new System.Collections.Generic.HashSet<string>();
            for (int i = 0; i < 100; i++)
            {
                string num = _repo.GetNext("TST", "01");
                numbers.Add(num).Should().BeTrue(
                    "document number {0} should be unique", num);
            }

            numbers.Count.Should().Be(100);
        }
    
        // Step 0 safety: a restored till (or one that learns the cloud already holds higher
        // receipt numbers) raises its counter so it never reissues a number. Only upward.
        [Test]
        public void RaiseTo_RaisesTheCounter_AndTheNextNumberIsOneAbove()
        {
            _repo.GetNext("KLR", "01"); // counter = 1

            _repo.RaiseTo("KLR", "01", 41).Should().BeTrue();

            _repo.GetNext("KLR", "01").Should().EndWith("-0042");
        }

        [Test]
        public void RaiseTo_NeverLowersTheCounter()
        {
            _repo.RaiseTo("KLR", "01", 50);

            _repo.RaiseTo("KLR", "01", 10).Should().BeFalse();
            _repo.RaiseTo("KLR", "01", 50).Should().BeFalse("equal is not a raise");

            _repo.NextValue("KLR", "01").Should().Be(51);
        }

        [Test]
        public void RaiseTo_CreatesTheCounterRowWhenMissing_PerRegister()
        {
            _repo.RaiseTo("KLR", "07", 5);

            _repo.NextValue("KLR", "07").Should().Be(6);
            _repo.NextValue("KLR", "08").Should().Be(1, "other registers are untouched");
        }
    }
}
