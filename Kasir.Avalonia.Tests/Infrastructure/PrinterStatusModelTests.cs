using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using Kasir.Avalonia.Infrastructure;
using Kasir.Hardware;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Infrastructure;

// The shell badge never shows a tick because a port exists; the tick belongs to a print the
// printer confirmed. A failed print turns the badge red until the next print goes out.
[TestFixture]
[NonParallelizable]
public class PrinterStatusModelTests
{
    private sealed class ReachablePrinter : IRawPrinter
    {
        public bool Reachable { get; init; } = true;
        public string? LastError => null;
        public bool Send(byte[] data) => true;
        public bool IsReachable() => Reachable;
    }

    // Restarting the poll runs it at once, so tests can move the port in and out of sight.
    private static void SetPort(PortCheck wanted)
    {
        PrinterStatusModel.Current.Start(() => new ReceiptPrinter(new ReachablePrinter { Reachable = wanted == PortCheck.Present }));
        var sw = Stopwatch.StartNew();
        while (PrinterStatusModel.Current.Port != wanted && sw.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(20);
        Assert.That(PrinterStatusModel.Current.Port, Is.EqualTo(wanted));
    }

    [SetUp]
    public void SetUp()
    {
        LastPrintStatus.Current.Clear();
        PrinterStatusModel.Current.Start(() => new ReceiptPrinter(new ReachablePrinter()));
        var sw = Stopwatch.StartNew();
        while (PrinterStatusModel.Current.Port != PortCheck.Present && sw.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(20);
        Assert.That(PrinterStatusModel.Current.Port, Is.EqualTo(PortCheck.Present), "precondition: the poll saw the port");
    }

    [TearDown]
    public void TearDown()
    {
        PrinterStatusModel.Current.Stop();
        LastPrintStatus.Current.Clear();
    }

    [Test]
    public void PortExists_NothingPrintedYet_IsNotATick()
    {
        var m = PrinterStatusModel.Current;

        Assert.That(m.DisplayText, Is.EqualTo("Printer: belum dicoba"));
        Assert.That(m.DisplayText, Does.Not.Contain("✓"));
    }

    [Test]
    public void ConfirmedPrint_ShowsTheTick()
    {
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));

        Assert.That(PrinterStatusModel.Current.DisplayText, Is.EqualTo("Printer ✓"));
    }

    [Test]
    public void SentButUnconfirmed_IsNotATick()
    {
        LastPrintStatus.Current.Record(PrintOutcome.SentUnconfirmed().ForReceipt("KLR-01-0001"));

        Assert.That(PrinterStatusModel.Current.DisplayText, Is.EqualTo("Printer: terkirim"));
    }

    [Test]
    public void FailedPrint_TurnsTheBadgeRed_UntilALaterPrintGoesOut()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.Failed(PrintFailure.PaperOut).ForReceipt("KLR-01-0001"));
        Assert.That(m.DisplayText, Is.EqualTo("Printer: struk gagal"));
        Assert.That(m.ShowDot, Is.True);

        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0002"));
        Assert.That(m.DisplayText, Is.EqualTo("Printer ✓"));
    }

    [Test]
    public void RecordingAPrint_RaisesPropertyChanged_SoTheBadgeRedraws()
    {
        var changed = new List<string?>();
        PropertyChangedEventHandler handler = (_, e) => changed.Add(e.PropertyName);
        PrinterStatusModel.Current.PropertyChanged += handler;
        try { LastPrintStatus.Current.Record(PrintOutcome.Failed(PrintFailure.Offline)); }
        finally { PrinterStatusModel.Current.PropertyChanged -= handler; }

        Assert.That(changed, Does.Contain("DisplayText"));
        Assert.That(changed, Does.Contain("DotBrush"));
    }

    // A printer that dropped off and came back may be another printer, or off: the tick is
    // not shown again until a new print is confirmed.
    [Test]
    public void ATickEarnedBeforeThePortWentMissing_IsNotShownAgainWhenThePortReturns()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));
        Assert.That(m.DisplayText, Is.EqualTo("Printer ✓"));

        SetPort(PortCheck.Missing);
        Assert.That(m.DisplayText, Is.EqualTo("Printer offline"));

        SetPort(PortCheck.Present);
        Assert.That(m.DisplayText, Is.EqualTo("Printer: belum dicoba"));
        Assert.That(m.DisplayText, Does.Not.Contain("✓"));
        Assert.That(m.ToolTip, Does.Contain("terputus"));
    }

    [Test]
    public void AfterThePortReturns_ANewConfirmedPrint_ShowsTheTickAgain()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));
        SetPort(PortCheck.Missing);
        SetPort(PortCheck.Present);

        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0002"));

        Assert.That(m.DisplayText, Is.EqualTo("Printer ✓"));
    }

    [Test]
    public void ASentButUnconfirmedPrint_IsAlsoWithdrawnByAPortLoss()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.SentUnconfirmed().ForReceipt("KLR-01-0001"));
        Assert.That(m.DisplayText, Is.EqualTo("Printer: terkirim"));

        SetPort(PortCheck.Missing);
        SetPort(PortCheck.Present);

        Assert.That(m.DisplayText, Is.EqualTo("Printer: belum dicoba"));
    }

    [Test]
    public void AFailedPrint_StaysRed_AcrossAPortLossAndReturn()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.Failed(PrintFailure.PaperOut).ForReceipt("KLR-01-0001"));

        SetPort(PortCheck.Missing);
        SetPort(PortCheck.Present);

        Assert.That(m.DisplayText, Is.EqualTo("Printer: struk gagal"));
    }

    [Test]
    public void SavingThePrinterSettings_ClearsTheLastPrint_SoNoOldTickRemains()
    {
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));

        LastPrintStatus.Current.Clear();

        Assert.That(PrinterStatusModel.Current.DisplayText, Is.EqualTo("Printer: belum dicoba"));
    }

    [Test]
    public void WhileAReceiptIsGoingOut_TheBadgeSaysSo_AndTheNewResultReplacesItWhenItEnds()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));

        LastPrintStatus.Current.BeginPending();
        Assert.That(m.DisplayText, Is.EqualTo("Printer: mencetak..."));
        Assert.That(m.ToolTip, Does.Contain("sedang dikirim"));

        LastPrintStatus.Current.CompletePending(PrintOutcome.Confirmed().ForReceipt("KLR-01-0002"));
        Assert.That(m.DisplayText, Is.EqualTo("Printer ✓"));
    }

    // A rush of sales must not keep an earlier failure out of sight behind "mencetak...".
    [Test]
    public void WhileAReceiptIsGoingOut_AfterAFailure_TheBadgeStaysRed_AndSaysBoth()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.Failed(PrintFailure.Offline).ForReceipt("KLR-01-0001"));

        LastPrintStatus.Current.BeginPending();

        Assert.That(m.DisplayText, Is.EqualTo("Printer: mencetak... (sebelumnya bermasalah)"));
        Assert.That(m.ShowDot, Is.True);
        Assert.That(m.ToolTip, Does.StartWith("Struk sedang dikirim ke printer.").And.Contain("TIDAK sampai"));

        LastPrintStatus.Current.CompletePending(PrintOutcome.Confirmed().ForReceipt("KLR-01-0002"));
        Assert.That(m.DisplayText, Is.EqualTo("Printer ✓"));
    }

    [Test]
    public void AReceiptThatMayHaveReachedThePrinter_IsNotCalledFailed_OnTheBadgeOrItsTooltip()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.Failed(PrintFailure.NotResponding).ForReceipt("KLR-01-0001"));

        Assert.That(m.DisplayText, Is.EqualTo("Printer: struk mungkin gagal"));
        Assert.That(m.ToolTip, Is.EqualTo("Tidak diketahui apakah struk terakhir sampai ke printer. Periksa kertas sebelum cetak ulang."));
        Assert.That(m.ShowDot, Is.True);
    }

    [Test]
    public void TheTickTooltip_SaysReadyNotPrinted()
    {
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));

        Assert.That(PrinterStatusModel.Current.ToolTip, Does.Contain("belum menjamin"));
        Assert.That(PrinterStatusModel.Current.ToolTip, Does.Not.Contain("sudah tercetak"));
    }

    [Test]
    public void AReportedPaperProblem_ShowsRedWithTheProblemNamed()
    {
        var m = PrinterStatusModel.Current;
        LastPrintStatus.Current.Record(PrintOutcome.SentWithProblem(PrintFailure.PaperOut).ForReceipt("KLR-01-0001"));

        Assert.That(m.DisplayText, Is.EqualTo("Printer: kertas habis"));
        Assert.That(m.ShowDot, Is.True);
    }
}
