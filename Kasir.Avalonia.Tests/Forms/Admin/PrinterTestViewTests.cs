using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Kasir.Avalonia.Forms.Admin;
using Kasir.Avalonia.Navigation;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Forms.Admin;

// The owner's printer test screen: shows the stored settings, saves changes under the same
// config keys the receipt printer reads, and says in plain Indonesian what happened when a
// print or status test cannot reach a printer.
[TestFixture]
[NonParallelizable]
public class PrinterTestViewTests
{
    private static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    private ShellWindow _window = null!;
    private PrinterTestView _view = null!;
    private ConfigRepository _config = null!;
    private static readonly Func<PrinterSettings, ReceiptPrinter> DefaultFactory = PrinterTestView.PrinterFactory;

    // A printer that answers status questions as scripted and keeps what it is sent, so the
    // guided checks can be walked through without hardware.
    private sealed class ScriptedPrinter : IRawPrinter, IConfirmingPrinter
    {
        public Queue<StatusProbeResult> Probes { get; } = new();
        public List<byte[]> Sent { get; } = new();
        public string? LastError => null;
        public bool IsReachable() => true;
        public bool Send(byte[] data) { lock (Sent) Sent.Add(data); return true; }
        public PrintOutcome SendAndConfirm(byte[] data) { Send(data); return PrintOutcome.Confirmed(); }
        public PrintOutcome SendOnly(byte[] data) { Send(data); return PrintOutcome.SentUnconfirmed(); }
        public StatusProbeResult Probe() { lock (Probes) return Probes.Dequeue(); }
    }

    private static PrinterStatusReading Reading(PrinterStatusMethod method, PrinterReadingKind kind) =>
        new(method, kind, PrintFailure.None, false, "x");

    private static StatusProbeResult Probe(PrinterReadingKind dle, PrinterReadingKind dsr) =>
        new(null, Reading(PrinterStatusMethod.DleEot, dle), Reading(PrinterStatusMethod.Dsr, dsr));

    private ScriptedPrinter UseScriptedPrinter()
    {
        var printer = new ScriptedPrinter();
        PrinterTestView.PrinterFactory = _ => new ReceiptPrinter(printer);
        return printer;
    }

    private Button Btn(string name) => _view.FindControl<Button>(name)!;

    [TearDown]
    public void TearDown()
    {
        PrinterTestView.PrinterFactory = DefaultFactory;
        LastPrintStatus.Current.Clear();
        _window?.Close();
        ResetDbConnection();
    }

    private static void ResetDbConnection()
    {
        DbConnection.CloseConnection();
        SqliteConnection.ClearAllPools();
        typeof(DbConnection).GetProperty(nameof(DbConnection.IsInitialized))!.SetValue(null, false);
        typeof(DbConnection).GetField("_uiThreadId", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, 0);
        DbConnection.FirstRunHandler = null;
        if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
    }

    private static void Pump()
    {
        for (int i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
    }

    private void Press(Key key)
    {
        _window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
    }

    // Opens a fresh database, applies the stored settings, then opens the screen.
    private void Open(params (string Key, string Value)[] stored)
    {
        ResetDbConnection();
        _window = new ShellWindow();
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        DbConnection.FirstRunHandler = () => new FirstRunResult { Choice = "seed" };
        DbConnection.InitializeDatabase();
        _config = new ConfigRepository(DbConnection.GetConnection());
        // The seed ships with a printer name on some builds; start from a known blank slate.
        _config.Set("printer_kind", "");
        _config.Set("printer_name", "");
        foreach (var (key, value) in stored) _config.Set(key, value);
        _view = new PrinterTestView();
        NavigationService.Navigate(_view);
        Pump();
    }

    private ComboBox Combo(string name) => _view.FindControl<ComboBox>(name)!;
    private string Result => _view.FindControl<TextBlock>("LblResult")!.Text!;

    // Print and status tests run on a worker thread; wait for the screen to leave "busy" text.
    private string WaitForResult(string busyText)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && Result == busyText)
        {
            Pump();
            Thread.Sleep(20);
        }
        Pump();
        return Result;
    }

    [AvaloniaTest]
    public void FreshDatabase_ShowsTheDesignDefaults()
    {
        Open();

        Assert.That(Combo("CmbWidth").SelectedItem, Is.EqualTo("40"));
        Assert.That(Combo("CmbFont").SelectedIndex, Is.EqualTo(0), "small font is the default");
        Assert.That((string)Combo("CmbStopBits").SelectedItem!, Does.StartWith("2"), "2 stop bits by default");
        Assert.That((string)Combo("CmbMethod").SelectedItem!, Does.StartWith("Tidak ada"), "no status check by default");
    }

    [AvaloniaTest]
    public void StoredSettings_AreShownOnTheScreen()
    {
        Open(("receipt_width", "36"), ("receipt_font", "normal"), ("printer_stop_bits", "1"), ("printer_status_method", "dsr"));

        Assert.That(Combo("CmbWidth").SelectedItem, Is.EqualTo("36"));
        Assert.That(Combo("CmbFont").SelectedIndex, Is.EqualTo(1));
        Assert.That((string)Combo("CmbStopBits").SelectedItem!, Is.EqualTo("1"));
        Assert.That((string)Combo("CmbMethod").SelectedItem!, Does.StartWith("Metode 2"));
    }

    [AvaloniaTest]
    public void Simpan_WritesTheChosenValuesUnderTheKeysThePrinterReads()
    {
        Open();
        Combo("CmbWidth").SelectedIndex = 48 - 32;
        Combo("CmbFont").SelectedIndex = 1;
        Combo("CmbStopBits").SelectedIndex = 1;
        Combo("CmbMethod").SelectedIndex = 1;

        Press(Key.F10);

        Assert.That(_config.Get("receipt_width"), Is.EqualTo("48"));
        Assert.That(_config.Get("receipt_font"), Is.EqualTo("normal"));
        Assert.That(_config.Get("printer_stop_bits"), Is.EqualTo("1"));
        Assert.That(_config.Get("printer_status_method"), Is.EqualTo("dle_eot"));
        Assert.That(Result, Does.Contain("tersimpan"));
    }

    [AvaloniaTest]
    public void CetakTes_WithoutAPrinter_SaysToChooseOneFirst()
    {
        Open();

        Press(Key.F5);

        Assert.That(Result, Does.Contain("Printer belum dipilih"));
    }

    [AvaloniaTest]
    public void CetakTes_PortMissing_SaysThePrintDidNotHappen_AndWhy()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));

        Press(Key.F5);

        string result = WaitForResult("Mencetak...");
        Assert.That(result, Does.StartWith("Struk TIDAK tercetak: port printer tidak ditemukan"));
        Assert.That(result, Does.Not.Contain("tercetak\n").And.Not.Contain("Struk tercetak"));
    }

    [AvaloniaTest]
    public void TesStatus_PortMissing_ExplainsThePortProblem()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));

        Press(Key.F6);

        string result = WaitForResult("Menanyakan status printer...");
        Assert.That(result, Does.Contain("Port printer tidak bisa dipakai: port printer tidak ditemukan"));
    }

    // With a printer chosen the print really runs (it is not the early "choose a printer"
    // return), and what is on screen is still not stored.
    [AvaloniaTest]
    public void CetakTes_WithAPrinterChosen_RunsThePrint_AndDoesNotChangeTheSavedSettings()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        Combo("CmbWidth").SelectedIndex = 0; // 32 on screen, not saved
        Combo("CmbFont").SelectedIndex = 1;

        Press(Key.F5);
        string result = WaitForResult("Mencetak...");

        Assert.That(result, Does.StartWith("Struk TIDAK tercetak"), "the print path ran and reported");
        Assert.That(_config.Get("receipt_width"), Is.Not.EqualTo("32"));
        Assert.That(_config.Get("receipt_font"), Is.Not.EqualTo("normal"));
    }

    [AvaloniaTest]
    public void CetakTes_SendsBothRulersAndTheSampleReceipt_AndTellsWhatToLookFor()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        var printer = UseScriptedPrinter();

        Press(Key.F5);
        string result = WaitForResult("Mencetak...");

        string text = Encoding.GetEncoding(437).GetString(printer.Sent.Single());
        Assert.That(text, Does.Contain("Font biasa:").And.Contain("Font kecil:").And.Contain("TES PRINTER"));
        Assert.That(result, Does.StartWith("Struk diterima printer"));
        Assert.That(result, Does.Contain("kedua penggaris"));
    }

    // The screen says the speed the port will really use, not just what is stored: an
    // install with no printer kind saved falls back to its own speed.
    [AvaloniaTest]
    public void TheScreen_ShowsTheBaudAndStopBitsActuallyUsed()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"), ("printer_baud", "19200"), ("printer_stop_bits", "1"));
        Assert.That(_view.FindControl<TextBlock>("LblCurrent")!.Text, Does.Contain("19200 baud, 1 stop bit"));

        Open(("printer_kind", ""), ("printer_name", "COM98"), ("printer_baud", "9600"));
        Assert.That(_view.FindControl<TextBlock>("LblCurrent")!.Text, Does.Contain("115200 baud"),
            "no printer kind saved: the legacy serial speed is what is used");
    }

    // ── Long print ────────────────────────────────────────────────

    [AvaloniaTest]
    public void CetakPanjang_SendsAboutAHundredAndFiftyNumberedLines_AndSaysWhatToCheck()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        var printer = UseScriptedPrinter();

        Press(Key.F7);
        string result = WaitForResult("Mencetak 150 baris...");

        string text = Encoding.GetEncoding(437).GetString(printer.Sent.Single());
        Assert.That(text, Does.Contain("001 ").And.Contain("150 ").And.Contain("SELESAI"));
        Assert.That(result, Does.Contain("Waktu kirim:").And.Contain("001 sampai 150"));
    }

    [AvaloniaTest]
    public void CetakPanjang_PortMissing_SaysItDidNotPrint()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));

        Press(Key.F7);

        Assert.That(WaitForResult("Mencetak 150 baris..."), Does.StartWith("Struk TIDAK tercetak: port printer tidak ditemukan"));
    }

    [AvaloniaTest]
    public void CetakPanjang_WithoutAPrinter_SaysToChooseOneFirst()
    {
        Open();

        Press(Key.F7);

        Assert.That(Result, Does.Contain("Printer belum dipilih"));
    }

    // ── Guided check of a status method ───────────────────────────

    private string WaitForChange(string busyPrefix)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && Result.StartsWith(busyPrefix))
        {
            Pump();
            Thread.Sleep(20);
        }
        Pump();
        return Result;
    }

    [AvaloniaTest]
    public void UjiMetode_TwoPresses_ReadyWhenOn_ThenOneMethodChangesAndOneStaysReady()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        var printer = UseScriptedPrinter();
        printer.Probes.Enqueue(Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready));
        printer.Probes.Enqueue(Probe(PrinterReadingKind.NoAnswer, PrinterReadingKind.Ready));

        Press(Key.F8);
        string step1 = WaitForChange("Langkah 1: printer harus NYALA");

        Assert.That(step1, Does.Contain("Langkah 1 selesai").And.Contain("MATIKAN printer"));
        Assert.That(Btn("BtnCheckMethod").Content, Is.EqualTo("Langkah 2: printer MATI (F8)"));

        Press(Key.F8);
        string verdict = WaitForChange("Langkah 2: printer harus MATI");

        Assert.That(verdict, Does.Contain("Metode 1 berubah").And.Contain("bisa dipilih"));
        Assert.That(verdict, Does.Contain("Metode 2 tetap bilang \"siap\" saat printer MATI").And.Contain("JANGAN dipilih"));
        Assert.That(Btn("BtnCheckMethod").Content, Is.EqualTo("Uji Metode (F8)"), "ready for a new run");
    }

    [AvaloniaTest]
    public void UjiMetode_NothingAnswersWithThePrinterOn_AsksToStartOver_AndDoesNotAdvance()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        var printer = UseScriptedPrinter();
        printer.Probes.Enqueue(Probe(PrinterReadingKind.NoAnswer, PrinterReadingKind.NotReady));

        Press(Key.F8);
        string result = WaitForChange("Langkah 1: printer harus NYALA");

        Assert.That(result, Does.Contain("tidak ada metode yang menjawab \"siap\"").And.Contain("tekan F8 lagi dari awal"));
        Assert.That(Btn("BtnCheckMethod").Content, Is.EqualTo("Uji Metode (F8)"));
    }

    [AvaloniaTest]
    public void UjiMetode_PortMissing_NamesTheProblem()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));

        Press(Key.F8);
        string result = WaitForChange("Langkah 1: printer harus NYALA");

        Assert.That(result, Does.Contain("Port printer tidak bisa dipakai: port printer tidak ditemukan"));
        Assert.That(Btn("BtnCheckMethod").Content, Is.EqualTo("Uji Metode (F8)"));
    }

    [AvaloniaTest]
    public void UjiMetode_NeitherMethodChanges_AdvisesChoosingNone()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        var printer = UseScriptedPrinter();
        printer.Probes.Enqueue(Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready));
        printer.Probes.Enqueue(Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready));

        Press(Key.F8);
        WaitForChange("Langkah 1: printer harus NYALA");
        Press(Key.F8);
        string verdict = WaitForChange("Langkah 2: printer harus MATI");

        Assert.That(verdict, Does.Contain("Tidak ada metode yang bisa dipilih").And.Contain("\"Tidak ada\""));
    }

    // ── Guards ────────────────────────────────────────────────────

    // A failure inside a handler becomes a message on screen, and the screen works afterwards.
    [AvaloniaTest]
    public void AFailureInsideAHandler_ShowsAMessage_AndTheScreenKeepsWorking()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        PrinterTestView.PrinterFactory = _ => throw new InvalidOperationException("boom");

        Assert.DoesNotThrow(() => Press(Key.F5));
        Assert.That(WaitForResult("Mencetak..."), Is.EqualTo("Gagal: boom"));

        var printer = UseScriptedPrinter();
        Press(Key.F5);
        Assert.That(WaitForResult("Mencetak..."), Does.StartWith("Struk diterima printer"), "not stuck busy");
        Assert.That(printer.Sent, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public void Simpan_ClearsTheLastPrint_BecauseItBelongsToTheOldSettings()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));

        Press(Key.F10);

        Assert.That(LastPrintStatus.Current.Last, Is.Null);
    }

    [AvaloniaTest]
    public void TesTanpaSimpan_LeavesTheLastPrintAlone()
    {
        Open(("printer_kind", "serial"), ("printer_name", "COM98"));
        UseScriptedPrinter();
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));

        Press(Key.F5);
        WaitForResult("Mencetak...");

        Assert.That(LastPrintStatus.Current.Last?.Reference, Is.EqualTo("KLR-01-0001"), "a test print is not a receipt");
    }
}
