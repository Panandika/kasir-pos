using FluentAssertions;
using NUnit.Framework;
using Kasir.Hardware;

namespace Kasir.Tests.Hardware
{
    [TestFixture]
    public class PrintTimingTests
    {
        [Test]
        public void TransmitMs_IsElevenBitsPerByteOverTheBaudRate()
        {
            // 960 bytes * 11 bits = 10560 bits; at 9600 baud that is 1100 ms.
            PrintTiming.TransmitMs(960, 9600).Should().Be(1100);
        }

        [TestCase(0, 9600)]
        [TestCase(-5, 9600)]
        [TestCase(100, 0)]
        [TestCase(100, -1)]
        public void TransmitMs_NothingToSendOrNoSpeed_IsZero(int bytes, int baud)
        {
            PrintTiming.TransmitMs(bytes, baud).Should().Be(0);
        }

        [Test]
        public void WriteTimeout_ShortJobsGetTheFloor_LongJobsGrow_AndItIsBounded()
        {
            PrintTiming.WriteTimeoutMs(50, 9600).Should().Be(PrintTiming.MinWriteTimeoutMs);
            PrintTiming.WriteTimeoutMs(9000, 9600).Should().BeGreaterThan(10000);
            PrintTiming.WriteTimeoutMs(int.MaxValue, 1200).Should().Be(PrintTiming.MaxWriteTimeoutMs);
        }

        [Test]
        public void WriteTimeout_FasterLinkNeedsLess()
        {
            PrintTiming.WriteTimeoutMs(20000, 115200).Should().BeLessThan(PrintTiming.WriteTimeoutMs(20000, 9600));
        }

        [Test]
        public void StatusReplyTimeout_StartsAtHalfASecond_GrowsWithData_AndIsBounded()
        {
            PrintTiming.StatusReplyTimeoutMs(0, 9600).Should().Be(PrintTiming.BaseStatusReplyMs);
            PrintTiming.StatusReplyTimeoutMs(6000, 9600).Should().BeGreaterThan(5000);
            PrintTiming.StatusReplyTimeoutMs(int.MaxValue, 1200).Should().Be(PrintTiming.MaxStatusReplyMs);
        }

        [Test]
        public void JobBound_CoversAWriteTheDrainAndEveryStatusQuestion_AndIsBounded()
        {
            int bytes = 3000;
            int bound = PrintTiming.JobBoundMs(bytes, 9600);

            bound.Should().BeGreaterThan(2 * PrintTiming.WriteTimeoutMs(bytes, 9600)
                + 3 * PrintTiming.StatusReplyTimeoutMs(bytes, 9600));
            PrintTiming.JobBoundMs(1, 9600).Should().BeGreaterOrEqualTo(PrintTiming.MinJobBoundMs);
            int worst = PrintTiming.JobBoundMs(int.MaxValue, 1200);
            worst.Should().BeLessOrEqualTo(PrintTiming.MaxJobBoundMs);
            worst.Should().BeGreaterThan(100000, "the largest job still gets a long but finite allowance");
        }
    }
}
