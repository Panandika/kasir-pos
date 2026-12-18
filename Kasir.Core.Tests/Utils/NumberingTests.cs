using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Tests.TestHelpers;
using Kasir.Utils;

namespace Kasir.Tests.Utils
{
    // Receipt numbers are KLR-{register}-{YYMM}-{SEQ:04d}; SEQ is the register's running
    // counter (it does not restart each month). Restore self-heal and the cloud reconcile
    // read the highest SEQ back out of existing journal numbers.
    [TestFixture]
    public class NumberingTests
    {
        [TestCase("KLR-01-2610-0042", "01", true, 42)]
        [TestCase("KLR-01-2611-0043", "01", true, 43)]
        [TestCase("KLR-01-2610-12345", "01", true, 12345)]
        [TestCase("KLR-99-2610-0007", "99", true, 7)]
        [TestCase("KLR-02-2610-0042", "01", false, 0)]
        [TestCase("KLR-011-2610-0042", "01", false, 0)]
        [TestCase("KLR-01-2610-", "01", false, 0)]
        [TestCase("KLR-01-2610-0042x", "01", false, 0)]
        [TestCase("KLR-01-26100-0042", "01", false, 0)]
        [TestCase("klr-01-2610-0042", "01", false, 0)]
        [TestCase("KLR-01-2610-9999999999", "01", false, 0)]
        [TestCase("GHIST-SALE-0001", "01", false, 0)]
        [TestCase("BPB-01-2610-0042", "01", false, 0)]
        [TestCase("", "01", false, 0)]
        [TestCase(null, "01", false, 0)]
        public void TryParseReceiptSequence(string journalNo, string registerId, bool expectedOk, int expectedSeq)
        {
            Numbering.TryParseReceiptSequence(journalNo, registerId, out int seq).Should().Be(expectedOk);
            seq.Should().Be(expectedSeq);
        }

        [TestCase("KLR-01-2610-0042", true)]
        [TestCase("KLR-02-2610-0042", true)]
        [TestCase("KLR-99-2610-12345", true)]
        [TestCase("GHIST-SALE-0001", false)]
        [TestCase("GHIST-20260101", false)]
        [TestCase("GSMRY-0001", false)]
        [TestCase("BPB-01-2610-0042", false)]
        [TestCase("klr-01-2610-0042", false)]
        [TestCase("KLR-01-2610-0042x", false)]
        [TestCase("KLR-1234-2610-0042", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void IsReceiptNumber_IsTrueForATillSaleOfAnyRegisterOnly(string journalNo, bool expected)
        {
            Numbering.IsReceiptNumber(journalNo).Should().Be(expected);
        }

        [TestCase("01", true)]
        [TestCase("99", true)]
        [TestCase("7", true)]
        [TestCase("", false)]
        [TestCase(null, false)]
        [TestCase("0x", false)]
        [TestCase("01-", false)]
        [TestCase("1234", false)]
        [TestCase("0*", false)]
        public void IsRegisterNumber_AcceptsDigitsOnly(string registerId, bool expected)
        {
            Numbering.IsRegisterNumber(registerId).Should().Be(expected);
        }

        [Test]
        public void ReceiptParsing_MatchesWhatTheCounterIssues()
        {
            using (var db = TestDb.Create())
            {
                DbConnection.SeedDefaultData(db); // seeds the production counter format
                var repo = new CounterRepository(db);
                repo.GetNext("KLR", "01");
                string issued = repo.GetNext("KLR", "01");

                Numbering.TryParseReceiptSequence(issued, "01", out int seq).Should().BeTrue(issued);
                seq.Should().Be(2);
            }
        }

        [Test]
        public void ReceiptRegexPattern_IsTheOneSharedPostgresAndDotNetPattern()
        {
            Numbering.ReceiptRegexPattern("01").Should().Be(@"^KLR-01-[0-9]{4}-[0-9]{1,9}$");
        }
    }
}
