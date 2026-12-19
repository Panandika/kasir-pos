using System;
using System.IO;
using System.Reflection;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Kasir.Avalonia.Forms.Admin;
using Kasir.Avalonia.Forms.Shared;
using Kasir.Avalonia.Navigation;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Forms.Admin;

// Choosing another printer or port makes the last print's result meaningless: saving clears
// it. Test print and test drawer go through the print queue and say plainly what happened.
[TestFixture]
[NonParallelizable]
public class PrinterConfigViewTests
{
    private static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    private ShellWindow _window = null!;
    private PrinterConfigView _view = null!;
    private ConfigRepository _config = null!;

    [TearDown]
    public void TearDown()
    {
        LastPrintStatus.Current.Clear();
        _window?.Close();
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

    private void Open()
    {
        _window = new ShellWindow();
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        DbConnection.FirstRunHandler = () => new FirstRunResult { Choice = "seed" };
        DbConnection.InitializeDatabase();
        _config = new ConfigRepository(DbConnection.GetConnection());
        _config.Set("printer_kind", "");
        _config.Set("printer_name", "");
        _view = new PrinterConfigView();
        NavigationService.Navigate(_view);
        Pump();
    }

    private ContentControl OverlayHost => _window.FindControl<ContentControl>("OverlayHost")!;

    private void ChoosePort(string name)
    {
        _view.FindControl<ComboBox>("CmbKind")!.SelectedIndex = 1; // serial
        _view.FindControl<ComboBox>("CmbName")!.Text = name;
    }

    private void Click(string button)
    {
        _view.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private string WaitForMessage()
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && OverlayHost.Content is not MsgBoxOverlay)
        {
            Pump();
            Thread.Sleep(20);
        }
        Pump();
        Assert.That(OverlayHost.Content, Is.InstanceOf<MsgBoxOverlay>(), "a message is shown");
        return AllText((Control)OverlayHost.Content!);
    }

    private static string AllText(Control root)
    {
        var parts = new System.Text.StringBuilder();
        foreach (var tb in global::Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root))
            if (tb is TextBlock t && !string.IsNullOrEmpty(t.Text)) parts.AppendLine(t.Text);
        return parts.ToString();
    }

    [AvaloniaTest]
    public void Simpan_ClearsTheLastPrint_AndStoresThePrinter()
    {
        Open();
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));
        ChoosePort("COM7");

        Click("BtnSave");

        Assert.That(_config.Get("printer_name"), Is.EqualTo("COM7"));
        Assert.That(_config.Get("printer_kind"), Is.EqualTo("serial"));
        Assert.That(LastPrintStatus.Current.Last, Is.Null);
    }

    [AvaloniaTest]
    public void TestPrint_PortMissing_SaysItDidNotPrint_AndDoesNotTouchTheLastPrint()
    {
        Open();
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));
        ChoosePort("COM98");

        Click("BtnTestPrint");
        string text = WaitForMessage();

        Assert.That(text, Does.Contain("Struk TIDAK tercetak: port printer tidak ditemukan"));
        Assert.That(LastPrintStatus.Current.Last?.Reference, Is.EqualTo("KLR-01-0001"), "a test print is not a receipt");
    }

    // A second test while the first is still being answered would queue another job and stack
    // another message on top of the first. The printer here is a device file, so what reached
    // it can be read back: the test page starts with ESC @, the drawer kick with ESC p.
    [AvaloniaTest]
    public void WhileATestIsBeingAnswered_AnotherTestButtonDoesNothing()
    {
        string device = Path.Combine(Path.GetTempPath(), "kasir-printer-" + Guid.NewGuid());
        File.WriteAllBytes(device, Array.Empty<byte>());
        try
        {
            Open();
            _view.FindControl<ComboBox>("CmbKind")!.SelectedIndex = 2; // device file
            _view.FindControl<ComboBox>("CmbName")!.Text = device;

            Click("BtnTestPrint");
            string first = WaitForMessage();
            Assert.That(first, Does.Contain("Struk terkirim"));
            byte[] page = File.ReadAllBytes(device);
            Assert.That(page.Length, Is.GreaterThan(100));
            Assert.That(page[1], Is.EqualTo(0x40), "the test page was written");

            Click("BtnTestDrawer");
            for (int i = 0; i < 25; i++) { Pump(); Thread.Sleep(20); }

            Assert.That(File.ReadAllBytes(device)[1], Is.EqualTo(0x40), "the drawer kick was never sent behind the open message");
            Assert.That(AllText((Control)OverlayHost.Content!), Does.Contain("Struk terkirim"), "the first message is still the one shown");
        }
        finally { File.Delete(device); }
    }

    [AvaloniaTest]
    public void AfterTheMessageIsClosed_TheNextTestWorks()
    {
        Open();
        ChoosePort("COM98");
        Click("BtnTestPrint");
        WaitForMessage();
        _window.KeyPress(global::Avalonia.Input.Key.Enter, global::Avalonia.Input.RawInputModifiers.None,
            global::Avalonia.Input.PhysicalKey.None, null);
        for (int i = 0; i < 10; i++) { Pump(); Thread.Sleep(20); }

        Click("BtnTestDrawer");
        string text = WaitForMessage();

        Assert.That(text, Does.Contain("Laci gagal"));
    }

    [AvaloniaTest]
    public void TestDrawer_PortMissing_SaysTheDrawerFailed_AndWhy()
    {
        Open();
        ChoosePort("COM98");

        Click("BtnTestDrawer");
        string text = WaitForMessage();

        Assert.That(text, Does.Contain("Laci gagal: port printer tidak ditemukan"));
        Assert.That(text, Does.Not.Contain("dikirim!"));
    }

    [AvaloniaTest]
    public void TestPrint_WithoutAPrinter_SaysToChooseOneFirst()
    {
        Open();

        Click("BtnTestPrint");
        string text = WaitForMessage();

        Assert.That(text, Does.Contain("Pilih printer / port dulu."));
    }
}
