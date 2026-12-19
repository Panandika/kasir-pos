using System;
using System.IO;
using FluentAssertions;
using Kasir.Hardware;
using Kasir.Tests.TestHelpers.Fakes;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    // A print attempt ends as confirmed, sent-but-unconfirmed, or failed with a reason. Every
    // case is run against a fake port, so the outcome rules hold without the real printer.
    [TestFixture]
    public class SerialRawPrinterTests
    {
        private static readonly byte[] Receipt = { 0x1B, 0x40, 0x41, 0x0A };

        // isWindows is fixed so the port-error classification does not depend on the machine
        // running the tests.
        private static SerialRawPrinter Printer(FakeSerialPortLinkFactory factory, PrinterStatusMethod method,
            int stopBits = 2, bool isWindows = false) =>
            new SerialRawPrinter("COM1", 9600, stopBits, method, factory, isWindows);

        // ── Port settings ─────────────────────────────────────────────

        [Test]
        public void DefaultStopBits_AreTwo()
        {
            PrinterSettings.DefaultStopBits.Should().Be(2);
            new SerialRawPrinter("COM1", 9600).StopBits.Should().Be(2);
        }

        [Test]
        public void StopBits_AreHandedToThePort()
        {
            var factory = new FakeSerialPortLinkFactory();

            Printer(factory, PrinterStatusMethod.None, stopBits: 1).Send(Receipt);
            factory.StopBits.Should().Be(1);
            factory.Baud.Should().Be(9600);
            factory.Port.Should().Be("COM1");

            Printer(factory, PrinterStatusMethod.None, stopBits: 2).Send(Receipt);
            factory.StopBits.Should().Be(2);
        }

        [Test]
        public void StopBits_AnythingButOne_IsTwo()
        {
            new SerialRawPrinter("COM1", 9600, 7, PrinterStatusMethod.None, null).StopBits.Should().Be(2);
            new SerialRawPrinter("COM1", 9600, 0, PrinterStatusMethod.None, null).StopBits.Should().Be(2);
        }

        // ── Method none: never confirmed ──────────────────────────────

        [Test]
        public void None_WrittenOk_IsSentUnconfirmed_NeverConfirmed()
        {
            var factory = new FakeSerialPortLinkFactory();

            var outcome = Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
            outcome.Message.Should().Be("Struk terkirim, periksa kertas");
            factory.Link.PrintData.Should().Equal(Receipt);
            factory.Link.StatusRequests.Should().BeEmpty("method none sends no status request");
            factory.Link.DsrWaits.Should().BeEmpty();
        }

        [Test]
        public void None_EvenWithAHealthyPrinterBehindThePort_IsNotConfirmed()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt)
                .Kind.Should().NotBe(PrintResultKind.Confirmed);
        }

        [Test]
        public void None_DoesNotRaiseDtr()
        {
            var factory = new FakeSerialPortLinkFactory();

            Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt);

            factory.AssertDtr.Should().BeFalse("the print path stays as it was when no status method is chosen");
        }

        // ── Method 1 (DLE EOT) ────────────────────────────────────────

        [Test]
        public void DleEot_OnlineWithPaper_IsConfirmed()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Confirmed);
            outcome.Message.Should().Be("Struk diterima printer", "confirmed means received, not printed");
            outcome.Message.Should().NotContain("tercetak");
            factory.Link.PrintData.Should().Equal(Receipt);
            factory.Link.StatusRequests.Should().Equal(1, 2, 4);
            factory.AssertDtr.Should().BeTrue();
        }

        // A print is confirmed only when the printer answered every question.
        [Test]
        public void DleEot_PaperSensorDoesNotAnswer_IsSentUnconfirmed_NotConfirmed()
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.Replies.Remove(4);
            var factory = new FakeSerialPortLinkFactory { Link = link };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        [TestCase(2)]
        [TestCase(4)]
        public void DleEot_ALaterQuestionAnsweredWithGarbage_IsSentUnconfirmed(int n)
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.Replies[n] = 0xFF;
            var factory = new FakeSerialPortLinkFactory { Link = link };

            Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt)
                .Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        [Test]
        public void DleEot_PaperNearEnd_IsConfirmed_WithTheNoticeFlag()
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.Replies[4] = FakeSerialPortLink.PaperNearEnd;
            var factory = new FakeSerialPortLinkFactory { Link = link };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Confirmed);
            outcome.PaperNearEnd.Should().BeTrue();
            outcome.Message.Should().Contain("kertas hampir habis");
        }

        // The status is asked after the data has had a moment to settle, and the reply wait
        // grows with the amount of data (the cable may still be holding the tail of it).
        [Test]
        public void DleEot_StatusIsAskedAfterASettlePause_AndWaitsLongerForMoreData()
        {
            var small = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };
            var large = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            Printer(small, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);
            Printer(large, PrinterStatusMethod.DleEot).SendAndConfirm(new byte[6000]);

            small.Link.Events.Should().ContainInOrder("write", "drain", "pause", "discard", "write-status", "read");
            small.Link.ReadTimeouts[0].Should().Be(PrintTiming.StatusReplyTimeoutMs(Receipt.Length, 9600));
            large.Link.ReadTimeouts[0].Should().Be(PrintTiming.StatusReplyTimeoutMs(6000, 9600));
            large.Link.ReadTimeouts[0].Should().BeGreaterThan(small.Link.ReadTimeouts[0] + 5000);
        }

        [Test]
        public void DleEot_StatusIsReadAfterTheDataIsSent_OnTheSamePort()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            factory.Created.Should().Be(1);
            factory.Link.OpenCalls.Should().Be(1);
            factory.Link.Written[0].Should().Equal(Receipt);
        }

        [Test]
        public void DleEot_NoAnswer_IsSentUnconfirmed()
        {
            var factory = new FakeSerialPortLinkFactory { Link = new FakeSerialPortLink() };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        [Test]
        public void DleEot_GarbageAnswer_IsSentUnconfirmed()
        {
            var factory = new FakeSerialPortLinkFactory { Link = new FakeSerialPortLink { Replies = { { 1, 0xFF } } } };

            Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt)
                .Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        // The printer reports a problem AFTER the data was sent: it keeps the data, so the
        // receipt may come out once the problem is fixed. Never worded as "not printed".
        [Test]
        public void DleEot_OfflineBit_IsSentWithProblem_NotAFailure()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { Replies = { { 1, FakeSerialPortLink.Offline } } }
            };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentWithProblem);
            outcome.Failure.Should().Be(PrintFailure.Offline);
            outcome.IsFailure.Should().BeFalse();
            outcome.DataSent.Should().BeTrue();
            outcome.Message.Should().Be("Printer: offline \u2014 struk mungkin tercetak setelah diperbaiki");
        }

        [Test]
        public void DleEot_PaperOutBit_IsSentWithProblem_SayingTheReceiptMayStillPrint()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink
                {
                    Replies = { { 1, FakeSerialPortLink.Online }, { 2, FakeSerialPortLink.CauseClear }, { 4, FakeSerialPortLink.PaperEnd } }
                }
            };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentWithProblem);
            outcome.Failure.Should().Be(PrintFailure.PaperOut);
            outcome.Message.Should().Be("Printer: kertas habis \u2014 struk mungkin tercetak setelah diperbaiki");
            outcome.Message.Should().NotContain("TIDAK");
        }

        [Test]
        public void DleEot_CoverOpen_IsSentWithProblem()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink
                {
                    Replies = { { 1, FakeSerialPortLink.Offline }, { 2, FakeSerialPortLink.CauseCoverOpen } }
                }
            };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentWithProblem);
            outcome.Failure.Should().Be(PrintFailure.CoverOpen);
        }

        // ── Method 2 (DSR) ────────────────────────────────────────────

        [Test]
        public void Dsr_High_IsConfirmed_AndSendsNoStatusRequest()
        {
            var factory = new FakeSerialPortLinkFactory { Link = new FakeSerialPortLink { DsrHigh = true } };

            var outcome = Printer(factory, PrinterStatusMethod.Dsr).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Confirmed);
            factory.Link.StatusRequests.Should().BeEmpty();
            factory.Link.PrintData.Should().Equal(Receipt);
        }

        // A printer busy taking in a long receipt holds DSR low: at sale time that proves
        // nothing about a problem, so it is never a failure.
        [Test]
        public void Dsr_Low_IsSentUnconfirmed_NeverAFailure()
        {
            var factory = new FakeSerialPortLinkFactory { Link = new FakeSerialPortLink { DsrHigh = false } };

            var outcome = Printer(factory, PrinterStatusMethod.Dsr).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
            outcome.IsProblem.Should().BeFalse();
        }

        [Test]
        public void Dsr_ALineThePortCannotReport_IsSentUnconfirmed()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { DsrException = new IOException("modem status not supported") }
            };

            Printer(factory, PrinterStatusMethod.Dsr).SendAndConfirm(Receipt)
                .Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        // ── Failures before or while writing ──────────────────────────

        [Test]
        public void PortMissing_Fails_AndNothingIsConfirmed()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortMissingException() }
            };

            foreach (var method in new[] { PrinterStatusMethod.None, PrinterStatusMethod.DleEot, PrinterStatusMethod.Dsr })
            {
                var outcome = Printer(factory, method).SendAndConfirm(Receipt);
                outcome.Kind.Should().Be(PrintResultKind.Failed, method.ToString());
                outcome.Failure.Should().Be(PrintFailure.PortMissing, method.ToString());
            }
        }

        [Test]
        public void PortOpenFailsWithIoError_AndPortNotListed_IsPortMissing()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                PortIsListed = false,
                Link = new FakeSerialPortLink { OpenException = new IOException("The port 'COM9' does not exist.") }
            };

            Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt)
                .Failure.Should().Be(PrintFailure.PortMissing);
        }

        // macOS / Linux answer "access denied" for a port name that does not exist at all.
        [Test]
        public void AccessDenied_ForAPortTheSystemDoesNotList_IsPortMissing_NotBusy()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                PortIsListed = false,
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() }
            };

            Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt)
                .Failure.Should().Be(PrintFailure.PortMissing);
        }

        // Windows reports a missing port another way; "access denied" there always means a
        // program holds the port, even when the name is spelled so the system list misses it.
        [Test]
        public void OnWindows_AccessDenied_IsAlwaysPortBusy_EvenForAnUnlistedName()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                PortIsListed = false,
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() }
            };

            Printer(factory, PrinterStatusMethod.None, isWindows: true).SendAndConfirm(Receipt)
                .Failure.Should().Be(PrintFailure.PortBusy);
        }

        [TestCase(@"\\.\COM12", "COM12")]
        [TestCase("COM3 ", "COM3")]
        [TestCase("com4", "com4")]
        [TestCase("", "")]
        [TestCase(null, "")]
        public void PortNames_LongFormAndShortFormAreTheSamePort(string given, string expected)
        {
            SystemSerialPortLinkFactory.NormalizePortName(given).Should().Be(expected);
        }

        [Test]
        public void PortBusy_FailsWithPortBusy()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() }
            };

            var outcome = Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Failure.Should().Be(PrintFailure.PortBusy);
        }

        // The write and drain limit grows with the data and the speed instead of a fixed 10 s.
        [Test]
        public void DataWriteTimeout_GrowsWithTheLengthOfTheReceipt()
        {
            var shortJob = new FakeSerialPortLinkFactory();
            var longJob = new FakeSerialPortLinkFactory();

            Printer(shortJob, PrinterStatusMethod.None).Send(Receipt);
            Printer(longJob, PrinterStatusMethod.None).Send(new byte[9000]);

            shortJob.Link.WriteTimeouts[0].Should().Be(PrintTiming.WriteTimeoutMs(Receipt.Length, 9600));
            longJob.Link.WriteTimeouts[0].Should().Be(PrintTiming.WriteTimeoutMs(9000, 9600));
            longJob.Link.WriteTimeouts[0].Should().BeGreaterThan(10000, "9000 bytes need about 10 s on the wire at 9600 baud");
        }

        [Test]
        public void WriteTimeout_Exception_FailsWithWriteTimeout()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { WriteException = new TimeoutException("The write timed out.") }
            };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Failure.Should().Be(PrintFailure.WriteTimeout);
        }

        [Test]
        public void BytesNeverLeavePort_FailsWithWriteTimeout()
        {
            var factory = new FakeSerialPortLinkFactory { Link = new FakeSerialPortLink { DrainTimesOut = true } };

            var outcome = Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Failure.Should().Be(PrintFailure.WriteTimeout);
        }

        [Test]
        public void UnexpectedPortError_FailsAsOther_NeverThrows()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { WriteException = new InvalidOperationException("boom") }
            };

            var outcome = Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Failure.Should().Be(PrintFailure.Other);
            outcome.Detail.Should().Contain("boom");
        }

        [Test]
        public void EmptyPort_FailsAsNotConfigured()
        {
            var outcome = new SerialRawPrinter("", 9600, 2, PrinterStatusMethod.None, new FakeSerialPortLinkFactory())
                .SendAndConfirm(Receipt);

            outcome.Failure.Should().Be(PrintFailure.NotConfigured);
        }

        [Test]
        public void EmptyData_IsAFailure_NotASuccess()
        {
            var factory = new FakeSerialPortLinkFactory();

            Printer(factory, PrinterStatusMethod.None).SendAndConfirm(Array.Empty<byte>())
                .Kind.Should().Be(PrintResultKind.Failed);
            factory.Created.Should().Be(0);
        }

        [Test]
        public void PortIsClosedAfterEveryAttempt()
        {
            var ok = new FakeSerialPortLinkFactory();
            Printer(ok, PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);
            ok.Link.Disposed.Should().BeTrue();

            var failing = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { WriteException = new TimeoutException() }
            };
            Printer(failing, PrinterStatusMethod.None).SendAndConfirm(Receipt);
            failing.Link.Disposed.Should().BeTrue();
        }

        // ── Plain Send (cash drawer kick) ─────────────────────────────

        [Test]
        public void Send_WritesOnly_NoStatusRead_EvenWhenAMethodIsConfigured()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };
            var printer = Printer(factory, PrinterStatusMethod.DleEot);

            printer.Send(Receipt).Should().BeTrue();

            factory.Link.StatusRequests.Should().BeEmpty();
            printer.LastError.Should().BeNull();
        }

        [Test]
        public void Send_Failure_ReturnsFalseAndKeepsTheReasonInLastError()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() }
            };
            var printer = Printer(factory, PrinterStatusMethod.None);

            printer.Send(Receipt).Should().BeFalse();

            printer.LastError.Should().Contain("COM1");
        }

        // ── Probe (test screen) ───────────────────────────────────────

        [Test]
        public void Probe_RunsBothMethods_OnOnePort_SendingNoPrintData()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            var result = Printer(factory, PrinterStatusMethod.None).Probe();

            result.PortProblem.Should().BeNull();
            result.DleEot.Kind.Should().Be(PrinterReadingKind.Ready);
            result.Dsr.Kind.Should().Be(PrinterReadingKind.Ready);
            factory.Created.Should().Be(1);
            factory.Link.PrintData.Should().BeEmpty();
            factory.AssertDtr.Should().BeTrue();
        }

        [Test]
        public void Probe_PrinterThatOnlyAnswersOneWay_ShowsBothReadings()
        {
            var factory = new FakeSerialPortLinkFactory { Link = new FakeSerialPortLink { DsrHigh = true } };

            var result = Printer(factory, PrinterStatusMethod.None).Probe();

            result.DleEot.Kind.Should().Be(PrinterReadingKind.NoAnswer);
            result.Dsr.Kind.Should().Be(PrinterReadingKind.Ready);
        }

        [Test]
        public void Probe_PortMissing_ReportsThePortProblemInsteadOfReadings()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortMissingException() }
            };

            var result = Printer(factory, PrinterStatusMethod.None).Probe();

            result.PortProblem.Failure.Should().Be(PrintFailure.PortMissing);
            result.DleEot.Should().BeNull();
            result.Dsr.Should().BeNull();
        }

        [Test]
        public void Probe_DsrThatCannotBeRead_KeepsTheGoodDleEotReading()
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.DsrException = new IOException("modem status not supported");
            var factory = new FakeSerialPortLinkFactory { Link = link };

            var result = Printer(factory, PrinterStatusMethod.None).Probe();

            result.PortProblem.Should().BeNull();
            result.DleEot.Kind.Should().Be(PrinterReadingKind.Ready);
            result.Dsr.Kind.Should().Be(PrinterReadingKind.NoAnswer);
        }

        // ── SendOnly (cash drawer kick) ───────────────────────────────

        [Test]
        public void SendOnly_ReportsHowItWent_AndNeverReadsStatus()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            var outcome = Printer(factory, PrinterStatusMethod.DleEot).SendOnly(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
            factory.Link.StatusRequests.Should().BeEmpty();
        }

        [Test]
        public void SendOnly_PortMissing_SaysSo()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortMissingException() }
            };

            Printer(factory, PrinterStatusMethod.None).SendOnly(Receipt)
                .Failure.Should().Be(PrintFailure.PortMissing);
        }

        // ── IsReachable ───────────────────────────────────────────────

        [Test]
        public void IsReachable_FollowsTheListedPorts()
        {
            var factory = new FakeSerialPortLinkFactory { PortIsListed = true };
            var printer = Printer(factory, PrinterStatusMethod.None);
            printer.IsReachable().Should().BeTrue();

            factory.PortIsListed = false;
            printer.IsReachable().Should().BeFalse();
            printer.LastError.Should().Contain("tidak ditemukan");
        }
    }
}
