using FluentAssertions;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Kasir.Services;
using Kasir.Tests.TestHelpers;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    [TestFixture]
    public class PrinterSettingsTests
    {
        private SqliteConnection _db;
        private ConfigRepository _config;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _config = new ConfigRepository(_db);
        }

        [TearDown]
        public void TearDown()
        {
            _db.Dispose();
        }

        [Test]
        public void NothingConfigured_UsesTheDesignDefaults()
        {
            var s = PrinterSettings.Load(_config);

            s.Width.Should().Be(40);
            s.Font.Should().Be(ReceiptFont.Small);
            s.StopBits.Should().Be(2);
            s.StatusMethod.Should().Be(PrinterStatusMethod.None);
            s.Baud.Should().Be(9600);
        }

        [TestCase(null, 2)]
        [TestCase("", 2)]
        [TestCase("2", 2)]
        [TestCase("1", 1)]
        [TestCase(" 1 ", 1)]
        [TestCase("3", 2)]
        [TestCase("abc", 2)]
        public void StopBits_Parse(string value, int expected)
        {
            PrinterSettings.ParseStopBits(value).Should().Be(expected);
        }

        [TestCase(null, PrinterStatusMethod.None)]
        [TestCase("", PrinterStatusMethod.None)]
        [TestCase("none", PrinterStatusMethod.None)]
        [TestCase("garbage", PrinterStatusMethod.None)]
        [TestCase("dle_eot", PrinterStatusMethod.DleEot)]
        [TestCase(" DLE_EOT ", PrinterStatusMethod.DleEot)]
        [TestCase("dsr", PrinterStatusMethod.Dsr)]
        public void StatusMethod_Parse_UnknownIsNone(string value, PrinterStatusMethod expected)
        {
            PrinterSettings.ParseStatusMethod(value).Should().Be(expected);
        }

        [Test]
        public void StatusMethod_RoundTripsThroughItsConfigValue()
        {
            foreach (var m in new[] { PrinterStatusMethod.None, PrinterStatusMethod.DleEot, PrinterStatusMethod.Dsr })
                PrinterSettings.ParseStatusMethod(PrinterSettings.StatusMethodToConfig(m)).Should().Be(m);
        }

        [Test]
        public void SaveTuning_ThenLoad_ReturnsTheSameValues()
        {
            var saved = new PrinterSettings
            {
                Width = 36, Font = ReceiptFont.Normal, StopBits = 1, StatusMethod = PrinterStatusMethod.Dsr
            };
            saved.SaveTuning(_config);

            var loaded = PrinterSettings.Load(_config);

            loaded.Width.Should().Be(36);
            loaded.Font.Should().Be(ReceiptFont.Normal);
            loaded.StopBits.Should().Be(1);
            loaded.StatusMethod.Should().Be(PrinterStatusMethod.Dsr);
        }

        [Test]
        public void SaveTuning_ClampsTheWidth()
        {
            new PrinterSettings { Width = 99 }.SaveTuning(_config);
            PrinterSettings.Load(_config).Width.Should().Be(ReceiptBuilder.MaxWidth);

            new PrinterSettings { Width = 3 }.SaveTuning(_config);
            PrinterSettings.Load(_config).Width.Should().Be(ReceiptBuilder.MinWidth);
        }

        [Test]
        public void Factory_BuildsASerialPrinterWithTheConfiguredStopBitsAndMethod()
        {
            _config.Set(PrinterSettings.KindKey, "serial");
            _config.Set(PrinterSettings.NameKey, "COM1");
            _config.Set(PrinterSettings.StopBitsKey, "1");
            _config.Set(PrinterSettings.StatusMethodKey, "dsr");

            var printer = RawPrinterFactory.Create(PrinterSettings.Load(_config)).Should().BeOfType<SerialRawPrinter>().Subject;

            printer.StopBits.Should().Be(1);
            printer.StatusMethod.Should().Be(PrinterStatusMethod.Dsr);
        }

        [Test]
        public void Factory_SerialPrinterWithNothingSet_IsTwoStopBitsAndNoStatusMethod()
        {
            var printer = RawPrinterFactory.Create("serial", "COM1").Should().BeOfType<SerialRawPrinter>().Subject;

            printer.StopBits.Should().Be(2);
            printer.StatusMethod.Should().Be(PrinterStatusMethod.None);
        }

        [Test]
        public void Factory_LegacyUnsetKind_SerialFallbackKeepsTheStopBitsToo()
        {
            var printer = RawPrinterFactory.Create("", "COM3", 0, 1, PrinterStatusMethod.DleEot)
                .Should().BeOfType<SerialRawPrinter>().Subject;

            printer.StopBits.Should().Be(1);
            printer.StatusMethod.Should().Be(PrinterStatusMethod.DleEot);
        }
    }
}
