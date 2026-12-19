using System;
using System.Linq;
using FluentAssertions;
using Kasir.Hardware;
using Kasir.Tests.TestHelpers.Fakes;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    // The two status read-back methods against a fake port: what each reply means, that a
    // print is confirmed only by a complete answer, and that asking never waits long.
    // Which method works on the real cable is decided at the store.
    [TestFixture]
    public class EscPosStatusTests
    {
        private const int Timeout = SerialRawPrinter.StatusReplyTimeoutMs;

        // ── Request and reply bytes ───────────────────────────────────

        [TestCase(1, new byte[] { 0x10, 0x04, 0x01 })]
        [TestCase(2, new byte[] { 0x10, 0x04, 0x02 })]
        [TestCase(4, new byte[] { 0x10, 0x04, 0x04 })]
        public void Request_IsDleEotN(int n, byte[] expected)
        {
            EscPosStatus.Request(n).Should().Equal(expected);
        }

        [TestCase(0x12, true)]
        [TestCase(0x16, true)]
        [TestCase(0x1E, true)]
        [TestCase(0x72, true)]
        [TestCase(0x00, false)]
        [TestCase(0xFF, false)]
        [TestCase(0x92, false)]   // bit 7 must be 0
        [TestCase(0x13, false)]   // bit 0 must be 0
        [TestCase(0x02, false)]   // bit 4 must be 1
        [TestCase(0x10, false)]   // bit 1 must be 1
        [TestCase(-1, false)]
        public void IsStatusByte_ChecksTheFixedBits(int reply, bool expected)
        {
            EscPosStatus.IsStatusByte(reply).Should().Be(expected);
        }

        // ── Method 1 (DLE EOT) ────────────────────────────────────────

        [Test]
        public void DleEot_NoAnswer_IsNoAnswer_AfterOneShortRead()
        {
            var link = new FakeSerialPortLink();

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.NoAnswer);
            reading.Method.Should().Be(PrinterStatusMethod.DleEot);
            link.StatusRequests.Should().Equal(1);
            link.ReadTimeouts.Should().Equal(Timeout);
        }

        // n=2 bit 6 (0x40) says an error occurred. A printer that says so is not ready, even
        // when it still claims to be on-line: a print confirmed over it would be a lie.
        [Test]
        public void DleEot_ErrorBitInTheOfflineCause_IsNotReady_EvenWhenOnline()
        {
            var link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Online }, { 2, FakeSerialPortLink.CauseError }, { 4, FakeSerialPortLink.PaperPresent } }
            };

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.NotReady);
            reading.Problem.Should().Be(PrintFailure.Other);
            reading.Text.Should().Contain("kesalahan");
        }

        [Test]
        public void DleEot_ErrorBitWithTheCoverOpen_StillSaysCoverOpen()
        {
            var link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Offline }, { 2, FakeSerialPortLink.CauseCoverOpen | 0x40 }, { 4, FakeSerialPortLink.PaperPresent } }
            };

            EscPosStatus.ReadDleEot(link, Timeout).Problem.Should().Be(PrintFailure.CoverOpen);
        }

        [Test]
        public void DleEot_ErrorBit_MakesTheReceiptASentWithProblem_NotConfirmed()
        {
            var link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Online }, { 2, FakeSerialPortLink.CauseError }, { 4, FakeSerialPortLink.PaperPresent } }
            };
            var factory = new FakeSerialPortLinkFactory { Link = link };

            var outcome = new SerialRawPrinter("COM1", 9600, 2, PrinterStatusMethod.DleEot, factory, false)
                .SendAndConfirm(new byte[] { 0x41 });

            outcome.Kind.Should().Be(PrintResultKind.SentWithProblem);
        }

        [TestCase(0x00)]
        [TestCase(0xFF)]
        [TestCase(0x41)]
        public void DleEot_GarbageAnswer_IsGarbage_NeverReady(int garbage)
        {
            var link = new FakeSerialPortLink { Replies = { { 1, garbage } } };

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.Garbage);
            reading.Text.Should().Contain(EscPosStatus.Hex(garbage));
        }

        [Test]
        public void DleEot_AllThreeAnswersClean_IsReady_AndAsksAllThree()
        {
            var link = FakeSerialPortLink.HealthyPrinter();

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.Ready);
            reading.PaperNearEnd.Should().BeFalse();
            link.StatusRequests.Should().Equal(1, 2, 4);
        }

        // A print is confirmed only by a valid answer to every question.
        [TestCase(-1)]      // no answer
        [TestCase(0x00)]    // garbage
        [TestCase(0xFF)]
        [TestCase(0x13)]    // XOFF
        public void DleEot_PaperSensorSilentOrGarbage_IsNeverReady(int paperReply)
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            if (paperReply < 0) link.Replies.Remove(4); else link.Replies[4] = paperReply;

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.Partial);
            reading.Kind.Should().NotBe(PrinterReadingKind.Ready);
        }

        [TestCase(-1)]
        [TestCase(0x00)]
        [TestCase(0x13)]
        public void DleEot_OfflineCauseSilentOrGarbage_IsNeverReady(int causeReply)
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            if (causeReply < 0) link.Replies.Remove(2); else link.Replies[2] = causeReply;

            EscPosStatus.ReadDleEot(link, Timeout).Kind.Should().Be(PrinterReadingKind.Partial);
        }

        [Test]
        public void DleEot_OnlyTheFirstAnswerCame_IsPartial_WithTheMissingPartNamed()
        {
            var link = new FakeSerialPortLink { Replies = { { 1, FakeSerialPortLink.Online } } };

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.Partial);
            reading.Text.Should().Contain("penutup").And.Contain("sensor kertas");
        }

        [Test]
        public void DleEot_AProblemTheCableDidReport_IsNotHiddenByAMissingAnswer()
        {
            var paperEnd = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Online }, { 4, FakeSerialPortLink.PaperEnd } }
            };
            var coverOpen = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Online }, { 2, FakeSerialPortLink.CauseCoverOpen } }
            };

            EscPosStatus.ReadDleEot(paperEnd, Timeout).Problem.Should().Be(PrintFailure.PaperOut);
            EscPosStatus.ReadDleEot(coverOpen, Timeout).Problem.Should().Be(PrintFailure.CoverOpen);
        }

        [Test]
        public void DleEot_OfflineBit_WithCoverOpenCause_IsCoverOpen()
        {
            var link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Offline }, { 2, FakeSerialPortLink.CauseCoverOpen } }
            };

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.NotReady);
            reading.Problem.Should().Be(PrintFailure.CoverOpen);
        }

        [Test]
        public void DleEot_OfflineBit_WithPaperEndCause_IsPaperOut()
        {
            var link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Offline }, { 2, FakeSerialPortLink.CausePaperEnd } }
            };

            EscPosStatus.ReadDleEot(link, Timeout).Problem.Should().Be(PrintFailure.PaperOut);
        }

        [Test]
        public void DleEot_OfflineBit_CauseUnreadable_IsPlainOffline()
        {
            var link = new FakeSerialPortLink { Replies = { { 1, FakeSerialPortLink.Offline } } };

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.NotReady);
            reading.Problem.Should().Be(PrintFailure.Offline);
        }

        [Test]
        public void DleEot_OnlineButPaperSensorSaysEnd_IsPaperOut()
        {
            var link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Online }, { 2, FakeSerialPortLink.CauseClear }, { 4, FakeSerialPortLink.PaperEnd } }
            };

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.NotReady);
            reading.Problem.Should().Be(PrintFailure.PaperOut);
        }

        [Test]
        public void DleEot_PaperNearEnd_IsStillReady_ButFlagged()
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.Replies[4] = FakeSerialPortLink.PaperNearEnd;

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            reading.Kind.Should().Be(PrinterReadingKind.Ready);
            reading.PaperNearEnd.Should().BeTrue();
        }

        [Test]
        public void DleEot_WaitsBeforeClearingTheInputBuffer_SoAnEchoIsNotTakenForAnAnswer()
        {
            // The line echoes a byte that looks like "on-line" while the till waits; no printer answers.
            var link = new FakeSerialPortLink();
            link.EchoOnPause.Add(0x12);

            var reading = EscPosStatus.ReadDleEot(link, Timeout);

            link.Events.Take(3).Should().Equal("pause", "discard", "write-status");
            link.Pauses.Should().Equal(EscPosStatus.SettleMs);
            EscPosStatus.SettleMs.Should().Be(20);
            reading.Kind.Should().Be(PrinterReadingKind.NoAnswer);
        }

        [Test]
        public void DleEot_EachQuestionClearsTheInputBufferFirst()
        {
            var link = FakeSerialPortLink.HealthyPrinter();

            EscPosStatus.ReadDleEot(link, Timeout);

            link.Events.Should().Equal("pause",
                "discard", "write-status", "read",
                "discard", "write-status", "read",
                "discard", "write-status", "read");
        }

        [Test]
        public void DleEot_NeverReadsLongerThanTheGivenTimeout_AndAsksAtMostThreeTimes()
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.Replies[1] = FakeSerialPortLink.Offline;

            EscPosStatus.ReadDleEot(link, 500);

            link.ReadTimeouts.Should().OnlyContain(t => t <= 500);
            link.ReadTimeouts.Count.Should().BeLessOrEqualTo(3);
        }

        [Test]
        public void DleEot_StatusRequestsAreWrittenWithAShortTimeout_NotTheDataTimeout()
        {
            var link = FakeSerialPortLink.HealthyPrinter();

            EscPosStatus.ReadDleEot(link, Timeout);

            link.WriteTimeouts.Should().OnlyContain(t => t <= 1000);
        }

        [Test]
        public void DleEot_RequestThatCannotBeWritten_CountsAsNoAnswer()
        {
            var link = new FakeSerialPortLink { WriteException = new TimeoutException() };

            EscPosStatus.ReadDleEot(link, Timeout).Kind.Should().Be(PrinterReadingKind.NoAnswer);
        }

        // ── Method 2 (DSR line) ───────────────────────────────────────

        [Test]
        public void Dsr_High_IsReady_AndSendsNothing()
        {
            var link = new FakeSerialPortLink { DsrHigh = true };

            var reading = EscPosStatus.ReadDsr(link, SerialRawPrinter.DsrWaitMs);

            reading.Kind.Should().Be(PrinterReadingKind.Ready);
            reading.Method.Should().Be(PrinterStatusMethod.Dsr);
            link.Written.Should().BeEmpty();
            link.DsrWaits.Should().Equal(SerialRawPrinter.DsrWaitMs);
        }

        [Test]
        public void Dsr_Low_IsNotReady()
        {
            var link = new FakeSerialPortLink { DsrHigh = false };

            var reading = EscPosStatus.ReadDsr(link, SerialRawPrinter.DsrWaitMs);

            reading.Kind.Should().Be(PrinterReadingKind.NotReady);
            reading.Problem.Should().Be(PrintFailure.Offline);
        }

        [TestCase(typeof(System.IO.IOException))]
        [TestCase(typeof(InvalidOperationException))]
        [TestCase(typeof(NotSupportedException))]
        public void Dsr_ALineThePortCannotReport_IsNoAnswer_NotAnException(Type exceptionType)
        {
            var link = new FakeSerialPortLink { DsrException = (Exception)Activator.CreateInstance(exceptionType) };

            var reading = EscPosStatus.ReadDsr(link, SerialRawPrinter.DsrWaitMs);

            reading.Kind.Should().Be(PrinterReadingKind.NoAnswer);
            reading.Method.Should().Be(PrinterStatusMethod.Dsr);
        }

        [Test]
        public void DsrWait_IsShort()
        {
            SerialRawPrinter.DsrWaitMs.Should().BeLessOrEqualTo(2000);
        }
    }
}
