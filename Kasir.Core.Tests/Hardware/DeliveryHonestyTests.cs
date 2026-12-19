using System;
using System.IO;
using FluentAssertions;
using Kasir.Hardware;
using Kasir.Tests.TestHelpers.Fakes;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    // "Struk TIDAK tercetak" and "Laci tidak terbuka" are only said when it is certain that no
    // byte left for the printer. Once the first byte may have left (the write began), any
    // failure is "unknown": the receipt may be on paper and the drawer may have opened, and a
    // cashier who reprints on a wrong "TIDAK" hands out two receipts.
    [TestFixture]
    public class DeliveryHonestyTests
    {
        private static readonly byte[] Receipt = { 0x1B, 0x40, 0x41, 0x0A };

        private static SerialRawPrinter Printer(FakeSerialPortLinkFactory factory, PrinterStatusMethod method) =>
            new SerialRawPrinter("COM1", 9600, 2, method, factory, false);

        private static FakeSerialPortLinkFactory With(FakeSerialPortLink link, bool listed = true) =>
            new FakeSerialPortLinkFactory { Link = link, PortIsListed = listed };

        // ── The outcome itself ─────────────────────────────────────────

        [Test]
        public void AFailureIsDefinite_UnlessTheBytesMayHaveLeft()
        {
            var definite = PrintOutcome.Failed(PrintFailure.PortBusy, "busy");
            var unknown = PrintOutcome.Failed(PrintFailure.WriteTimeout, "slow", bytesMayHaveLeft: true);

            definite.IsOutcomeUnknown.Should().BeFalse();
            definite.Message.Should().Be("Struk TIDAK tercetak: port printer sedang dipakai");
            unknown.IsOutcomeUnknown.Should().BeTrue();
            unknown.Message.Should().Be("Struk mungkin tidak tercetak: printer tidak menerima data");
            unknown.IsFailure.Should().BeTrue("the cashier still has to look at it");
        }

        [Test]
        public void AJobGivenUpOn_IsAlwaysUnknown()
        {
            PrintOutcome.Failed(PrintFailure.NotResponding).IsOutcomeUnknown.Should().BeTrue();
        }

        [Test]
        public void TheUnknownFlag_SurvivesTheReceiptNumberBeingStamped()
        {
            var stamped = PrintOutcome.Failed(PrintFailure.Other, "x", bytesMayHaveLeft: true).ForReceipt("KLR-1");

            stamped.IsOutcomeUnknown.Should().BeTrue();
            stamped.Reference.Should().Be("KLR-1");
        }

        [Test]
        public void OnlyAFailureCanBeUnknown()
        {
            PrintOutcome.SentUnconfirmed().IsOutcomeUnknown.Should().BeFalse();
            PrintOutcome.Confirmed().IsOutcomeUnknown.Should().BeFalse();
            PrintOutcome.SentWithProblem(PrintFailure.PaperOut).IsOutcomeUnknown.Should().BeFalse();
        }

        // A job that was refused because an earlier one is stuck never started.
        [Test]
        public void AJobRefusedBecauseOfAStuckPrinter_IsDefinite()
        {
            var refused = PrintOutcome.Failed(PrintFailure.StillStuck).ForReceipt("KLR-1");

            refused.IsOutcomeUnknown.Should().BeFalse();
            refused.Message.Should().Be("Struk TIDAK tercetak: printer masih macet dari cetakan sebelumnya; jika tetap begitu, tutup dan buka lagi program");
            refused.DrawerProblem.Should().Be("Laci tidak terbuka: printer masih macet dari cetakan sebelumnya; jika tetap begitu, tutup dan buka lagi program");
        }

        [Test]
        public void TheDrawerLine_SaysMaybe_WhenItIsNotKnownWhetherTheKickWentOut()
        {
            PrintOutcome.Failed(PrintFailure.PortMissing).DrawerProblem
                .Should().Be("Laci tidak terbuka: port printer tidak ditemukan");
            PrintOutcome.Failed(PrintFailure.WriteTimeout, null, bytesMayHaveLeft: true).DrawerProblem
                .Should().Be("Laci mungkin tidak terbuka: printer tidak menerima data");
            PrintOutcome.Failed(PrintFailure.NotResponding).DrawerProblem
                .Should().Be("Laci mungkin tidak terbuka: printer tidak menjawab");
        }

        // ── Serial: before and after the first byte ───────────────────

        [TestCase("busy")]
        [TestCase("missing")]
        public void SerialOpenFails_NothingWasSent_SoItIsADefiniteFailure(string kind)
        {
            var link = new FakeSerialPortLink
            {
                OpenException = kind == "busy"
                    ? FakeSerialPortLinkFactory.PortBusyException()
                    : FakeSerialPortLinkFactory.PortMissingException()
            };

            var outcome = Printer(With(link), PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.IsOutcomeUnknown.Should().BeFalse();
            link.Written.Should().BeEmpty();
        }

        [Test]
        public void SerialWriteTimesOutPartWay_IsUnknown()
        {
            var link = new FakeSerialPortLink { WriteException = new TimeoutException("The write timed out.") };

            var outcome = Printer(With(link), PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Failure.Should().Be(PrintFailure.WriteTimeout);
            outcome.IsOutcomeUnknown.Should().BeTrue();
        }

        [Test]
        public void SerialCableUnpluggedDuringTheWrite_IsUnknown_AndStillSaysPortMissing()
        {
            var link = new FakeSerialPortLink { WriteException = new IOException("The device does not recognize the command.") };

            var outcome = Printer(With(link, listed: false), PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Failure.Should().Be(PrintFailure.PortMissing);
            outcome.IsOutcomeUnknown.Should().BeTrue("the first bytes were already on the wire");
        }

        [Test]
        public void SerialDrainTimesOut_IsUnknown()
        {
            var link = new FakeSerialPortLink { DrainTimesOut = true };

            var outcome = Printer(With(link), PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Failure.Should().Be(PrintFailure.WriteTimeout);
            outcome.IsOutcomeUnknown.Should().BeTrue();
        }

        [Test]
        public void SerialUnexpectedErrorDuringTheWrite_IsUnknown()
        {
            var link = new FakeSerialPortLink { WriteException = new InvalidOperationException("boom") };

            var outcome = Printer(With(link), PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Failure.Should().Be(PrintFailure.Other);
            outcome.IsOutcomeUnknown.Should().BeTrue();
        }

        [Test]
        public void SerialDrawerKickThatFailsPartWay_IsUnknown()
        {
            var link = new FakeSerialPortLink { WriteException = new TimeoutException() };

            var outcome = Printer(With(link), PrinterStatusMethod.None).SendOnly(EscPosCommands.KickDrawerPin0);

            outcome.IsOutcomeUnknown.Should().BeTrue();
            outcome.DrawerProblem.Should().StartWith("Laci mungkin tidak terbuka");
        }

        // ── Serial: an error only while closing, after a complete send ─

        [Test]
        public void ClosingFailsAfterACompleteSend_IsStillSent_NeverAFailure()
        {
            var link = new FakeSerialPortLink { DisposeException = new IOException("The port is gone.") };

            var outcome = Printer(With(link), PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
            outcome.DataSent.Should().BeTrue();
            outcome.Detail.Should().Contain("The port is gone.", "the closing error is kept for the log, not dropped");
        }

        // The drain timed out and then closing the port threw as well: the receipt is still
        // "maybe", and the reason stays the timeout, not whatever closing complained about.
        [Test]
        public void ADrainTimeout_FollowedByAnErrorWhileClosing_KeepsTheTimeoutAsTheReason()
        {
            var link = new FakeSerialPortLink { DrainTimesOut = true, DisposeException = new IOException("The port is gone.") };

            var outcome = Printer(With(link, listed: false), PrinterStatusMethod.None).SendAndConfirm(Receipt);

            outcome.Failure.Should().Be(PrintFailure.WriteTimeout, "not PortMissing from the closing error");
            outcome.Detail.Should().Contain("Timeout: data belum terkirim semua");
            outcome.IsOutcomeUnknown.Should().BeTrue();
        }

        [Test]
        public void ClosingFailsAfterAConfirmedPrint_KeepsWhatThePrinterSaid()
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.DisposeException = new InvalidOperationException("closed twice");

            var outcome = Printer(With(link), PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Confirmed);
        }

        [Test]
        public void ClosingFailsAfterThePrinterReportedAProblem_StillReportsTheProblem()
        {
            var link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Online }, { 2, FakeSerialPortLink.CausePaperEnd }, { 4, FakeSerialPortLink.PaperPresent } },
                DisposeException = new IOException("The port is gone.")
            };

            var outcome = Printer(With(link), PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentWithProblem);
            outcome.Failure.Should().Be(PrintFailure.PaperOut);
        }

        [Test]
        public void ClosingFailsAfterAKick_TheDrawerLineStaysQuiet()
        {
            var link = new FakeSerialPortLink { DisposeException = new IOException("The port is gone.") };

            var outcome = Printer(With(link), PrinterStatusMethod.None).SendOnly(EscPosCommands.KickDrawerPin0);

            outcome.DataSent.Should().BeTrue();
        }

        [Test]
        public void AnUnexpectedErrorInTheStatusReadAfterTheDrain_IsSentUnconfirmed()
        {
            var link = FakeSerialPortLink.HealthyPrinter();
            link.ReadException = new InvalidCastException("driver bug");

            var outcome = Printer(With(link), PrinterStatusMethod.DleEot).SendAndConfirm(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        // ── Printers that are not serial ──────────────────────────────

        private sealed class TrackedRaw : IRawPrinter, IDeliveryTracking
        {
            public bool SendResult { get; set; }
            public bool MayHaveLeft { get; set; }
            public bool Throws { get; set; }
            public string LastError { get; set; } = "device error";
            public int Sends { get; private set; }
            public bool BytesMayHaveLeft { get; private set; }
            public bool IsReachable() => true;

            public bool Send(byte[] data)
            {
                Sends++;
                BytesMayHaveLeft = MayHaveLeft;
                if (Throws) throw new InvalidOperationException("device gone");
                return SendResult;
            }
        }

        private sealed class UntrackedRaw : IRawPrinter
        {
            public string LastError => "device error";
            public bool IsReachable() => true;
            public bool Send(byte[] data) => false;
        }

        [Test]
        public void NonSerial_FailureBeforeAnyByteLeft_IsADefiniteFailure()
        {
            var raw = new TrackedRaw { SendResult = false, MayHaveLeft = false };

            var outcome = new ReceiptPrinter(raw).PrintWithOutcome(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.IsOutcomeUnknown.Should().BeFalse();
        }

        [Test]
        public void NonSerial_FailureAfterBytesLeft_IsUnknown()
        {
            var raw = new TrackedRaw { SendResult = false, MayHaveLeft = true };

            var outcome = new ReceiptPrinter(raw).PrintWithOutcome(Receipt);

            outcome.IsOutcomeUnknown.Should().BeTrue();
            outcome.Detail.Should().Be("device error");
        }

        [Test]
        public void NonSerial_SendThatThrowsMidWay_IsUnknown()
        {
            var raw = new TrackedRaw { Throws = true, MayHaveLeft = false };

            var outcome = new ReceiptPrinter(raw).PrintWithOutcome(Receipt);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.IsOutcomeUnknown.Should().BeTrue("an exception says nothing about how far the send got");
        }

        [Test]
        public void NonSerial_APrinterThatCannotSayHowFarItGot_IsUnknown()
        {
            var outcome = new ReceiptPrinter(new UntrackedRaw()).PrintWithOutcome(Receipt);

            outcome.IsOutcomeUnknown.Should().BeTrue();
        }

        [Test]
        public void NonSerial_NoPrinterChosen_IsStillDefinite()
        {
            var outcome = new ReceiptPrinter(new NullRawPrinter()).PrintWithOutcome(Receipt);

            outcome.Failure.Should().Be(PrintFailure.NotConfigured);
            outcome.IsOutcomeUnknown.Should().BeFalse();
        }

        [Test]
        public void NonSerialDrawer_FailsBeforeAnyByteOnBothPins_IsDefinite()
        {
            var raw = new TrackedRaw { SendResult = false, MayHaveLeft = false };

            var outcome = new CashDrawer(raw).OpenWithOutcome();

            raw.Sends.Should().Be(2, "a printer that is not serial still gets the pin 1 retry");
            outcome.IsFailure.Should().BeTrue();
            outcome.IsOutcomeUnknown.Should().BeFalse();
        }

        [Test]
        public void NonSerialDrawer_FirstKickMayHaveLeft_IsUnknown_EvenIfTheRetryNeverStarted()
        {
            var raw = new SwitchingRaw();

            var outcome = new CashDrawer(raw).OpenWithOutcome();

            outcome.IsOutcomeUnknown.Should().BeTrue("pin 0 may already have fired");
        }

        // Pin 0 fails after bytes went out; pin 1 fails before any byte.
        private sealed class SwitchingRaw : IRawPrinter, IDeliveryTracking
        {
            private int _sends;
            public string LastError => "device error";
            public bool BytesMayHaveLeft { get; private set; }
            public bool IsReachable() => true;
            public bool Send(byte[] data)
            {
                BytesMayHaveLeft = _sends++ == 0;
                return false;
            }
        }

        [Test]
        public void NonSerialDrawer_Throws_IsUnknown()
        {
            var outcome = new CashDrawer(new TrackedRaw { Throws = true }).OpenWithOutcome();

            outcome.IsOutcomeUnknown.Should().BeTrue();
        }

        // ── Device file ───────────────────────────────────────────────

        [Test]
        public void DeviceFile_ThatCannotBeOpened_NothingLeft()
        {
            var raw = new FileRawPrinter(Path.Combine(Path.GetTempPath(), "kasir-no-such-device-" + Guid.NewGuid()));

            raw.Send(Receipt).Should().BeFalse();
            raw.BytesMayHaveLeft.Should().BeFalse();
        }

        [Test]
        public void DeviceFile_ThatWasWritten_ReportsTheBytesLeft()
        {
            string path = Path.Combine(Path.GetTempPath(), "kasir-device-" + Guid.NewGuid());
            File.WriteAllBytes(path, Array.Empty<byte>());
            try
            {
                var raw = new FileRawPrinter(path);

                raw.Send(Receipt).Should().BeTrue();
                raw.BytesMayHaveLeft.Should().BeTrue();
                File.ReadAllBytes(path).Should().Equal(Receipt);
            }
            finally { File.Delete(path); }
        }
    }
}
