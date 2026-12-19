using FluentAssertions;
using Kasir.Hardware;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    // The tick is earned: only a print the printer confirmed shows it, never the mere
    // existence of a port.
    [TestFixture]
    public class PrinterStatusTextTests
    {
        [Test]
        public void PortPresent_NothingPrinted_IsNeutral_NotATick()
        {
            var line = PrinterStatusText.Badge(PortCheck.Present, null);

            line.Severity.Should().Be(PrintSeverity.None);
            line.Text.Should().NotContain("✓");
        }

        [Test]
        public void PortPresent_SentButUnconfirmed_IsAWarning_NotATick()
        {
            var line = PrinterStatusText.Badge(PortCheck.Present, PrintOutcome.SentUnconfirmed());

            line.Severity.Should().Be(PrintSeverity.Warning);
            line.Text.Should().NotContain("✓");
        }

        [Test]
        public void ConfirmedPrint_ShowsTheTick()
        {
            var line = PrinterStatusText.Badge(PortCheck.Present, PrintOutcome.Confirmed());

            line.Severity.Should().Be(PrintSeverity.Ok);
            line.Text.Should().Be("Printer ✓");
        }

        [Test]
        public void FailedPrint_BeatsEverythingElse_EvenAPresentPort()
        {
            var line = PrinterStatusText.Badge(PortCheck.Present, PrintOutcome.Failed(PrintFailure.PaperOut));

            line.Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void MissingPort_AfterAConfirmedPrint_IsNoLongerATick()
        {
            PrinterStatusText.Badge(PortCheck.Missing, PrintOutcome.Confirmed()).Severity.Should().Be(PrintSeverity.Warning);
            PrinterStatusText.Badge(PortCheck.Error, PrintOutcome.Confirmed()).Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void SaleFooter_ShowsTheLastPrint_WhenThereIsOne()
        {
            var line = PrinterStatusText.SaleFooter(true, "port hilang", PrintOutcome.Failed(PrintFailure.Offline).ForReceipt("KLR-1"));

            line.Text.Should().Be("STRUK KLR-1 TIDAK TERCETAK: printer mati atau offline");
            line.Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void SaleFooter_BeforeAnyPrint_NamesWhatIsKnownWrong()
        {
            PrinterStatusText.SaleFooter(false, null, null).Text.Should().Be("Printer belum diatur");
            PrinterStatusText.SaleFooter(true, "Port serial 'COM1' tidak ditemukan", null).Text.Should().Contain("COM1");
            PrinterStatusText.SaleFooter(true, null, null).Severity.Should().Be(PrintSeverity.None);
        }

        [Test]
        public void NothingPrintedYet_SaysNotTriedInPlainWords_NotPortPresent()
        {
            var line = PrinterStatusText.Badge(PortCheck.Present, null);

            line.Text.Should().Be("Printer: belum dicoba");
            line.Text.Should().NotContain("port ada");
        }

        [Test]
        public void WhileAReceiptIsGoingOut_AfterAGoodPrint_TheBadgeIsNeutral_NotATick()
        {
            foreach (var good in new[] { PrintOutcome.Confirmed(), PrintOutcome.SentUnconfirmed(), null })
            {
                var line = PrinterStatusText.Badge(PortCheck.Present, good, pending: true);

                line.Text.Should().Be("Printer: mencetak...");
                line.Severity.Should().Be(PrintSeverity.None);
            }
        }

        // A receipt going out must not hide that the one before it failed: in a rush the
        // badge would read "mencetak..." for the whole afternoon.
        [Test]
        public void WhileAReceiptIsGoingOut_AfterAProblem_TheBadgeStaysRed_AndSaysBoth()
        {
            foreach (var problem in new[]
            {
                PrintOutcome.Failed(PrintFailure.Offline), PrintOutcome.SentWithProblem(PrintFailure.PaperOut),
                PrintOutcome.Failed(PrintFailure.NotResponding)
            })
            {
                var line = PrinterStatusText.Badge(PortCheck.Present, problem, pending: true);

                line.Severity.Should().Be(PrintSeverity.Error);
                line.Text.Should().Contain("mencetak").And.Contain("sebelumnya bermasalah");
            }
        }

        [Test]
        public void TheBadge_AfterAnUnknownOutcome_DoesNotSayTheReceiptFailed()
        {
            var unknown = PrinterStatusText.Badge(PortCheck.Present, PrintOutcome.Failed(PrintFailure.NotResponding));
            var known = PrinterStatusText.Badge(PortCheck.Present, PrintOutcome.Failed(PrintFailure.PortBusy));

            unknown.Text.Should().Be("Printer: struk mungkin gagal");
            unknown.Severity.Should().Be(PrintSeverity.Error);
            known.Text.Should().Be("Printer: struk gagal");
        }

        [Test]
        public void SentWithProblem_NamesTheProblem_InRed()
        {
            var line = PrinterStatusText.Badge(PortCheck.Present, PrintOutcome.SentWithProblem(PrintFailure.PaperOut));

            line.Text.Should().Be("Printer: kertas habis");
            line.Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void PaperNearlyOut_IsANoticeNotAlarm_NotATick()
        {
            var line = PrinterStatusText.Badge(PortCheck.Present, PrintOutcome.Confirmed(paperNearEnd: true));

            line.Severity.Should().Be(PrintSeverity.Warning);
            line.Text.Should().Be("Printer: kertas hampir habis");
        }

        [Test]
        public void TheTooltip_NeverClaimsTheReceiptIsPrinted()
        {
            foreach (var outcome in new[]
            {
                PrintOutcome.Confirmed(), PrintOutcome.SentUnconfirmed(), PrintOutcome.SentWithProblem(PrintFailure.PaperOut),
                PrintOutcome.Failed(PrintFailure.PortBusy), PrintOutcome.Failed(PrintFailure.NotResponding),
                PrintOutcome.Failed(PrintFailure.WriteTimeout), PrintOutcome.Failed(PrintFailure.WriteTimeout, null, bytesMayHaveLeft: true)
            })
            {
                string tip = PrinterStatusText.BadgeTip(PortCheck.Present, outcome);
                tip.Should().NotBeNullOrWhiteSpace();
                tip.Should().NotContain("sudah tercetak").And.NotContain("sudah dicetak");
            }
            PrinterStatusText.BadgeTip(PortCheck.Present, PrintOutcome.Confirmed())
                .Should().Contain("belum menjamin");
            PrinterStatusText.BadgeTip(PortCheck.Present, null).Should().Contain("Belum ada struk");
        }

        // When it is not known whether the last receipt reached the printer, the tooltip must
        // not say it did not: a cashier who reprints on that word hands out two receipts.
        [Test]
        public void TheTooltip_NeverSaysNotDelivered_WhenItIsNotKnown()
        {
            const string unknownTip = "Tidak diketahui apakah struk terakhir sampai ke printer. Periksa kertas sebelum cetak ulang.";
            foreach (var unknown in new[]
            {
                PrintOutcome.Failed(PrintFailure.NotResponding),
                PrintOutcome.Failed(PrintFailure.WriteTimeout, null, bytesMayHaveLeft: true),
                PrintOutcome.Failed(PrintFailure.PortMissing, null, bytesMayHaveLeft: true)
            })
            {
                PrinterStatusText.BadgeTip(PortCheck.Present, unknown).Should().Be(unknownTip);
            }

            foreach (var known in new[]
            {
                PrintOutcome.Failed(PrintFailure.PortBusy), PrintOutcome.Failed(PrintFailure.WriteTimeout),
                PrintOutcome.Failed(PrintFailure.PortMissing)
            })
            {
                PrinterStatusText.BadgeTip(PortCheck.Present, known).Should().Contain("TIDAK sampai");
            }
        }

        [Test]
        public void TheTooltip_WhilePrinting_AfterAProblem_NamesTheEarlierProblemToo()
        {
            string tip = PrinterStatusText.BadgeTip(PortCheck.Present, PrintOutcome.Failed(PrintFailure.PortBusy), pending: true);

            tip.Should().StartWith("Struk sedang dikirim ke printer.").And.Contain("TIDAK sampai");
            PrinterStatusText.BadgeTip(PortCheck.Present, PrintOutcome.Confirmed(), pending: true)
                .Should().Be("Struk sedang dikirim ke printer.");
        }

        // No printer chosen at this till is a normal set-up: one neutral line, never red.
        [Test]
        public void SaleFooter_NoPrinterConfigured_IsNeutral_EvenWithAnOldFailure()
        {
            var line = PrinterStatusText.SaleFooter(false, "port hilang", PrintOutcome.Failed(PrintFailure.PortMissing).ForReceipt("K"));

            line.Text.Should().Be("Printer belum diatur");
            line.Severity.Should().Be(PrintSeverity.None);
        }

        [Test]
        public void SaleFooter_WhilePrinting_AfterAGoodPrintOrNone_ShowsJustMencetak_Neutral()
        {
            foreach (var good in new[] { PrintOutcome.Confirmed().ForReceipt("K"), PrintOutcome.SentUnconfirmed().ForReceipt("K"), null })
            {
                var line = PrinterStatusText.SaleFooter(true, null, good, pending: true);

                line.Text.Should().Be("Mencetak...");
                line.Severity.Should().Be(PrintSeverity.None);
            }
        }

        [Test]
        public void SaleFooter_WhilePrinting_AfterAFailure_ShowsBoth_InRed()
        {
            var line = PrinterStatusText.SaleFooter(true, null, PrintOutcome.Failed(PrintFailure.Offline).ForReceipt("KLR-1"), pending: true);

            line.Text.Should().Be("Mencetak... (struk sebelumnya bermasalah: KLR-1, printer mati atau offline)");
            line.Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void SaleFooter_WhilePrinting_AfterAProblemTheprinterReported_NamesIt()
        {
            var line = PrinterStatusText.SaleFooter(true, null, PrintOutcome.SentWithProblem(PrintFailure.PaperOut).ForReceipt("KLR-2"), pending: true);

            line.Text.Should().Be("Mencetak... (struk sebelumnya bermasalah: KLR-2, kertas habis)");
            line.Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void SaleFooter_WhilePrinting_AfterAnUnknownOutcome_SaysMaybe()
        {
            var line = PrinterStatusText.SaleFooter(true, null, PrintOutcome.Failed(PrintFailure.NotResponding).ForReceipt("KLR-3"), pending: true);

            line.Text.Should().Be("Mencetak... (struk sebelumnya bermasalah: KLR-3, mungkin tidak tercetak, printer tidak menjawab)");
            line.Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void SaleFooter_NoPrinterSetUp_StaysNeutral_EvenWhilePendingAfterAFailure()
        {
            PrinterStatusText.SaleFooter(false, null, PrintOutcome.Failed(PrintFailure.Offline), pending: true)
                .Severity.Should().Be(PrintSeverity.None);
        }

        [Test]
        public void SaleFooter_PortProblemIsRed_ButOnlyBeforeAnyPrint()
        {
            PrinterStatusText.SaleFooter(true, "port hilang", null).Severity.Should().Be(PrintSeverity.Error);
            PrinterStatusText.SaleFooter(true, "port hilang", PrintOutcome.Confirmed().ForReceipt("K"))
                .Severity.Should().Be(PrintSeverity.Ok);
        }
    }
}
