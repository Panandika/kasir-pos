using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kasir.Auth;
using Kasir.Avalonia.Forms.POS;
using Kasir.Avalonia.Forms.Shared;
using Kasir.Avalonia.Navigation;
using Kasir.Avalonia.Infrastructure;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Kasir.Models;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Forms.POS;

// Owner reports from the v2.10.1 store test:
//  #14 code "1" (Barang Tanpa Kode) sold without an open shift, coded items did not.
//  #15/#16 opening the shift from the sale screen: amount box not typeable, and the
//          app stayed on the shift screen instead of going back to scanning.
//  #18 F5 Bayar: amount shown highlighted but typing did nothing until clicked.
//  #21 after a sale (or any dialog on the sale screen) the cursor was not back in the
//      code box: the cashier had to click it before the next scan.
[TestFixture]
[NonParallelizable]
public class SaleFlowTests
{
    private static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    private ShellWindow _window = null!;
    private SaleView? _view;

    [TearDown]
    public void TearDown()
    {
        if (_view != null)
        {
            foreach (var name in new[] { "_clockTimer", "_bannerTimer", "_debounce" })
                (typeof(SaleView).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(_view) as DispatcherTimer)?.Stop();
        }
        _window?.Close();
        CurrentSession.Clear();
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

    private static string RegisterId =>
        new ConfigRepository(DbConnection.GetConnection()).Get("register_id") ?? "01";

    private static void OpenShiftInDb()
    {
        new ShiftRepository(DbConnection.GetConnection()).OpenShiftAtomic(new Shift
        {
            RegisterId = RegisterId,
            CashierId = 1,
            OpenedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            OpeningCash = 0,
        }, DateTime.Now.ToString("yyyy-MM-dd"));
    }

    private SaleView OpenSaleScreen(bool withShift)
    {
        ResetDbConnection();
        // Shell first (fresh install: it parks on the first-run screen), then the database.
        _window = new ShellWindow();
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        DbConnection.FirstRunHandler = () => new FirstRunResult { Choice = "seed" };
        DbConnection.InitializeDatabase();
        var conn = DbConnection.GetConnection();
        if (withShift) OpenShiftInDb();
        // No receipt printer in the test; the last-print line is process-wide, so start it clean.
        new ConfigRepository(conn).Set("printer_name", "");
        LastPrintStatus.Current.Clear();
        CurrentSession.User = new User { Id = 1, Alias = "TES" };
        _view = new SaleView(new AuthService(conn));
        NavigationService.Navigate(_view);
        Pump();
        return _view;
    }

    private void Pump()
    {
        for (int i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
    }

    private void Press(Key key)
    {
        _window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
    }

    // A real key press: KeyDown, then the TextInput the OS sends for it (WM_CHAR), then
    // KeyUp. Press() above sends KeyDown only, which hides the TextInput leak (H1).
    private void PressChar(Key key, PhysicalKey physical, string ch)
    {
        _window.KeyPress(key, RawInputModifiers.None, physical, ch);
        _window.KeyTextInput(ch);
        _window.KeyRelease(key, RawInputModifiers.None, physical, ch);
        Pump();
    }

    private void Type(string text)
    {
        _window.KeyTextInput(text);
        Pump();
    }

    private void Scan(string text)
    {
        Type(text);
        Press(Key.Enter);
    }

    private TextBox Barcode => _view!.FindControl<TextBox>("TxtBarcode")!;
    private ContentControl OverlayHost => _window.FindControl<ContentControl>("OverlayHost")!;
    private int ItemCount =>
        ((System.Collections.IEnumerable)_view!.FindControl<DataGrid>("DgvItems")!.ItemsSource!).Cast<object>().Count();

    private TextBox OverlayInput() => OverlayHost.GetVisualDescendants().OfType<TextBox>().First();

    private void AssertBarcodeReady(string because)
    {
        Assert.That(OverlayHost.IsVisible, Is.False, because + ": no dialog left open");
        Assert.That(Barcode.IsFocused, Is.True, because + ": the code box must have keyboard focus");
        Type("899");
        Assert.That(Barcode.Text, Is.EqualTo("899"), because + ": typing must land in the code box");
        Barcode.Text = "";
    }

    // Code "1" -> price, no category picker (owner decision 2026-10-09).
    private void AddMiscItem(string price)
    {
        Scan("1");
        Scan(price);
    }

    private SaleItem OnlyCartLine()
    {
        var sales = (Kasir.Services.SalesService)typeof(SaleView)
            .GetField("_salesService", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_view)!;
        Assert.That(sales.CurrentItems, Has.Count.EqualTo(1));
        return sales.CurrentItems[0];
    }

    [AvaloniaTest]
    public void Code1_GoesStraightToThePriceBox_NoCategoryPicker()
    {
        // Owner decision 2026-10-09: "1" Enter -> price -> line, exactly as before K4.
        OpenSaleScreen(withShift: true);
        Scan("1");
        Assert.That(OverlayHost.IsVisible, Is.False, "code 1 shows no category picker");
        Assert.That(Barcode.IsFocused, Is.True, "price is typed into the code box straight away");

        Scan("10000");
        var line = OnlyCartLine();
        Assert.That(line.ProductCode, Is.EqualTo("1"));
        Assert.That(line.UnitPrice, Is.EqualTo(10000L * 100));
        Assert.That(line.Cogs, Is.EqualTo(0L), "code 1 has no cost");
        AssertBarcodeReady("after a code 1 line");
    }

    [AvaloniaTest]
    public void Code1_LongPrice_IsNotCapped_LikeBeforeK4()
    {
        // The 9-digit sanity cap is for the category path only; code 1 gets no new friction.
        OpenSaleScreen(withShift: true);
        Scan("1");
        Scan("1000000000");
        Assert.That(OnlyCartLine().UnitPrice, Is.EqualTo(1000000000L * 100));
    }

    [AvaloniaTest]
    public void F4_Picker_NumberKeyPicks_ThenPrice_CategoryLineHasZeroCogs()
    {
        OpenSaleScreen(withShift: true);
        Press(Key.F4);
        Assert.That(OverlayHost.Content, Is.InstanceOf<CategoryPickerOverlay>(), "F4 asks for the category");

        PressChar(Key.D1, PhysicalKey.Digit1, "1"); // ALAT LISTRIK, no click needed
        Assert.That(OverlayHost.IsVisible, Is.False, "picker closes on the number key");
        Assert.That(Barcode.IsFocused, Is.True, "price is typed into the code box straight away");

        Scan("10000");
        var line = OnlyCartLine();
        Assert.That(line.ProductCode, Is.EqualTo("AL"));
        Assert.That(line.UnitPrice, Is.EqualTo(10000L * 100));
        Assert.That(line.Cogs, Is.EqualTo(0L), "category keys carry no estimated cost");
        AssertBarcodeReady("after a category line");
    }

    [AvaloniaTest]
    public void TypedCategoryCode_GoesStraightToPrice()
    {
        OpenSaleScreen(withShift: true);
        Scan("pl");
        Assert.That(OverlayHost.IsVisible, Is.False, "a typed category code needs no picker");
        Scan("5000");
        var line = OnlyCartLine();
        Assert.That(line.ProductCode, Is.EqualTo("PL"));
        Assert.That(line.ProductName, Is.EqualTo("PLASTIK"));
    }

    [AvaloniaTest]
    public void F4_OpensCategoryPicker_NumpadPicks_EscCancels()
    {
        OpenSaleScreen(withShift: true);
        Press(Key.F4);
        Assert.That(OverlayHost.Content, Is.InstanceOf<CategoryPickerOverlay>());
        Press(Key.Escape);
        Assert.That(ItemCount, Is.EqualTo(0));
        AssertBarcodeReady("after cancelling the category picker");

        Press(Key.F4);
        PressChar(Key.NumPad5, PhysicalKey.NumPad5, "5"); // MAINAN
        Scan("2000");
        Assert.That(OnlyCartLine().ProductCode, Is.EqualTo("MY"));
    }

    [AvaloniaTest]
    public void CategoryPick_DigitTextInput_DoesNotLeakIntoThePrice()
    {
        // H1: KeyDown picks, the digit's TextInput arrives after it. It must not land in
        // the price box ("1" + "10000" = Rp 110.000).
        OpenSaleScreen(withShift: true);
        Press(Key.F4);
        _window.KeyPress(Key.D1, RawInputModifiers.None, PhysicalKey.Digit1, "1");
        _window.KeyTextInput("1");
        Pump();
        Assert.That(OverlayHost.IsVisible, Is.False, "picker closed");
        Assert.That(Barcode.Text ?? "", Is.EqualTo(""), "the picking digit is swallowed");
        _window.KeyRelease(Key.D1, RawInputModifiers.None, PhysicalKey.Digit1, "1");
        Pump();
        Assert.That(Barcode.Text ?? "", Is.EqualTo(""));

        Scan("10000");
        var line = OnlyCartLine();
        Assert.That(line.ProductCode, Is.EqualTo("AL"));
        Assert.That(line.UnitPrice, Is.EqualTo(10000L * 100));
    }

    [AvaloniaTest]
    public void EnteringPriceMode_ClearsStaleTextInTheCodeBox()
    {
        OpenSaleScreen(withShift: true);
        Type("abc");
        Press(Key.F4);
        PressChar(Key.D2, PhysicalKey.Digit2, "2"); // ALAT TULIS
        Assert.That(Barcode.Text ?? "", Is.EqualTo(""));
        Scan("3000");
        Assert.That(OnlyCartLine().UnitPrice, Is.EqualTo(3000L * 100));
    }

    [AvaloniaTest]
    public void CategoryPrice_MoreThanNineDigits_IsRejected_PromptStays()
    {
        // A barcode scanned into the category price prompt must not become a huge price.
        OpenSaleScreen(withShift: true);
        Press(Key.F4);
        PressChar(Key.D6, PhysicalKey.Digit6, "6");
        Scan("8991234567890");
        Assert.That(ItemCount, Is.EqualTo(0), "13 digits is a barcode, not a price");
        Scan("5000");
        Assert.That(OnlyCartLine().UnitPrice, Is.EqualTo(5000L * 100), "still waiting for the price");
    }

    [AvaloniaTest]
    public void F2Search_PickingACategoryRow_AsksForThePrice_NotARp0Line()
    {
        // M3: a category (or code "1") picked from name search goes to price entry.
        OpenSaleScreen(withShift: true);
        Press(Key.F2);
        typeof(SaleView).GetMethod("LoadSearchResults", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_view, new object[] { "PLASTIK" });
        var grid = _view!.FindControl<DataGrid>("DgvSearch")!;
        grid.SelectedItem = ((System.Collections.IEnumerable)grid.ItemsSource!).Cast<object>()
            .First(r => (string)r.GetType().GetProperty("Code")!.GetValue(r)! == "PL");
        Press(Key.Enter);

        Assert.That(ItemCount, Is.EqualTo(0), "no Rp 0 line");
        Scan("5000");
        var line = OnlyCartLine();
        Assert.That(line.ProductCode, Is.EqualTo("PL"));
        Assert.That(line.UnitPrice, Is.EqualTo(5000L * 100));
    }

    [AvaloniaTest]
    public void NoShift_EnteringSale_AsksForOpeningCash_ThenScanIsReady()
    {
        OpenSaleScreen(withShift: false);

        Assert.That(OverlayHost.IsVisible, Is.True, "entering Penjualan without a shift asks to open one");
        var input = OverlayInput();
        Assert.That(input.IsFocused, Is.True, "the opening-cash box takes typing straight away");
        Type("100000");
        Assert.That(input.Text, Is.EqualTo("100.000"));
        Press(Key.Enter);

        var shift = new ShiftRepository(DbConnection.GetConnection()).GetOpenShift(RegisterId);
        Assert.That(shift, Is.Not.Null, "the shift is opened");
        Assert.That(shift!.OpeningCash, Is.EqualTo(100000L * 100));
        Assert.That(NavigationService.Instance.FindControl<ContentControl>("ContentArea")!.Content,
            Is.SameAs(_view), "stays on Penjualan (no detour to the shift screen)");
        AssertBarcodeReady("after opening the shift");
    }

    [AvaloniaTest]
    public void NoShift_Code1_IsBlockedLikeCodedItems()
    {
        OpenSaleScreen(withShift: false);
        Press(Key.Escape); // decline the opening prompt
        Assert.That(OverlayHost.IsVisible, Is.False);

        Scan("1");
        Assert.That(OverlayHost.IsVisible, Is.True, "code 1 must ask for the shift too");
        Press(Key.Escape);
        Scan("5000");
        Press(Key.Escape); // "5000" as a code asks for the shift again
        Assert.That(ItemCount, Is.EqualTo(0), "nothing can be sold without an open shift");
    }

    [AvaloniaTest]
    public void F5_Bayar_AmountTakesTyping_AndAfterSaleCodeBoxIsReady()
    {
        OpenSaleScreen(withShift: true);
        AddMiscItem("10000");
        Assert.That(ItemCount, Is.EqualTo(1));

        Press(Key.F5);
        Assert.That(OverlayHost.Content, Is.InstanceOf<PaymentOverlay>());
        var cash = OverlayHost.FindDescendantOfType<PaymentOverlay>() ?? (PaymentOverlay)OverlayHost.Content!;
        var txtCash = cash.FindControl<TextBox>("TxtCash")!;
        Assert.That(txtCash.IsFocused, Is.True, "the cash box takes typing straight away");
        Type("50000");
        Assert.That(txtCash.Text, Is.EqualTo("50.000"), "typing replaces the suggested amount");

        Press(Key.Enter);
        Assert.That(ItemCount, Is.EqualTo(0), "sale completed");
        AssertBarcodeReady("after a completed sale");
    }

    private TextBlock PrinterLine => _view!.FindControl<TextBlock>("LblPrinterStatus")!;

    private void WaitUntil(Func<bool> condition)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            Pump();
            System.Threading.Thread.Sleep(20);
        }
        Pump();
    }

    // A printer that cannot be reached must not cost the cashier a dialog, the sale or the next
    // scan: the sale is saved, the footer shows a lasting red line, and scanning goes on.
    [AvaloniaTest]
    public void AfterSale_PrinterFailure_ShowsALastingRedLine_NoDialog_AndScanningContinues()
    {
        OpenSaleScreen(withShift: true);
        var config = new ConfigRepository(DbConnection.GetConnection());
        config.Set("printer_kind", "serial");
        config.Set("printer_name", "COM98");
        AddMiscItem("10000");
        Press(Key.F5);
        Press(Key.Enter);

        WaitUntil(() => PrinterLine.Text!.Contains("TIDAK TERCETAK"));

        Assert.That(PrinterLine.Text, Does.Contain("TIDAK TERCETAK: port printer tidak ditemukan"));
        Assert.That(PrinterLine.FontWeight, Is.EqualTo(FontWeight.Bold), "a failure stands out");
        Assert.That(PrinterLine.Foreground, Is.EqualTo(ThemeResources.Brush("DangerBrush")));
        Assert.That(new SaleRepository(DbConnection.GetConnection()).GetDailyCount(DateTime.Now.ToString("yyyy-MM-dd")),
            Is.EqualTo(1), "the sale is saved");
        AssertBarcodeReady("after a failed receipt print (no dialog)");

        AddMiscItem("5000");
        Assert.That(ItemCount, Is.EqualTo(1), "the next scan works");
        Assert.That(PrinterLine.Text, Does.Contain("TIDAK TERCETAK"), "the red line stays until a print goes out");
    }

    [AvaloniaTest]
    public void RedLine_IsReplacedByTheNextPrintThatGoesOut()
    {
        OpenSaleScreen(withShift: true);
        new ConfigRepository(DbConnection.GetConnection()).Set("printer_name", "COM98");
        LastPrintStatus.Current.Record(PrintOutcome.Failed(PrintFailure.PaperOut).ForReceipt("KLR-01-0001"));
        Pump();
        Assert.That(PrinterLine.Text, Does.Contain("KLR-01-0001 TIDAK TERCETAK: kertas habis"));

        LastPrintStatus.Current.Record(PrintOutcome.SentUnconfirmed().ForReceipt("KLR-01-0002"));
        Pump();

        Assert.That(PrinterLine.Text, Does.Contain("terkirim, periksa kertas").And.Not.Contain("TIDAK"));
        Assert.That(PrinterLine.Foreground, Is.EqualTo(ThemeResources.Brush("WarningBrush")));
    }

    private TextBlock StatusText => _view!.FindControl<TextBlock>("StatusLabel")!;

    // The printer line stands on its own row, full width, so a long message cannot take
    // room from the sale status ("LUNAS ... Kembali ...") next to the clock and journal number.
    [AvaloniaTest]
    public void LongPrinterMessage_AtTheSmallestScreenWidth_DoesNotSqueezeTheSaleStatus()
    {
        OpenSaleScreen(withShift: true);
        _window.Width = 1024;
        new ConfigRepository(DbConnection.GetConnection()).Set("printer_name", "COM98");
        Pump();
        var row = _view!.FindControl<Border>("PrinterLineRow")!;
        var footerBefore = StatusText.Bounds.Width;

        LastPrintStatus.Current.Record(PrintOutcome.SentWithProblem(PrintFailure.PaperOut)
            .ForReceipt("KLR-01-2612-0007-WITH-A-VERY-LONG-REFERENCE-TO-FORCE-WRAPPING-ON-A-SMALL-SCREEN"));
        Pump();

        Assert.That(PrinterLine.Text, Does.Contain("mungkin tercetak setelah diperbaiki"));
        Assert.That(Grid.GetRow(row), Is.EqualTo(3), "own row above the footer");
        Assert.That(Grid.GetRow((Control)StatusText.Parent!), Is.EqualTo(4), "footer below the printer line");
        Assert.That(row.Bounds.Width, Is.EqualTo(((Control)row.Parent!).Bounds.Width).Within(1), "full width");
        Assert.That(StatusText.Bounds.Width, Is.EqualTo(footerBefore).Within(1), "sale status keeps its room");
        Assert.That(PrinterLine.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
    }

    // The cart is finished the moment the sale is saved: nothing the screen does next (status
    // text, drawer, print) can leave the saved sale in the cart to be sold twice.
    [AvaloniaTest]
    public void TheCartIsEmptyAlreadyWhenTheLunasStatusAppears()
    {
        OpenSaleScreen(withShift: true);
        var service = (Kasir.Services.SalesService)typeof(SaleView)
            .GetField("_salesService", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_view)!;
        AddMiscItem("10000");
        int itemsWhenLunasShown = -1;
        StatusText.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty && (e.NewValue as string)?.StartsWith("LUNAS") == true)
                itemsWhenLunasShown = service.CurrentItems.Count;
        };

        Press(Key.F5);
        Press(Key.Enter);

        Assert.That(itemsWhenLunasShown, Is.EqualTo(0));
    }

    // A cash sale whose drawer kick could not go out says why, in the status line.
    [AvaloniaTest]
    public void CashSale_WhenThePrinterCannotBeReached_SaysTheDrawerDidNotOpen()
    {
        OpenSaleScreen(withShift: true);
        var config = new ConfigRepository(DbConnection.GetConnection());
        config.Set("printer_kind", "serial");
        config.Set("printer_name", "COM98");
        AddMiscItem("10000");
        Press(Key.F5);
        Press(Key.Enter);

        WaitUntil(() => StatusText.Text!.Contains("Laci tidak terbuka"));

        Assert.That(StatusText.Text, Does.Contain("Laci tidak terbuka: port printer tidak ditemukan"));
    }

    // No printer chosen is a normal till, not a print failure: nothing red, nothing recorded.
    [AvaloniaTest]
    public void SaleWithNoPrinterChosen_IsNeutral_NotRed_AndRecordsNoFailure()
    {
        OpenSaleScreen(withShift: true);
        AddMiscItem("10000");

        Press(Key.F5);
        Press(Key.Enter);
        Pump();

        Assert.That(ItemCount, Is.EqualTo(0), "the sale went through");
        Assert.That(LastPrintStatus.Current.Last, Is.Null, "no failed receipt is recorded for a till without a printer");
        Assert.That(PrinterLine.Text, Does.Contain("Printer belum diatur"));
        Assert.That(PrinterLine.Foreground, Is.Not.EqualTo(ThemeResources.Brush("DangerBrush")));
        Assert.That(PrinterLine.FontWeight, Is.Not.EqualTo(FontWeight.Bold));
        Assert.That(StatusText.Text, Does.Not.Contain("Laci tidak terbuka"));
    }

    [AvaloniaTest]
    public void WhileAReceiptIsGoingOut_AfterAGoodPrint_ThePrinterLineSaysMencetak_Neutral()
    {
        OpenSaleScreen(withShift: true);
        new ConfigRepository(DbConnection.GetConnection()).Set("printer_name", "COM98");
        LastPrintStatus.Current.Record(PrintOutcome.Confirmed().ForReceipt("KLR-01-0001"));
        Pump();

        LastPrintStatus.Current.BeginPending();
        Pump();
        Assert.That(PrinterLine.Text, Does.Contain("Mencetak...").And.Not.Contain("bermasalah"));
        Assert.That(PrinterLine.Foreground, Is.Not.EqualTo(ThemeResources.Brush("DangerBrush")));

        LastPrintStatus.Current.CompletePending(PrintOutcome.Confirmed().ForReceipt("KLR-01-0002"));
        Pump();
        Assert.That(PrinterLine.Text, Does.Contain("Struk diterima printer").And.Not.Contain("tercetak"));
    }

    // A receipt going out must not hide that the one before it failed.
    [AvaloniaTest]
    public void WhileAReceiptIsGoingOut_AfterAFailure_ThePrinterLineStaysRed_AndSaysBoth()
    {
        OpenSaleScreen(withShift: true);
        new ConfigRepository(DbConnection.GetConnection()).Set("printer_name", "COM98");
        LastPrintStatus.Current.Record(PrintOutcome.Failed(PrintFailure.Offline).ForReceipt("KLR-01-0001"));
        Pump();

        LastPrintStatus.Current.BeginPending();
        LastPrintStatus.Current.BeginPending();
        Pump();

        Assert.That(PrinterLine.Text, Does.Contain("Mencetak...").And.Contain("struk sebelumnya bermasalah")
            .And.Contain("KLR-01-0001").And.Contain("printer mati atau offline"));
        Assert.That(PrinterLine.Foreground, Is.EqualTo(ThemeResources.Brush("DangerBrush")));
        Assert.That(PrinterLine.FontWeight, Is.EqualTo(FontWeight.Bold));

        LastPrintStatus.Current.CompletePending(PrintOutcome.Confirmed().ForReceipt("KLR-01-0002"));
        LastPrintStatus.Current.CompletePending(PrintOutcome.Confirmed().ForReceipt("KLR-01-0003"));
        Pump();
        Assert.That(PrinterLine.Text, Does.Contain("Struk diterima printer"));
    }

    // The printer is stuck on an earlier job: new sales are not sent behind it. They were never
    // started, so the lines say plainly that nothing was sent (not "maybe"), and what to do.
    // What is stuck is a call that cannot be cancelled: it is returned by StickThePrinter as a
    // gate to open and a signal that says the call has really come back.
    private sealed class StuckPrinter
    {
        public readonly ManualResetEventSlim Hang = new ManualResetEventSlim(false);
        public readonly ManualResetEventSlim Returned = new ManualResetEventSlim(false);
    }

    private static async Task<StuckPrinter> StickThePrinter()
    {
        var stuckPrinter = new StuckPrinter();
        var stuck = await PrintQueue.Current.Enqueue(new PrintJob("STUCK",
            () => { stuckPrinter.Hang.Wait(); stuckPrinter.Returned.Set(); return PrintOutcome.Confirmed(); },
            TimeSpan.FromMilliseconds(150), showInFooter: false));
        Assert.That(stuck.Failure, Is.EqualTo(PrintFailure.NotResponding));
        return stuckPrinter;
    }

    // Lets the stuck call return, waits for its signal (not a fixed number of tries), and then
    // until the queue prints again, so the next test starts on a working queue. A queue that
    // does not come back is a failure here, not a silent leftover for the tests after it.
    private static async Task FreeThePrinter(StuckPrinter stuckPrinter)
    {
        stuckPrinter.Hang.Set();
        Assert.That(stuckPrinter.Returned.Wait(TimeSpan.FromSeconds(30)), Is.True, "the stuck call returned");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var probe = await PrintQueue.Current.Enqueue(new PrintJob("FREE", () => PrintOutcome.SentUnconfirmed(),
                TimeSpan.FromSeconds(5), showInFooter: false));
            if (probe.Failure != PrintFailure.StillStuck) return;
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the queue prints again after the stuck call returned");
            await Task.Delay(10);
        }
    }

    [AvaloniaTest]
    public async Task CashSale_WhenThePrinterIsStillStuck_SaysNothingWasSent_AndWhatToDo()
    {
        OpenSaleScreen(withShift: true);
        var config = new ConfigRepository(DbConnection.GetConnection());
        config.Set("printer_kind", "serial");
        config.Set("printer_name", "COM98");
        var stuckPrinter = await StickThePrinter();
        try
        {
            AddMiscItem("10000");
            Press(Key.F5);
            Press(Key.Enter);

            WaitUntil(() => StatusText.Text!.Contains("Laci"));

            Assert.That(StatusText.Text, Does.Contain("Laci tidak terbuka: printer masih macet dari cetakan sebelumnya"));
            Assert.That(StatusText.Text, Does.Not.Contain("mungkin"));
            Assert.That(PrinterLine.Text, Does.Contain("TIDAK TERCETAK: printer masih macet"));
            Assert.That(PrinterLine.Text, Does.Contain("tutup dan buka lagi program"));
            Assert.That(PrinterLine.Text, Does.Not.Contain("MUNGKIN"));
        }
        finally { await FreeThePrinter(stuckPrinter); }
    }

    [AvaloniaTest]
    public async Task F11_WhenThePrinterIsStillStuck_SaysTheDrawerDidNotOpen_AndWhatToDo()
    {
        OpenSaleScreen(withShift: true);
        var config = new ConfigRepository(DbConnection.GetConnection());
        config.Set("printer_kind", "serial");
        config.Set("printer_name", "COM98");
        var stuckPrinter = await StickThePrinter();
        try
        {
            Press(Key.F11);
            WaitUntil(() => StatusText.Text!.Contains("Laci tidak") || StatusText.Text!.Contains("Laci dibuka."));

            Assert.That(StatusText.Text, Does.Contain("Laci tidak terbuka: printer masih macet dari cetakan sebelumnya"));
            Assert.That(StatusText.Text, Does.Contain("tutup dan buka lagi program"));
        }
        finally { await FreeThePrinter(stuckPrinter); }
    }

    // F11 says the drawer opened only once the kick went out; otherwise it says why not.
    [AvaloniaTest]
    public void F11_WhenThePrinterCannotBeReached_SaysWhyTheDrawerDidNotOpen()
    {
        OpenSaleScreen(withShift: true);
        var config = new ConfigRepository(DbConnection.GetConnection());
        config.Set("printer_kind", "serial");
        config.Set("printer_name", "COM98");

        Press(Key.F11);
        WaitUntil(() => StatusText.Text!.Contains("Laci tidak terbuka") || StatusText.Text!.Contains("Laci dibuka."));

        Assert.That(StatusText.Text, Does.Contain("Laci tidak terbuka: port printer tidak ditemukan"));
        Assert.That(StatusText.Text, Does.Not.Contain("Laci dibuka."));
    }

    [AvaloniaTest]
    public void F11_WithNoPrinterChosen_SaysTheDrawerCannotOpen()
    {
        OpenSaleScreen(withShift: true);

        Press(Key.F11);
        Pump();

        Assert.That(StatusText.Text, Is.EqualTo("Printer belum diatur: laci tidak bisa dibuka."));
    }

    [AvaloniaTest]
    public void NoPrinterChosen_FooterSaysSo_NeverOnOrATick()
    {
        OpenSaleScreen(withShift: true);

        WaitUntil(() => PrinterLine.Text!.Contains("belum diatur"));

        Assert.That(PrinterLine.Text, Does.Contain("Printer belum diatur"));
        Assert.That(PrinterLine.Text, Does.Not.Contain("ON").And.Not.Contain("✓"));
    }

    [AvaloniaTest]
    public void F5_Bayar_Escape_CodeBoxIsReady()
    {
        OpenSaleScreen(withShift: true);
        AddMiscItem("10000");
        Press(Key.F5);
        Assert.That(OverlayHost.IsVisible, Is.True);
        Press(Key.Escape);
        Assert.That(ItemCount, Is.EqualTo(1));
        AssertBarcodeReady("after cancelling payment");
    }

    [AvaloniaTest]
    public void F10_Batal_And_F8_Void_CodeBoxIsReady()
    {
        OpenSaleScreen(withShift: true);
        AddMiscItem("10000");
        Press(Key.F10);
        Press(Key.Enter);
        Assert.That(ItemCount, Is.EqualTo(0));
        AssertBarcodeReady("after F10 batal");

        AddMiscItem("10000");
        _view!.FindControl<DataGrid>("DgvItems")!.SelectedIndex = 0;
        Press(Key.F8);
        Press(Key.Enter);
        Assert.That(ItemCount, Is.EqualTo(0));
        AssertBarcodeReady("after F8 void");
    }

    // A barcode scanned into the Tunai box: the scanner types the digits and presses Enter
    // once. That must not finish the sale with a giant KEMBALI; a second Enter confirms.
    [AvaloniaTest]
    public void F5_Bayar_BarcodeInTunai_SingleEnterDoesNotCompleteSale()
    {
        OpenSaleScreen(withShift: true);
        AddMiscItem("10000");
        Press(Key.F5);
        var pay = (PaymentOverlay)OverlayHost.Content!;
        var label = pay.FindControl<TextBlock>("LblChange")!;

        Scan("8991234567890");
        Assert.That(ItemCount, Is.EqualTo(1), "one Enter from the scanner must not complete the sale");
        Assert.That(OverlayHost.Content, Is.SameAs(pay), "payment screen stays open");
        Assert.That(label.Text, Does.StartWith("YAKIN?"), "asks to confirm the huge change");

        Press(Key.Escape);
        Assert.That(OverlayHost.Content, Is.SameAs(pay), "Esc on the question goes back to editing, not out of payment");
        var txtCash = pay.FindControl<TextBox>("TxtCash")!;
        Assert.That(txtCash.IsFocused, Is.True, "cash box ready to correct");
        Type("20000");
        Assert.That(txtCash.Text, Is.EqualTo("20.000"), "typing replaces the wrong amount");
        Press(Key.Enter);
        Assert.That(ItemCount, Is.EqualTo(0), "normal change completes with one Enter");
        AssertBarcodeReady("after correcting the cash");
    }

    [AvaloniaTest]
    public void F5_Bayar_HugeChange_SecondEnterConfirms()
    {
        OpenSaleScreen(withShift: true);
        AddMiscItem("10000");
        Press(Key.F5);
        Type("2000000");
        Press(Key.Enter);
        Assert.That(ItemCount, Is.EqualTo(1), "first Enter only asks");
        Press(Key.Enter);
        Assert.That(ItemCount, Is.EqualTo(0), "second Enter completes the sale");
    }

    [AvaloniaTest]
    public void UnknownCode_DoesNotReplaceSubtotal()
    {
        OpenSaleScreen(withShift: true);
        AddMiscItem("10000");
        var subtotal = _view!.FindControl<TextBlock>("LblSubtotal")!;
        string before = subtotal.Text!;

        Scan("5000"); // not a product code
        Assert.That(subtotal.Text, Is.EqualTo(before), "SUBTOTAL keeps showing the running total");
    }
    // ── F7 webcam scan (fallback when the HID scanner is dead) ──
    // The overlay's camera is real (none on CI, the built-in one on a dev Mac); a decoded
    // barcode is simulated by completing the overlay's result, as the frame handler does.

    private void PumpUntil(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!done())
        {
            if (DateTime.UtcNow > until) Assert.Fail("timed out waiting for " + what);
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(10);
        }
        Pump();
    }

    private void CameraReads(string code)
    {
        var overlay = (CameraScanOverlay)OverlayHost.Content!;
        var tcs = (System.Threading.Tasks.TaskCompletionSource<string?>)typeof(CameraScanOverlay)
            .GetField("_tcs", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(overlay)!;
        tcs.TrySetResult(code);
        PumpUntil(() => !OverlayHost.IsVisible, "the camera overlay to close");
    }

    private static void InsertProduct(string code, string name)
    {
        new ProductRepository(DbConnection.GetConnection()).InsertFromSystem(new Product
        {
            ProductCode = code, Name = name, Price = 500000, CostPrice = 400000, Status = "A",
        });
    }

    [AvaloniaTest]
    public void F7_OpensCameraOverlay_SwallowsKeys_EscCancels()
    {
        OpenSaleScreen(withShift: true);
        Press(Key.F7);
        Assert.That(OverlayHost.Content, Is.InstanceOf<CameraScanOverlay>(), "F7 opens the webcam scan");

        Type("8992761002015");     // a half-working HID scanner typing while the camera is open
        Press(Key.Enter);
        Assert.That(Barcode.Text, Is.Empty, "nothing typed leaks into the code box behind");
        Assert.That(OverlayHost.IsVisible, Is.True, "Enter does not close the camera");
        Assert.That(ItemCount, Is.EqualTo(0));

        Press(Key.Escape);
        PumpUntil(() => !OverlayHost.IsVisible, "Esc to close the camera");
        Assert.That(ItemCount, Is.EqualTo(0));
        AssertBarcodeReady("after cancelling the camera");
    }

    [AvaloniaTest]
    public void CameraButton_OpensCameraOverlay()
    {
        OpenSaleScreen(withShift: true);
        var button = _view!.FindControl<Button>("BtnCamera")!;
        Assert.That(button.Focusable, Is.False, "a scanner's Enter must never press it");
        button.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump();
        Assert.That(OverlayHost.Content, Is.InstanceOf<CameraScanOverlay>());
        Press(Key.Escape);
        PumpUntil(() => !OverlayHost.IsVisible, "Esc to close the camera");
    }

    [AvaloniaTest]
    public void CameraRead_AddsTheItem_LikeAScan()
    {
        OpenSaleScreen(withShift: true);
        InsertProduct("8992761002015", "TES KAMERA");
        Press(Key.F7);
        CameraReads("8992761002015");
        var line = OnlyCartLine();
        Assert.That(line.ProductCode, Is.EqualTo("8992761002015"));
        Assert.That(line.ProductName, Is.EqualTo("TES KAMERA"));
        AssertBarcodeReady("after a camera scan");

        // And again straight away: the previous webcam is released in the background.
        Press(Key.F7);
        Assert.That(OverlayHost.Content, Is.InstanceOf<CameraScanOverlay>(), "F7 reopens the camera");
        Press(Key.Escape);
        PumpUntil(() => !OverlayHost.IsVisible, "Esc to close the camera");
    }

    [AvaloniaTest]
    public void CameraRead_UpcA_MapsToStoredLeadingZeroEan13()
    {
        // ZXing reports EAN-13 0012345678905 as UPC-A 012345678905; the HID scanner sends 13.
        OpenSaleScreen(withShift: true);
        InsertProduct("0012345678905", "TES UPC");
        Press(Key.F7);
        CameraReads("012345678905");
        Assert.That(OnlyCartLine().ProductCode, Is.EqualTo("0012345678905"));
    }

    [AvaloniaTest]
    public void CameraRead_CategoryCode_GoesToThePricePrompt()
    {
        OpenSaleScreen(withShift: true);
        Press(Key.F7);
        CameraReads("PL");
        Scan("5000");
        Assert.That(OnlyCartLine().ProductCode, Is.EqualTo("PL"));
    }

    [AvaloniaTest]
    public void F7_WhileAwaitingMiscPrice_DoesNotOpenTheCamera()
    {
        OpenSaleScreen(withShift: true);
        Scan("1");
        Press(Key.F7);
        Assert.That(OverlayHost.IsVisible, Is.False, "a camera scan would be taken as the price");
        Scan("10000");
        Assert.That(OnlyCartLine().ProductCode, Is.EqualTo("1"));
    }
    [AvaloniaTest]
    public void F7_ShowsLiveCameraPreview_OrSaysNoCamera()
    {
        // Real device path: a machine with a webcam must show its frames; one without
        // (CI) must say so instead of hanging on "Membuka kamera...". This checks the
        // pipeline runs, not the picture: on macOS FlashCap 1.12 delivers garbage frames.
        OpenSaleScreen(withShift: true);
        Press(Key.F7);
        var overlay = (CameraScanOverlay)OverlayHost.Content!;
        var preview = overlay.FindControl<Image>("ImgPreview")!;
        var status = overlay.FindControl<TextBlock>("LblStatus")!;
        PumpUntil(() => preview.Source != null || (status.Text ?? "").Contains("tidak ditemukan"),
            "a camera frame or the no-camera message");
        TestContext.WriteLine("status: " + status.Text);
        // Optional screenshot for a human check: KASIR_TEST_SCREENSHOT=/path/shot.png
        string? shot = Environment.GetEnvironmentVariable("KASIR_TEST_SCREENSHOT");
        if (!string.IsNullOrEmpty(shot))
        {
            Pump();
            _window.CaptureRenderedFrame()?.Save(shot);
        }
        Press(Key.Escape);
        PumpUntil(() => !OverlayHost.IsVisible, "Esc to close the camera");
    }
}
