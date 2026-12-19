using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Kasir.Models;
using Kasir.Services;
using Kasir.Tests.TestHelpers;
using Kasir.Tests.TestHelpers.Fakes;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Tests.Services
{
    // A finished sale is printed afterwards through the shared print queue and a print can
    // fail in any way; the sale must stay exactly as it was, and the failure must show in the
    // last-print status.
    [TestFixture]
    public class SaleReceiptPrinterTests
    {
        private SqliteConnection _db;
        private ConfigRepository _config;
        private SalesService _sales;
        private LastPrintStatus _status;
        private PrintQueue _queue;
        private List<string> _log;
        private FakeSerialPortLinkFactory _port;

        [SetUp]
        public void SetUp()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _db = TestDb.Create();
            _config = new ConfigRepository(_db);
            _config.Set("register_id", "01");
            _config.Set("store_name", "TOKO SINAR MAKMUR");
            _config.Set(PrinterSettings.KindKey, "serial");
            _config.Set(PrinterSettings.NameKey, "COM1");
            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = "P001", Name = "MINYAK GORENG 2L", Price = 3200000, Status = "A",
                OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
            _sales = new SalesService(_db, new FakeClock(new DateTime(2026, 12, 18, 10, 30, 0)));
            _sales.SetCashier("ADM", 1);
            _status = new LastPrintStatus();
            _log = new List<string>();
            _queue = new PrintQueue(_status, message => { lock (_log) _log.Add(message); });
            _port = new FakeSerialPortLinkFactory();
        }

        [TearDown]
        public void TearDown()
        {
            _queue.Dispose();
            _db.Dispose();
        }

        private Sale FinishSale(long card = 0, string cardType = "")
        {
            _sales.AddItem("P001", 1);
            var sale = card > 0
                ? _sales.CompleteSale(0, card, 0, "QRIS1", cardType, "")
                : _sales.CompleteSale(5000000, 0, 0, "", "", "");
            _sales.ClearCurrentSale();
            return sale;
        }

        private SaleReceiptPrinter PrinterWith(PrinterStatusMethod method)
        {
            return new SaleReceiptPrinter(_config, new SaleRepository(_db), new ProductRepository(_db),
                new FakeClock(new DateTime(2026, 12, 18, 10, 30, 0)), _queue,
                c => new ReceiptPrinter(new SerialRawPrinter("COM1", 9600, 2, method, _port, false)));
        }

        private SaleReceiptPrinter PrinterWith(Func<ConfigRepository, IReceiptPrinter> factory)
        {
            return new SaleReceiptPrinter(_config, new SaleRepository(_db), new ProductRepository(_db),
                new FakeClock(new DateTime(2026, 12, 18, 10, 30, 0)), _queue, factory);
        }

        private long Count(string sql)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        [Test]
        public async Task Printed_SendsTheReceiptOfTheSale_AndRecordsIt()
        {
            var sale = FinishSale();

            var outcome = await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale);

            outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
            outcome.Reference.Should().Be(sale.JournalNo);
            _status.Last.Should().Be(outcome);
            string text = Encoding.GetEncoding(437).GetString(_port.Link.PrintData);
            text.Should().Contain("MINYAK GORENG 2L").And.Contain("TOKO SINAR MAKMUR").And.Contain(sale.JournalNo);
        }

        [Test]
        public async Task ReceiptUsesTheWidthAndFontSettings()
        {
            _config.Set(Kasir.Services.ReceiptBuilder.WidthConfigKey, "36");
            _config.Set(Kasir.Services.ReceiptBuilder.FontConfigKey, "normal");
            var sale = FinishSale();

            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale);

            string text = Encoding.GetEncoding(437).GetString(_port.Link.PrintData);
            text.Should().Contain(new string('=', 36)).And.NotContain(new string('=', 37));
            _port.Link.PrintData.Should().NotContainInConsecutiveOrder(new byte[] { 0x1B, 0x21, 0x01 });
        }

        [Test]
        public async Task QrisSale_PrintsQrisOnTheReceipt()
        {
            var sale = FinishSale(card: 3200000, cardType: "Q");

            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale);

            Encoding.GetEncoding(437).GetString(_port.Link.PrintData).Should().Contain("QRIS ");
        }

        [Test]
        public async Task PortMissing_FailsTheOutcome_ButNotTheSale()
        {
            var sale = FinishSale();
            long salesBefore = Count("SELECT COUNT(*) FROM sales");
            long itemsBefore = Count("SELECT COUNT(*) FROM sale_items");
            long movementsBefore = Count("SELECT COUNT(*) FROM stock_movements");
            _port.Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortMissingException() };

            var outcome = await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Failure.Should().Be(PrintFailure.PortMissing);
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);
            Count("SELECT COUNT(*) FROM sales").Should().Be(salesBefore);
            Count("SELECT COUNT(*) FROM sale_items").Should().Be(itemsBefore);
            Count("SELECT COUNT(*) FROM stock_movements").Should().Be(movementsBefore);
            new SaleRepository(_db).GetByJournalNo(sale.JournalNo).Control.Should().NotBe(3, "the sale is not voided");
        }

        [Test]
        public async Task APrinterThatThrows_IsAFailedOutcome_NeverAnException()
        {
            var sale = FinishSale();
            var printer = PrinterWith(_ => throw new InvalidOperationException("printer exploded"));

            var outcome = await printer.PrintAsync(sale);

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Detail.Should().Contain("printer exploded");
            outcome.Reference.Should().Be(sale.JournalNo);
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);
            _log.Should().ContainSingle(l => l.Contains(sale.JournalNo) && l.Contains("printer exploded"));
            Count("SELECT COUNT(*) FROM sales").Should().Be(1);
        }

        // A till with no printer is a normal set-up, not a print failure: nothing is queued,
        // no red line is recorded, and nothing goes to the application log.
        [Test]
        public async Task NoPrinterConfigured_IsNotConfigured_AndRecordsNothing()
        {
            var sale = FinishSale();
            _config.Set(PrinterSettings.NameKey, "");
            int created = 0;
            var printer = PrinterWith(_ => { created++; return new ReceiptPrinter(new NullRawPrinter()); });

            var outcome = await printer.PrintAsync(sale, openDrawer: true);

            outcome.Failure.Should().Be(PrintFailure.NotConfigured);
            outcome.DataSent.Should().BeFalse();
            _status.Last.Should().BeNull();
            _status.IsPending.Should().BeFalse();
            _log.Should().BeEmpty();
            created.Should().Be(0);
        }

        // Cash sale: the drawer kick and the receipt are one write on one open port, in the
        // order ESC @ (start clean), the kick, then the rest of the receipt. A second session
        // would race the port still closing (access denied on the USB serial adapter) and
        // ESC p is not real-time, so it could fire after the receipt.
        [Test]
        public async Task CashSale_IsOneSession_InitThenKickThenTheRestOfTheReceipt()
        {
            var sale = FinishSale();

            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale, openDrawer: true);

            _port.Created.Should().Be(1);
            _port.Link.PrintData.Take(7).Should().Equal(
                0x1B, 0x40, 0x1B, 0x70, 0x00, 0x19, 0xFA);
            Encoding.GetEncoding(437).GetString(_port.Link.PrintData).Should().Contain(sale.JournalNo);
        }

        [Test]
        public async Task CashSale_IsTheCardReceipt_WithTheKickAfterItsInit_NothingAddedOrLost()
        {
            var sale = FinishSale();
            var plain = new FakeSerialPortLinkFactory();
            _port = plain;
            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale, openDrawer: false);
            byte[] receipt = plain.Link.PrintData;

            var cash = new FakeSerialPortLinkFactory();
            _port = cash;
            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale, openDrawer: true);

            cash.Link.PrintData.Should().Equal(
                new byte[] { 0x1B, 0x40 }.Concat(EscPosCommands.KickDrawerPin0).Concat(receipt.Skip(2)).ToArray());
            cash.Link.PrintData.Where((b, i) => i >= 7).Take(2).Should().NotEqual(new byte[] { 0x1B, 0x40 },
                "ESC @ is sent once, before the kick, not again after it");
        }

        [Test]
        public async Task CardSale_HasNoDrawerKick()
        {
            var sale = FinishSale();

            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale, openDrawer: false);

            _port.Created.Should().Be(1);
            _port.Link.PrintData.Take(2).Should().Equal(0x1B, 0x40);
            _port.Link.PrintData.Should().NotContainInConsecutiveOrder(0x1B, 0x70);
        }

        private sealed class OrderRecordingPrinter : IReceiptPrinter
        {
            private readonly Func<byte[], int> _delayMs;
            private int _inside;
            public List<string> Sent { get; } = new List<string>();
            public int MaxConcurrent { get; private set; }
            public int Calls { get; private set; }

            public OrderRecordingPrinter(Func<byte[], int> delayMs) { _delayMs = delayMs; }

            public string LastError => "";
            public bool IsAvailable() => true;
            public bool Print(byte[] data) => PrintWithOutcome(data).DataSent;

            public PrintOutcome PrintWithOutcome(byte[] data)
            {
                int now = Interlocked.Increment(ref _inside);
                lock (Sent) { Calls++; MaxConcurrent = Math.Max(MaxConcurrent, now); }
                Thread.Sleep(_delayMs(data));
                string text = Encoding.GetEncoding(437).GetString(data);
                lock (Sent) Sent.Add(text);
                Interlocked.Decrement(ref _inside);
                return PrintOutcome.SentUnconfirmed();
            }
        }

        // Any printer kind, not only serial: a device file or Windows spooler printer must
        // also see one job at a time and one write per sale, in sale order.
        [Test]
        public async Task TwoSalesInARow_ReachANonSerialPrinter_OneAtATime_InOrder_OneSendEach()
        {
            var sale1 = FinishSale();
            var sale2 = FinishSale();
            // The first receipt is slow; the second must still wait for it.
            var device = new OrderRecordingPrinter(data =>
                Encoding.GetEncoding(437).GetString(data).Contains(sale1.JournalNo) ? 200 : 0);
            var printer = PrinterWith(_ => device);

            var t1 = printer.PrintAsync(sale1, openDrawer: true);
            var t2 = printer.PrintAsync(sale2, openDrawer: true);
            await Task.WhenAll(t1, t2);

            device.Calls.Should().Be(2, "kick and receipt are one send per sale");
            device.MaxConcurrent.Should().Be(1);
            device.Sent[0].Should().Contain(sale1.JournalNo);
            device.Sent[1].Should().Contain(sale2.JournalNo);
        }

        private sealed class SlowThenFailingPrinter : IReceiptPrinter
        {
            private int _calls;
            public string LastError => "";
            public bool IsAvailable() => true;
            public bool Print(byte[] data) => PrintWithOutcome(data).DataSent;

            // The older receipt is slow and succeeds; the newer one fails at once.
            public PrintOutcome PrintWithOutcome(byte[] data)
            {
                if (Interlocked.Increment(ref _calls) == 1)
                {
                    Thread.Sleep(300);
                    return PrintOutcome.SentUnconfirmed();
                }
                return PrintOutcome.Failed(PrintFailure.PortBusy, "busy");
            }
        }

        // The older receipt takes longest. Without strict first-in-first-out, it would finish
        // last and wipe the failure of the newer one.
        [Test]
        public async Task OlderSlowSuccessDoesNotEraseANewerFailure()
        {
            var sale1 = FinishSale();
            var sale2 = FinishSale();
            var device = new SlowThenFailingPrinter();
            var printer = PrinterWith(_ => device);

            await Task.WhenAll(printer.PrintAsync(sale1), printer.PrintAsync(sale2));

            _status.Last.Reference.Should().Be(sale2.JournalNo);
            _status.Last.Kind.Should().Be(PrintResultKind.Failed);
            _status.IsPending.Should().BeFalse();
        }

        // ── A receipt that cannot be built still opens the drawer ─────

        // The product lookup fails (a damaged table), so the receipt cannot be built.
        private void BreakTheProductTable()
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "ALTER TABLE products RENAME TO products_gone";
            cmd.ExecuteNonQuery();
        }

        [Test]
        public async Task CashSale_WhoseReceiptCannotBeBuilt_StillKicksTheDrawer_AndReportsTheReceiptFailure()
        {
            var sale = FinishSale();
            BreakTheProductTable();

            var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: true);

            _port.Link.PrintData.Should().Equal(new byte[] { 0x1B, 0x40 }.Concat(EscPosCommands.KickDrawerPin0).ToArray(),
                "only the kick went out");
            result.Drawer.DataSent.Should().BeTrue();
            result.Receipt.Kind.Should().Be(PrintResultKind.Failed);
            result.Receipt.IsOutcomeUnknown.Should().BeFalse("nothing of the receipt was sent");
            result.Receipt.Reference.Should().Be(sale.JournalNo);
            _status.Last.Should().Be(result.Receipt);
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);
            _log.Should().ContainSingle(l => l.Contains(sale.JournalNo));
        }

        [Test]
        public async Task CardSale_WhoseReceiptCannotBeBuilt_SendsNothing()
        {
            var sale = FinishSale();
            BreakTheProductTable();

            var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: false);

            _port.Created.Should().Be(0);
            result.Drawer.Should().BeNull();
            result.Receipt.Kind.Should().Be(PrintResultKind.Failed);
        }

        [Test]
        public async Task TheKickOnlyJob_IsNeverTheLastPrint_SoItCannotClaimAReceiptWasPrinted()
        {
            var sale = FinishSale();
            BreakTheProductTable();
            var seen = new List<PrintResultKind>();
            _status.Changed += () => { var last = _status.Last; if (last != null) lock (seen) seen.Add(last.Kind); };

            await PrinterWith(PrinterStatusMethod.DleEot).PrintSaleAsync(sale, openDrawer: true);

            _status.Last.Kind.Should().Be(PrintResultKind.Failed);
            _status.IsPending.Should().BeFalse();
            lock (seen) seen.Should().OnlyContain(k => k == PrintResultKind.Failed,
                "the kick job, which the printer answers 'ready' to, is never shown as a printed receipt");
        }

        [Test]
        public async Task CashSale_WhoseReceiptCannotBeBuilt_AndWhosePortIsBusy_ReportsBothFailures()
        {
            var sale = FinishSale();
            BreakTheProductTable();
            _port.Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() };

            var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: true);

            result.Drawer.Failure.Should().Be(PrintFailure.PortBusy);
            result.Drawer.DrawerProblem.Should().Be("Laci tidak terbuka: port printer sedang dipakai");
            result.Receipt.Kind.Should().Be(PrintResultKind.Failed);
        }

        [Test]
        public async Task CashSale_WhosePrinterCannotBeCreated_HasNoPrinterToKick_AndSaysSo()
        {
            var sale = FinishSale();

            var result = await PrinterWith(_ => throw new InvalidOperationException("printer exploded"))
                .PrintSaleAsync(sale, openDrawer: true);

            result.Receipt.Detail.Should().Contain("printer exploded");
            result.Drawer.Kind.Should().Be(PrintResultKind.Failed, "the drawer could not be kicked either");
        }

        // The settings cannot be read at all (a config error just after the sale was saved):
        // there is no printer to kick, but a cash sale still hears that the drawer did not open.
        private void BreakTheConfigTable()
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "ALTER TABLE config RENAME TO config_gone";
            cmd.ExecuteNonQuery();
        }

        [Test]
        public async Task CashSale_WhoseSettingsCannotBeRead_StillSaysTheDrawerDidNotOpen()
        {
            var sale = FinishSale();
            BreakTheConfigTable();

            var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: true);

            result.Receipt.Kind.Should().Be(PrintResultKind.Failed);
            result.Receipt.Detail.Should().Contain("config", "the real reason reaches the footer and the log");
            result.Drawer.Should().NotBeNull("a cash sale always gets a drawer line");
            result.Drawer.DataSent.Should().BeFalse();
            result.Drawer.DrawerProblem.Should().StartWith("Laci tidak terbuka: ", "nothing was sent, so it is definite");
            _port.Link.Written.Should().BeEmpty();
            _status.Last.Should().Be(result.Receipt);
            _log.Should().ContainSingle(l => l.Contains(sale.JournalNo));
        }

        [Test]
        public async Task CardSale_WhoseSettingsCannotBeRead_HasNoDrawerLine()
        {
            var sale = FinishSale(card: 3200000, cardType: "Q");
            BreakTheConfigTable();

            var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: false);

            result.Receipt.Kind.Should().Be(PrintResultKind.Failed);
            result.Drawer.Should().BeNull();
        }

        // ── A printer that is stuck ───────────────────────────────────

        private async Task<ManualResetEventSlim> StickThePrinter(string target)
        {
            var hang = new ManualResetEventSlim(false);
            var stuck = await _queue.Enqueue(new PrintJob("STUCK", () => { hang.Wait(); return PrintOutcome.Confirmed(); },
                TimeSpan.FromMilliseconds(150), showInFooter: false, target: target));
            stuck.Failure.Should().Be(PrintFailure.NotResponding);
            return hang;
        }

        // The receipt cannot be built, and the printer is stuck as well: the footer and the
        // log must carry the real build error, not "printer macet" in its place.
        [Test]
        public async Task CashSale_WhoseReceiptCannotBeBuilt_WhileThePrinterIsStuck_StillReportsTheRealBuildError()
        {
            var sale = FinishSale();
            BreakTheProductTable();
            var hang = await StickThePrinter("COM1");
            try
            {
                var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: true);

                result.Receipt.Failure.Should().Be(PrintFailure.Other);
                result.Receipt.Detail.Should().Contain("products", "the build error, not the stuck printer");
                result.Receipt.IsOutcomeUnknown.Should().BeFalse();
                result.Receipt.Reference.Should().Be(sale.JournalNo);
                _status.Last.Should().Be(result.Receipt);
                _log.Should().ContainSingle(l => l.Contains(sale.JournalNo) && l.Contains("products"));
                result.Drawer.Failure.Should().Be(PrintFailure.StillStuck, "the kick was refused, and it says so plainly");
                result.Drawer.DrawerProblem.Should().StartWith("Laci tidak terbuka: printer masih macet");
                _port.Link.Written.Should().BeEmpty();
            }
            finally { hang.Set(); }
        }

        [Test]
        public async Task ASaleOnTheFrozenPort_IsRefusedPlainly_AndNothingIsWritten()
        {
            var sale = FinishSale();
            var hang = await StickThePrinter("COM1");
            try
            {
                var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: true);

                result.Receipt.Failure.Should().Be(PrintFailure.StillStuck);
                result.Receipt.IsOutcomeUnknown.Should().BeFalse();
                result.Receipt.Message.Should().StartWith("Struk TIDAK tercetak: printer masih macet");
                result.Drawer.Should().Be(result.Receipt);
                _port.Link.Written.Should().BeEmpty("no second writer behind the stuck one");
            }
            finally { hang.Set(); }
        }

        // The owner switched to another printer after the first one froze.
        [Test]
        public async Task ASaleOnAnotherPrinter_IsNotHeldUpByTheFrozenOne()
        {
            var sale = FinishSale();
            var hang = await StickThePrinter("COM1");
            _config.Set(PrinterSettings.NameKey, "COM2");
            try
            {
                var outcome = await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale);

                outcome.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
                _port.Link.Written.Should().NotBeEmpty();
            }
            finally { hang.Set(); }
        }

        // ── The drawer wording follows what is known ──────────────────

        [Test]
        public async Task CashSale_WhoseWriteTimedOutPartWay_MaybeKickedTheDrawer_AndTheLineSaysMaybe()
        {
            var sale = FinishSale();
            _port.Link = new FakeSerialPortLink { WriteException = new TimeoutException() };

            var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: true);

            result.Drawer.IsOutcomeUnknown.Should().BeTrue();
            result.Drawer.DrawerProblem.Should().StartWith("Laci mungkin tidak terbuka");
            _status.Describe().Text.Should().Contain("MUNGKIN TIDAK TERCETAK");
        }

        [Test]
        public async Task CashSale_WhosePortWasBusy_NothingWasSent_AndTheLineSaysNo()
        {
            var sale = FinishSale();
            _port.Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() };

            var result = await PrinterWith(PrinterStatusMethod.None).PrintSaleAsync(sale, openDrawer: true);

            result.Drawer.IsOutcomeUnknown.Should().BeFalse();
            result.Drawer.DrawerProblem.Should().StartWith("Laci tidak terbuka");
        }

        [Test]
        public async Task AFailedReceipt_IsWrittenToTheApplicationLog_WithItsNumberAndReason()
        {
            var sale = FinishSale();
            _port.Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() };

            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale);

            _log.Should().ContainSingle();
            _log[0].Should().Contain(sale.JournalNo).And.Contain("sedang dipakai");
        }

        [Test]
        public async Task AGoodReceipt_IsNotLogged()
        {
            var sale = FinishSale();

            await PrinterWith(PrinterStatusMethod.DleEot).PrintAsync(sale);

            _log.Should().BeEmpty();
        }

        [Test]
        public void PrintAsync_ReturnsBeforeAHungPrinterAnswers()
        {
            var sale = FinishSale();
            var gate = new ManualResetEventSlim(false);
            var device = new OrderRecordingPrinter(_ => { gate.Wait(5000); return 0; });
            var printer = PrinterWith(_ => device);

            Task<PrintOutcome> task = null;
            var started = DateTime.UtcNow;
            task = printer.PrintAsync(sale);

            (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(2));
            task.IsCompleted.Should().BeFalse();
            _status.IsPending.Should().BeTrue("the footer shows 'Mencetak...' while the job runs");
            gate.Set();
            task.Wait(5000).Should().BeTrue();
        }

        [Test]
        public async Task FailureThenSuccess_ClearsTheRedLine()
        {
            var sale1 = FinishSale();
            _port.Link = new FakeSerialPortLink { OpenException = FakeSerialPortLinkFactory.PortBusyException() };
            await PrinterWith(PrinterStatusMethod.None).PrintAsync(sale1);
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);

            // The next scan and sale go on while it is red.
            var sale2 = FinishSale();
            Count("SELECT COUNT(*) FROM sales").Should().Be(2);
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);

            _port.Link = FakeSerialPortLink.HealthyPrinter();
            await PrinterWith(PrinterStatusMethod.DleEot).PrintAsync(sale2);

            _status.Describe().Severity.Should().Be(PrintSeverity.Ok);
        }

        // Paper ran out AFTER the bytes went to the printer: it may print once paper is loaded,
        // so the line never says the receipt was not printed.
        [Test]
        public async Task PaperOutReadBack_IsRecordedAsAProblem_NotAsNotPrinted()
        {
            var sale = FinishSale();
            _port.Link = new FakeSerialPortLink
            {
                Replies = { { 1, FakeSerialPortLink.Online }, { 2, FakeSerialPortLink.CauseClear }, { 4, FakeSerialPortLink.PaperEnd } }
            };

            var outcome = await PrinterWith(PrinterStatusMethod.DleEot).PrintAsync(sale);

            outcome.Kind.Should().Be(PrintResultKind.SentWithProblem);
            outcome.Failure.Should().Be(PrintFailure.PaperOut);
            _status.Describe().Text.Should().Be($"Printer: kertas habis \u2014 struk {sale.JournalNo} mungkin tercetak setelah diperbaiki");
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);
            _log.Should().ContainSingle(l => l.Contains(sale.JournalNo));
        }
    }
}
