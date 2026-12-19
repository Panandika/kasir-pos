using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Kasir.Utils;
using Kasir.Avalonia.Forms.Shared;
using Kasir.Avalonia.Navigation;
using Kasir.Avalonia.Utils;

namespace Kasir.Avalonia.Forms.Admin;

public partial class PrinterConfigView : UserControl
{
    private readonly ConfigRepository _configRepo;

    // True from the moment a test is started until its message has been closed, so a second
    // click cannot start another job or stack another message on the first.
    private bool _testBusy;

    private record KindOption(string Label, string Value);

    private static readonly KindOption[] Kinds =
    {
        new("Windows Printer (driver Windows)", "windows"),
        new("Serial (COM port)", "serial"),
        new("Device File (LPT, /dev/usb/lp0)", "device_file"),
    };

    public PrinterConfigView()
    {
        InitializeComponent();
        _configRepo = new ConfigRepository(DbConnection.GetConnection());

        CmbKind.ItemsSource = Kinds.Select(k => k.Label).ToArray();
        CmbBaud.ItemsSource = PrinterDiscovery.CommonBaudRates.Select(b => b.ToString()).ToArray();

        LoadSavedConfig();

        CmbKind.SelectionChanged += (_, _) => OnKindChanged();
        BtnRefresh.Click += (_, _) => RepopulateNames();
        BtnTestPrint.Click += async (_, _) => await OnTestPrint();
        BtnTestDrawer.Click += async (_, _) => await OnTestDrawer();
        BtnSave.Click += async (_, _) => await OnSave();
        BtnPrinterTest.Click += (_, _) => OpenPrinterTest();

        FooterStatus.RegisterDefault(StatusLabel, "Printer Config — Test Print, Test Drawer, Simpan, F4=Uji Printer — Esc=Keluar");
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (KeyboardRouter.IsEscape(e)) { e.Handled = true; NavigationService.GoBack(); }
        else if (KeyboardRouter.IsF4(e)) { e.Handled = true; OpenPrinterTest(); }
    }

    private static void OpenPrinterTest() => NavigationService.Navigate(new PrinterTestView());

    private void LoadSavedConfig()
    {
        string savedKind = _configRepo.Get("printer_kind") ?? "";
        string savedName = _configRepo.Get("printer_name") ?? "";
        string savedBaud = _configRepo.Get("printer_baud") ?? RawPrinterFactory.DefaultBaud.ToString();

        // Map saved kind → dropdown index. Empty/unknown → infer from name (legacy installs).
        int idx = System.Array.FindIndex(Kinds, k => k.Value == savedKind);
        if (idx < 0) idx = InferKindIndex(savedName);
        CmbKind.SelectedIndex = idx;

        RepopulateNames();
        if (!string.IsNullOrEmpty(savedName)) CmbName.SelectedItem = savedName;
        CmbName.Text = savedName;

        int baudIdx = System.Array.FindIndex(PrinterDiscovery.CommonBaudRates, b => b.ToString() == savedBaud);
        CmbBaud.SelectedIndex = baudIdx >= 0 ? baudIdx : System.Array.IndexOf(PrinterDiscovery.CommonBaudRates, RawPrinterFactory.DefaultBaud);
    }

    private static int InferKindIndex(string name)
    {
        if (string.IsNullOrEmpty(name)) return 0; // default Windows
        if (name.StartsWith("LPT", System.StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("/dev/usb", System.StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.StartsWith("COM", System.StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("/dev/tty", System.StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("/dev/cu", System.StringComparison.OrdinalIgnoreCase)) return 1;
        return 0; // anything else → assume Windows queue name
    }

    private void OnKindChanged()
    {
        BaudRow.IsVisible = SelectedKind() == "serial";
        RepopulateNames();
    }

    private string SelectedKind()
    {
        int i = CmbKind.SelectedIndex;
        return (i >= 0 && i < Kinds.Length) ? Kinds[i].Value : "windows";
    }

    private void RepopulateNames()
    {
        string kind = SelectedKind();
        string keep = CmbName.Text ?? "";

        switch (kind)
        {
            case "windows":
                CmbName.ItemsSource = PrinterDiscovery.EnumerateWindowsPrinters().ToArray();
                break;
            case "serial":
                CmbName.ItemsSource = PrinterDiscovery.EnumerateSerialPorts().ToArray();
                break;
            default:
                CmbName.ItemsSource = System.Array.Empty<string>();
                break;
        }
        if (!string.IsNullOrEmpty(keep)) CmbName.Text = keep;
    }

    private int SelectedBaud()
    {
        int i = CmbBaud.SelectedIndex;
        return (i >= 0 && i < PrinterDiscovery.CommonBaudRates.Length)
            ? PrinterDiscovery.CommonBaudRates[i]
            : RawPrinterFactory.DefaultBaud;
    }

    private string CurrentName() => (CmbName.Text ?? "").Trim();

    // Both tests and the save below keep the screen alive whatever the printer or the
    // database does: a failure becomes a message, never an exception out of the handler.
    private async Task OnTestPrint()
    {
        if (_testBusy) return;
        _testBusy = true;
        try
        {
            string name = CurrentName();
            if (string.IsNullOrEmpty(name))
            {
                await MsgBox.Show(NavigationService.Owner, "Pilih printer / port dulu.");
                return;
            }
            // The printer picked on this screen (not yet saved) with the saved receipt tuning.
            var settings = PrinterSettings.Load(_configRepo);
            settings.Kind = SelectedKind();
            settings.Name = name;
            settings.Baud = SelectedBaud();
            byte[] data = PrinterTestPage.Build(settings, _configRepo.Get("store_name") ?? "TEST STORE", System.DateTime.Now);
            var printer = new ReceiptPrinter(RawPrinterFactory.Create(settings));
            var job = new PrintJob("Tes", () => printer.PrintWithOutcome(data),
                PrintTiming.JobBound(data.Length, settings.Baud), showInFooter: false, target: settings.Name);
            PrintOutcome outcome = await PrintQueue.Current.Enqueue(job);
            await MsgBox.Show(NavigationService.Owner, outcome.Message
                + (string.IsNullOrEmpty(outcome.Detail) ? "" : "\n" + outcome.Detail));
        }
        catch (System.Exception ex)
        {
            CrashLog.Write("PrinterConfig.TestPrint", ex);
            await MsgBox.Show(NavigationService.Owner, "Gagal: " + ex.Message);
        }
        finally
        {
            _testBusy = false;
        }
    }

    private async Task OnTestDrawer()
    {
        if (_testBusy) return;
        _testBusy = true;
        try
        {
            string name = CurrentName();
            if (string.IsNullOrEmpty(name))
            {
                await MsgBox.Show(NavigationService.Owner, "Pilih printer / port dulu.");
                return;
            }
            var drawerSettings = PrinterSettings.Load(_configRepo);
            drawerSettings.Kind = SelectedKind();
            drawerSettings.Name = name;
            drawerSettings.Baud = SelectedBaud();
            var drawer = new CashDrawer(RawPrinterFactory.Create(drawerSettings));
            var job = new PrintJob("Laci", drawer.OpenWithOutcome,
                PrintTiming.JobBound(EscPosCommands.KickDrawerPin0.Length, drawerSettings.Baud), showInFooter: false,
                target: drawerSettings.Name);
            PrintOutcome outcome = await PrintQueue.Current.Enqueue(job);
            await MsgBox.Show(NavigationService.Owner, outcome.DataSent
                ? "Perintah laci dikirim!"
                : (outcome.IsOutcomeUnknown ? "Laci mungkin gagal: " : "Laci gagal: ") + PrintOutcome.FailureReason(outcome.Failure)
                    + (string.IsNullOrEmpty(outcome.Detail) ? "" : "\n" + outcome.Detail));
        }
        catch (System.Exception ex)
        {
            CrashLog.Write("PrinterConfig.TestDrawer", ex);
            await MsgBox.Show(NavigationService.Owner, "Gagal: " + ex.Message);
        }
        finally
        {
            _testBusy = false;
        }
    }

    private async Task OnSave()
    {
        try
        {
            _configRepo.Set("printer_kind", SelectedKind());
            _configRepo.Set("printer_name", CurrentName());
            _configRepo.Set("printer_baud", SelectedBaud().ToString());
            // Another printer or port: what the last print said no longer applies to it.
            LastPrintStatus.Current.Clear();
            await MsgBox.Show(NavigationService.Owner, "Konfigurasi printer tersimpan.");
        }
        catch (System.Exception ex)
        {
            CrashLog.Write("PrinterConfig.Save", ex);
            await MsgBox.Show(NavigationService.Owner, "Gagal menyimpan: " + ex.Message);
        }
    }

    private void SetStatus(string t) => FooterStatus.Show(StatusLabel, t);
}
