using System;
using FluentAssertions;
using Kasir.Hardware;
using Kasir.Tests.TestHelpers.Fakes;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    // Printers that cannot read a status back (Windows queue, device file) can only say
    // "sent" or "failed", never "confirmed".
    [TestFixture]
    public class ReceiptPrinterOutcomeTests
    {
        private sealed class PlainRawPrinter : IRawPrinter
        {
            public bool SendResult { get; set; } = true;
            public bool Throws { get; set; }
            public string LastError { get; set; }
            public bool IsReachable() => true;

            public bool Send(byte[] data)
            {
                if (Throws) throw new InvalidOperationException("spooler gone");
                return SendResult;
            }
        }

        private static readonly byte[] Data = { 0x41, 0x0A };

        [Test]
        public void PlainPrinter_SendOk_IsSentUnconfirmed_NeverConfirmed()
        {
            var outcome = new ReceiptPrinter(new PlainRawPrinter()).PrintWithOutcome(Data);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        [Test]
        public void PlainPrinter_SendFails_IsFailedWithTheRawError()
        {
            var raw = new PlainRawPrinter { SendResult = false, LastError = "spooler: access denied" };

            var outcome = new ReceiptPrinter(raw).PrintWithOutcome(Data);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Detail.Should().Be("spooler: access denied");
        }

        [Test]
        public void PlainPrinter_Throws_IsFailed_NeverAnException()
        {
            var outcome = new ReceiptPrinter(new PlainRawPrinter { Throws = true }).PrintWithOutcome(Data);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Detail.Should().Contain("spooler gone");
        }

        [Test]
        public void NoPrinterChosen_IsNotConfigured()
        {
            var outcome = new ReceiptPrinter(new NullRawPrinter()).PrintWithOutcome(Data);

            outcome.Failure.Should().Be(PrintFailure.NotConfigured);
        }

        [Test]
        public void SerialPrinter_ConfirmsOnlyThroughItsStatusRead()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            new ReceiptPrinter(new SerialRawPrinter("COM1", 9600, 2, PrinterStatusMethod.DleEot, factory))
                .PrintWithOutcome(Data).Kind.Should().Be(PrintResultKind.Confirmed);
            new ReceiptPrinter(new SerialRawPrinter("COM1", 9600, 2, PrinterStatusMethod.None, factory))
                .PrintWithOutcome(Data).Kind.Should().Be(PrintResultKind.SentUnconfirmed);
        }

        [Test]
        public void ProbeStatus_NonSerialPrinter_IsNull()
        {
            new ReceiptPrinter(new PlainRawPrinter()).ProbeStatus().Should().BeNull();
        }

        [Test]
        public void ProbeStatus_SerialPrinter_ReadsBothMethods()
        {
            var factory = new FakeSerialPortLinkFactory { Link = FakeSerialPortLink.HealthyPrinter() };

            var result = new ReceiptPrinter(new SerialRawPrinter("COM1", 9600, 2, PrinterStatusMethod.None, factory)).ProbeStatus();

            result.DleEot.Kind.Should().Be(PrinterReadingKind.Ready);
            result.Dsr.Kind.Should().Be(PrinterReadingKind.Ready);
        }
    }
}
