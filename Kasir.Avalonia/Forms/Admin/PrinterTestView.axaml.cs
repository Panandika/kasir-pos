using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Kasir.Avalonia.Forms.Shared;
using Kasir.Avalonia.Infrastructure;
using Kasir.Avalonia.Navigation;
using Kasir.Avalonia.Utils;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Kasir.Services;
using Kasir.Utils;

namespace Kasir.Avalonia.Forms.Admin;

// The owner's tool at the store: change the receipt width / font / stop bits / status check,
// print the rulers and a sample receipt, print a long receipt, and find out which status
// read-back the printer cable can really use. Tests use the values on screen; Simpan stores
// them. Every action goes through the print queue, one job at a time with real receipts, and
// every handler turns a failure into a message on screen instead of letting it escape.
public partial class PrinterTestView : UserControl
{
    // How the screen builds the printer it tests. Replaced in tests, which have no hardware.
    public static Func<PrinterSettings, ReceiptPrinter> PrinterFactory { get; set; } =
        settings => new ReceiptPrinter(RawPrinterFactory.Create(settings));

    private const string ChooseFirstText = "Printer belum dipilih. Pilih dulu di Utility > Printer Config.";
    private const string CheckMethodIdleLabel = "Uji Metode (F8)";
    private const string CheckMethodStep2Label = "Langkah 2: printer MATI (F8)";

    private static readonly (string Label, ReceiptFont Value)[] Fonts =
    {
        ("Kecil (ESC ! 1, standar)", ReceiptFont.Small),
        ("Biasa (tanpa perintah huruf)", ReceiptFont.Normal),
    };

    private static readonly (string Label, int Value)[] StopBitOptions =
    {
        ("2 (standar Epson)", 2),
        ("1", 1),
    };

    private static readonly (string Label, PrinterStatusMethod Value)[] Methods =
    {
        ("Tidak ada: hasil cetak \"terkirim, periksa kertas\"", PrinterStatusMethod.None),
        ("Metode 1: balasan status printer (DLE EOT)", PrinterStatusMethod.DleEot),
        ("Metode 2: garis DSR", PrinterStatusMethod.Dsr),
    };

    private readonly ConfigRepository _config;
    private readonly PrinterSettings _stored;
    private bool _busy;
    // The check of a status method needs two readings: this one, taken with the printer on,
    // is kept until the printer-off reading arrives.
    private StatusProbeResult? _probeWithPrinterOn;

    public PrinterTestView()
    {
        InitializeComponent();
        _config = new ConfigRepository(DbConnection.GetConnection());
        _stored = PrinterSettings.Load(_config);

        CmbWidth.ItemsSource = Enumerable.Range(ReceiptBuilder.MinWidth, ReceiptBuilder.MaxWidth - ReceiptBuilder.MinWidth + 1)
            .Select(w => w.ToString()).ToArray();
        CmbFont.ItemsSource = Fonts.Select(f => f.Label).ToArray();
        CmbStopBits.ItemsSource = StopBitOptions.Select(o => o.Label).ToArray();
        CmbMethod.ItemsSource = Methods.Select(m => m.Label).ToArray();

        CmbWidth.SelectedIndex = _stored.Width - ReceiptBuilder.MinWidth;
        CmbFont.SelectedIndex = Array.FindIndex(Fonts, f => f.Value == _stored.Font);
        CmbStopBits.SelectedIndex = Array.FindIndex(StopBitOptions, o => o.Value == _stored.StopBits);
        CmbMethod.SelectedIndex = Array.FindIndex(Methods, m => m.Value == _stored.StatusMethod);

        LblCurrent.Text = DescribePrinter(_stored);
        LblResult.Text = "Cetak Tes (F5): mencetak penggaris selebar kolom dalam font biasa dan font kecil, lalu contoh struk. "
            + "Penggaris yang terpotong ke baris kedua berarti font itu muat lebih sedikit kolom: kecilkan lebar atau ganti font.\n"
            + "Tes Status (F6): menanyakan printer lewat kedua metode.\n"
            + "Cetak Panjang (F7): mencetak 150 baris bernomor; semua harus keluar utuh dan berurutan.\n"
            + "Uji Metode (F8): memeriksa metode mana yang benar-benar berubah saat printer dimatikan.";

        BtnPrintTest.Click += async (_, _) => await PrintTestAsync();
        BtnTestStatus.Click += async (_, _) => await TestStatusAsync();
        BtnLongPrint.Click += async (_, _) => await LongPrintAsync();
        BtnCheckMethod.Click += async (_, _) => await CheckMethodAsync();
        BtnSave.Click += (_, _) => Save();

        FooterStatus.RegisterDefault(StatusLabel, "F5=Cetak Tes  F6=Tes Status  F7=Cetak Panjang  F8=Uji Metode  F10=Simpan  Esc=Keluar");
        ViewShortcuts.AutoFocusOnAttach(this, CmbWidth);
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (KeyboardRouter.IsEscape(e)) { e.Handled = true; NavigationService.GoBack(); }
        else if (KeyboardRouter.IsF5(e)) { e.Handled = true; await PrintTestAsync(); }
        else if (KeyboardRouter.IsF6(e)) { e.Handled = true; await TestStatusAsync(); }
        else if (KeyboardRouter.IsF7(e)) { e.Handled = true; await LongPrintAsync(); }
        else if (KeyboardRouter.IsF8(e)) { e.Handled = true; await CheckMethodAsync(); }
        else if (KeyboardRouter.IsF10(e)) { e.Handled = true; Save(); }
    }

    // The stored printer (kind, name, baud) with the tuning values currently on screen.
    private PrinterSettings OnScreen()
    {
        var s = PrinterSettings.Load(_config);
        s.Width = CmbWidth.SelectedIndex >= 0 ? ReceiptBuilder.MinWidth + CmbWidth.SelectedIndex : s.Width;
        if (CmbFont.SelectedIndex >= 0) s.Font = Fonts[CmbFont.SelectedIndex].Value;
        if (CmbStopBits.SelectedIndex >= 0) s.StopBits = StopBitOptions[CmbStopBits.SelectedIndex].Value;
        if (CmbMethod.SelectedIndex >= 0) s.StatusMethod = Methods[CmbMethod.SelectedIndex].Value;
        return s;
    }

    // The speed and stop bits the port will really use, as the printer object resolves them
    // (an install with no printer kind saved falls back to its own speed, not the saved one).
    private static string DescribePrinter(PrinterSettings s)
    {
        if (string.IsNullOrEmpty(s.Name)) return ChooseFirstText;
        string line = RawPrinterFactory.Create(s) is SerialRawPrinter serial
            ? $"{serial.Baud} baud, {serial.StopBits} stop bit, tanpa paritas, 8 bit data"
            : "bukan port serial";
        return $"Printer: {s.Name} ({(string.IsNullOrEmpty(s.Kind) ? "otomatis" : s.Kind)}), {line}.";
    }

    private void Save()
    {
        try
        {
            OnScreen().SaveTuning(_config);
            // New width, font, stop bits or status method: the last print belongs to the old ones.
            LastPrintStatus.Current.Clear();
            LblResult.Text = "Pengaturan tersimpan. Struk berikutnya memakai pengaturan ini.";
            FooterStatus.Show(StatusLabel, "Pengaturan tersimpan.");
        }
        catch (Exception ex)
        {
            Fail("Save", ex);
        }
    }

    private void Fail(string source, Exception ex)
    {
        CrashLog.Write("PrinterTest." + source, ex);
        LblResult.Text = "Gagal: " + ex.Message;
    }

    // Runs one action at a time; a failure becomes a message here, never an escaped exception.
    private async Task RunAsync(string source, Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        try { await action(); }
        catch (Exception ex) { Fail(source, ex); }
        finally { _busy = false; }
    }

    private Task PrintTestAsync() => RunAsync("Print", async () =>
    {
        var settings = OnScreen();
        if (string.IsNullOrEmpty(settings.Name)) { LblResult.Text = ChooseFirstText; return; }

        LblResult.Text = "Mencetak...";
        LblCurrent.Text = DescribePrinter(settings);
        byte[] data = PrinterTestPage.Build(settings, _config.Get("store_name") ?? "TOKO", DateTime.Now);
        var printer = PrinterFactory(settings);
        var job = new PrintJob("Tes", () => printer.PrintWithOutcome(data),
            PrintTiming.JobBound(data.Length, settings.Baud), showInFooter: false, target: settings.Name);
        PrintOutcome outcome = await PrintQueue.Current.Enqueue(job);

        LblResult.Text = outcome.Message
            + (string.IsNullOrEmpty(outcome.Detail) ? "" : "\n" + outcome.Detail)
            + (outcome.DataSent
                ? "\nLihat kertas: kedua penggaris (font biasa dan font kecil) harus utuh satu baris dari | sampai |. Pilih font dan lebar yang muat, lalu Simpan (F10)."
                : "");
    });

    private Task LongPrintAsync() => RunAsync("LongPrint", async () =>
    {
        var settings = OnScreen();
        if (string.IsNullOrEmpty(settings.Name)) { LblResult.Text = ChooseFirstText; return; }

        LblResult.Text = "Mencetak 150 baris...";
        LblCurrent.Text = DescribePrinter(settings);
        byte[] data = PrinterTestPage.BuildLongPrint(settings);
        var printer = PrinterFactory(settings);
        var job = new PrintJob("Cetak panjang", () => printer.PrintWithOutcome(data),
            PrintTiming.JobBound(data.Length, settings.Baud), showInFooter: false, target: settings.Name);
        var clock = Stopwatch.StartNew();
        PrintOutcome outcome = await PrintQueue.Current.Enqueue(job);

        LblResult.Text = outcome.Message
            + (string.IsNullOrEmpty(outcome.Detail) ? "" : "\n" + outcome.Detail)
            + (outcome.DataSent
                ? $"\nWaktu kirim: {clock.Elapsed.TotalSeconds:0.#} detik."
                  + "\nLihat kertas: harus ada baris 001 sampai 150 berurutan, tidak ada yang hilang atau rusak, dan di akhir tulisan SELESAI. "
                  + "Kalau ada baris hilang atau rusak, printer tidak mengikuti kecepatan kabel dan struk panjang bisa rusak: catat dan beritahu pemilik."
                : "");
    });

    // One status read of the printer, through the print queue. Result is null when the
    // printer cannot read status back at all; the outcome says whether the read ran.
    private static async Task<(StatusProbeResult? Result, PrintOutcome Outcome)> ProbeAsync(PrinterSettings settings)
    {
        var printer = PrinterFactory(settings);
        var box = new StatusProbeResult?[1];
        var job = new PrintJob("Status", () => { box[0] = printer.ProbeStatus(); return PrintOutcome.SentUnconfirmed(); },
            PrintTiming.JobBound(0, settings.Baud), showInFooter: false, target: settings.Name);
        PrintOutcome outcome = await PrintQueue.Current.Enqueue(job);
        return (outcome.IsFailure ? null : box[0], outcome);
    }

    private static string ProbeFailureText(PrintOutcome outcome) =>
        "Status tidak bisa dibaca: " + PrintOutcome.FailureReason(outcome.Failure)
        + (string.IsNullOrEmpty(outcome.Detail) ? "" : "\n" + outcome.Detail);

    private Task TestStatusAsync() => RunAsync("Status", async () =>
    {
        var settings = OnScreen();
        if (string.IsNullOrEmpty(settings.Name)) { LblResult.Text = ChooseFirstText; return; }

        LblResult.Text = "Menanyakan status printer...";
        LblCurrent.Text = DescribePrinter(settings);
        var (result, outcome) = await ProbeAsync(settings);
        LblResult.Text = outcome.IsFailure
            ? ProbeFailureText(outcome)
            : string.Join("\n", StatusProbeText.Describe(result));
    });

    // Two presses of F8. First with the printer on, then with it off: a method is only worth
    // choosing if its answer changes. A method that keeps saying "siap" with the printer off
    // would show a good printer that is not there.
    private Task CheckMethodAsync() => RunAsync("Method", async () =>
    {
        var settings = OnScreen();
        if (string.IsNullOrEmpty(settings.Name)) { LblResult.Text = ChooseFirstText; return; }
        LblCurrent.Text = DescribePrinter(settings);

        if (_probeWithPrinterOn == null)
        {
            LblResult.Text = "Langkah 1: printer harus NYALA. Menanyakan status...";
            var (on, outcome) = await ProbeAsync(settings);
            if (outcome.IsFailure) { LblResult.Text = ProbeFailureText(outcome); return; }
            if (on == null || on.PortProblem != null)
            {
                LblResult.Text = string.Join("\n", StatusProbeText.Describe(on));
                return;
            }

            bool anyReady = on.DleEot.Kind == PrinterReadingKind.Ready || on.Dsr.Kind == PrinterReadingKind.Ready;
            if (!anyReady)
            {
                LblResult.Text = string.Join("\n", StatusProbeText.Describe(on))
                    + "\nSaat printer NYALA tidak ada metode yang menjawab \"siap\". Pastikan printer menyala dan berisi kertas, lalu tekan F8 lagi dari awal.";
                return;
            }

            _probeWithPrinterOn = on;
            BtnCheckMethod.Content = CheckMethodStep2Label;
            LblResult.Text = "Langkah 1 selesai (printer nyala):\n" + string.Join("\n", StatusProbeText.Describe(on).Take(2))
                + "\n\nLangkah 2: MATIKAN printer sekarang, tunggu 3 detik, lalu tekan F8 lagi.";
            return;
        }

        LblResult.Text = "Langkah 2: printer harus MATI. Menanyakan status...";
        var (off, offOutcome) = await ProbeAsync(settings);
        if (offOutcome.IsFailure) { LblResult.Text = ProbeFailureText(offOutcome) + "\nTekan F8 untuk mengulang langkah 2, atau Esc untuk keluar."; return; }

        var on1 = _probeWithPrinterOn;
        _probeWithPrinterOn = null;
        BtnCheckMethod.Content = CheckMethodIdleLabel;

        var one = MethodCheck.Evaluate(PrinterStatusMethod.DleEot, on1, off);
        var two = MethodCheck.Evaluate(PrinterStatusMethod.Dsr, on1, off);
        string advice = one.Verdict == MethodVerdict.Usable || two.Verdict == MethodVerdict.Usable
            ? "\n\nNyalakan printer lagi. Di \"Cek hasil cetak\" pilih hanya metode yang bisa dipilih, lalu Simpan (F10)."
            : "\n\nNyalakan printer lagi. Tidak ada metode yang bisa dipilih: pilih \"Tidak ada\" (hasil cetak hanya \"terkirim, periksa kertas\").";
        LblResult.Text = one.Text + "\n" + two.Text + advice;
    });
}
