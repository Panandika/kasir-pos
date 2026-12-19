using System.Collections.Generic;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Hardware;
using Kasir.Tests.TestHelpers.Fakes;

namespace Kasir.Tests.Hardware
{
    // F51: CashDrawer.Open kicks pin 0 and, if that fails, falls back to pin 1. This pure,
    // mockable fallback had no coverage.
    [TestFixture]
    public class CashDrawerTests
    {
        private sealed class FakeRawPrinter : IRawPrinter
        {
            private readonly bool _pin0Ok;
            private readonly bool _pin1Ok;
            public List<byte> PinsTried { get; } = new List<byte>();

            public FakeRawPrinter(bool pin0Ok, bool pin1Ok)
            {
                _pin0Ok = pin0Ok;
                _pin1Ok = pin1Ok;
            }

            public string LastError => "err";
            public bool IsReachable() => true;

            public bool Send(byte[] data)
            {
                byte pin = data[2]; // ESC p m ... — m is the drawer pin selector
                PinsTried.Add(pin);
                return pin == 0x00 ? _pin0Ok : _pin1Ok;
            }
        }

        [Test]
        public void Open_Pin0Succeeds_DoesNotTryPin1()
        {
            var raw = new FakeRawPrinter(pin0Ok: true, pin1Ok: true);
            new CashDrawer(raw).Open().Should().BeTrue();
            raw.PinsTried.Should().Equal(new byte[] { 0x00 }, "pin 1 is only tried when pin 0 fails");
        }

        [Test]
        public void Open_Pin0Fails_FallsBackToPin1()
        {
            var raw = new FakeRawPrinter(pin0Ok: false, pin1Ok: true);
            new CashDrawer(raw).Open().Should().BeTrue();
            raw.PinsTried.Should().Equal(new byte[] { 0x00, 0x01 });
        }

        // A serial printer that did not take the kick failed on the port, not on the pin: a
        // second attempt would only reopen a port that just refused.
        [Test]
        public void Open_OnASerialPrinter_TriesPin0Once_EvenWhenItFails()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() }
            };
            var serial = new SerialRawPrinter("COM1", 9600, 2, PrinterStatusMethod.None, factory, false);

            new CashDrawer(serial).Open().Should().BeFalse();

            factory.Created.Should().Be(1);
        }

        [Test]
        public void OpenWithOutcome_OnASerialPrinter_SendsOnlyPin0_AndSaysItWentOut()
        {
            var factory = new FakeSerialPortLinkFactory();
            var serial = new SerialRawPrinter("COM1", 9600, 2, PrinterStatusMethod.None, factory, false);

            var outcome = new CashDrawer(serial).OpenWithOutcome();

            outcome.DataSent.Should().BeTrue();
            factory.Link.PrintData.Should().Equal(EscPosCommands.KickDrawerPin0);
        }

        [Test]
        public void OpenWithOutcome_PortMissing_ReportsTheReason_WithoutSendingAnything()
        {
            var factory = new FakeSerialPortLinkFactory
            {
                Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortMissingException() }
            };
            var serial = new SerialRawPrinter("COM1", 9600, 2, PrinterStatusMethod.None, factory, false);

            var outcome = new CashDrawer(serial).OpenWithOutcome();

            outcome.DataSent.Should().BeFalse();
            outcome.Failure.Should().Be(PrintFailure.PortMissing);
        }

        [Test]
        public void OpenWithOutcome_NoPrinterConfigured_IsNotConfigured()
        {
            var outcome = new CashDrawer(new NullRawPrinter()).OpenWithOutcome();

            outcome.Failure.Should().Be(PrintFailure.NotConfigured);
            outcome.DataSent.Should().BeFalse();
        }

        [Test]
        public void OpenWithOutcome_OnAnotherPrinter_FollowsOpen_AndNeverThrows()
        {
            new CashDrawer(new FakeRawPrinter(pin0Ok: true, pin1Ok: false)).OpenWithOutcome()
                .DataSent.Should().BeTrue();
            new CashDrawer(new FakeRawPrinter(pin0Ok: false, pin1Ok: false)).OpenWithOutcome()
                .DataSent.Should().BeFalse();
        }

        [Test]
        public void Open_BothPinsFail_ReturnsFalse()
        {
            var raw = new FakeRawPrinter(pin0Ok: false, pin1Ok: false);
            new CashDrawer(raw).Open().Should().BeFalse();
            raw.PinsTried.Should().Equal(new byte[] { 0x00, 0x01 });
        }
    }
}
