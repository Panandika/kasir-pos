using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Kasir.Auth;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Kasir.Avalonia.Behaviors;
using Kasir.Avalonia.Forms.Shared;
using Kasir.Avalonia.Navigation;
using Kasir.Avalonia.Infrastructure;
using Kasir.Avalonia.Diagnostics;
using Kasir.Avalonia.Utils;

namespace Kasir.Avalonia.Forms.POS;

public partial class SaleView : UserControl, INavigationAware
{
    private record SaleItemRow(int No, string Code, string Name, int Qty, string Price, string Total, string Disc);
    private record SearchRow(string Code, string Name, string Price, Product Tag);

    private readonly ObservableCollection<SaleItemRow> _rows = new();
    private readonly ObservableCollection<SearchRow> _searchRows = new();
    private readonly SalesService _salesService;
    private readonly SaleRepository _saleRepo;
    private readonly ConfigRepository _configRepo;
    private readonly ShiftRepository _shiftRepo;
    private readonly ProductRepository _productRepo;
    private readonly AuthService _auth;
    private readonly User _cashier;
    private readonly IClock _clock;
    private Shift? _currentShift;
    private bool _searchByCode;
    private DispatcherTimer? _debounce;
    private DispatcherTimer? _clockTimer;

    private enum InputMode { Normal, AwaitingMiscPrice }
    private InputMode _inputMode = InputMode.Normal;
    private int _pendingMiscQty = 1;
    // Category quick key (AL/AT/PR/PL/MY/LL) the pending price belongs to (PR-K4).
    private string? _pendingCategory;
    private bool _cameraScanOpen;
    private readonly SaleReceiptPrinter _receiptPrinter;
    private bool _printerHealthChecked;
    // What is known before any receipt was printed. The footer shows the last real print as
    // soon as there is one; a till with no printer chosen is neutral, never red.
    private bool _printerConfigured = true;
    private string? _printerPortProblem;

    // ── Kembalian / TUNAI banner state ──
    private enum BannerState { Subtotal, Tunai, Kembalian }
    private BannerState _bannerState = BannerState.Subtotal;
    private DispatcherTimer? _bannerTimer;
    private IBrush? _subtotalDefaultBrush;

    public SaleView(AuthService auth)
    {
        InitializeComponent();
        _auth = auth;
        _clock = new ClockImpl();
        var conn = DbConnection.GetConnection();
        _configRepo = new ConfigRepository(conn);
        _shiftRepo = new ShiftRepository(conn);
        _saleRepo = new SaleRepository(conn);
        _productRepo = new ProductRepository(conn);
        _salesService = new SalesService(conn, _clock);
        _receiptPrinter = new SaleReceiptPrinter(_configRepo, _saleRepo, _productRepo, _clock, PrintQueue.Current);
        // Cashier identity comes from the shared session populated by LoginView.
        // If missing (e.g. deep link or navigation from a non-login state), fall
        // back to whatever AuthService knows and default to "UNKNOWN"/0 so the
        // POS can at least render — user can re-login via Esc → Keluar if needed.
        _cashier = CurrentSession.User ?? _auth.CurrentUser
                   ?? new User { Id = 0, Alias = "UNKNOWN" };
        _salesService.SetCashier(_cashier.Alias ?? "UNKNOWN", _cashier.Id);

        DgvItems.ItemsSource = _rows;
        DgvSearch.ItemsSource = _searchRows;

        _subtotalDefaultBrush = LblSubtotal.Foreground;
        TxtBarcode.KeyDown += OnBarcodeKeyDown;
        TxtBarcode.TextChanged += (_, _) => { if (_bannerState != BannerState.Subtotal) ResetBanner(); };
        TxtSearchInput.TextChanged += (_, _) => OnSearchTextChanged();
        TxtSearchInput.KeyDown += OnSearchInputKeyDown;
        DgvSearch.KeyDown += OnSearchGridKeyDown;
        BtnCamera.Click += OnCameraButtonClick;

        // Recover an unfinished cart persisted by a previous (crashed) session (F36).
        if (_salesService.RecoverPendingSale() > 0)
        {
            RefreshGrid();
        }

        CheckShift();
        UpdateTotals();
        UpdateFooter();

        FooterStatus.RegisterDefault(StatusLabel, "F1=Kode  F2=Nama  F3=Qty  F4=Kategori  F5=Bayar  F7=Kamera  F8=Void  F9=Kalkulator  F10=Batal  F11=Laci  +=Pas  Esc=Keluar");

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateFooter();
        _clockTimer.Start();

        // The printer line follows the last real print; recording happens off the UI thread.
        AttachedToVisualTree += (_, _) =>
        {
            LastPrintStatus.Current.Changed += OnLastPrintChanged;
            UpdatePrinterLine();
        };
        DetachedFromVisualTree += (_, _) => LastPrintStatus.Current.Changed -= OnLastPrintChanged;

        ViewShortcuts.AutoFocusOnAttach(this, TxtBarcode);
        // No open shift: ask for it as soon as Penjualan opens, before anything is scanned.
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(PromptShiftOnArrival, DispatcherPriority.Background);

        _ = CheckPrinterHealthAsync();
    }

    private async Task CheckPrinterHealthAsync()
    {
        if (_printerHealthChecked) return;
        _printerHealthChecked = true;

        // Started without being awaited: whatever goes wrong here is logged, never left
        // unobserved, and the sale screen carries on without a printer line.
        try
        {
            // Config is read on this (UI) thread inside RunAsync; only the device probe goes
            // to the thread pool. _configRepo wraps the shared UI connection.
            var health = await PrinterHealthCheck.RunAsync(_configRepo);
            _printerConfigured = health.Configured;
            _printerPortProblem = health.Ok ? null : (health.Warning ?? "tidak tersedia");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                UpdatePrinterLine();
                if (health.Warning != null)
                {
                    var hint = FooterStatus.GetDefault(StatusLabel) ?? "";
                    FooterStatus.Show(StatusLabel, "⚠ " + health.Warning + (string.IsNullOrEmpty(hint) ? "" : "  " + hint));
                }
            });
        }
        catch (Exception ex)
        {
            CrashLog.Write("Sale.PrinterHealthCheck", ex);
        }
    }

    // Whether a printer is chosen at all. Read each time the line is drawn (once a second),
    // so a printer chosen or removed on the printer screens shows without reopening this one.
    private void RefreshPrinterConfigured()
    {
        try { _printerConfigured = !string.IsNullOrWhiteSpace(_configRepo.Get("printer_name")); }
        catch (Exception ex) { CrashLog.Write("Sale.RefreshPrinterConfigured", ex); }
    }

    private void OnLastPrintChanged() => Dispatcher.UIThread.Post(UpdatePrinterLine);

    public void OnNavigatedTo()
    {
        CheckShift();
        UpdatePrinterLine();
        Dispatcher.UIThread.Post(() => TxtBarcode.Focus(), DispatcherPriority.Background);
    }

    private void CheckShift()
    {
        string regId = _configRepo.Get("register_id") ?? "01";
        _currentShift = _shiftRepo.GetOpenShift(regId);
        if (_currentShift != null) _salesService.SetShift(_currentShift.ShiftNumber);
    }

    private void OnBarcodeKeyDown(object? sender, KeyEventArgs e)
    {
        // Banner dismiss on any keypress while kembalian/tunai is showing.
        // Pass-through (no e.Handled) so the keystroke still types into the box.
        if (_bannerState != BannerState.Subtotal) ResetBanner();

        // Esc during misc-price prompt cancels the prompt without exiting the sale.
        if (_inputMode == InputMode.AwaitingMiscPrice && e.Key == Key.Escape)
        {
            e.Handled = true;
            TxtBarcode.Text = "";
            ExitPricePromptMode();
            FooterStatus.Show(StatusLabel, "Input barang tanpa kode dibatalkan.");
            return;
        }

        // `+` quick-cash: digits-only contents in TxtBarcode treated as cash
        // amount. If contents are not digits-only (e.g. user typed product
        // code), or no sale exists, fall through to global Key.Add handler
        // which does DoExactPayment().
        if (e.Key == Key.Add || e.Key == Key.OemPlus)
        {
            string cashRaw = (TxtBarcode.Text ?? "").Trim();
            if (cashRaw.Length > 0 && IndonesianMoneyFormatter.IsDigitsOnly(cashRaw))
            {
                e.Handled = true;
                HandleQuickCash(cashRaw);
                return;
            }
            // Otherwise let SaleView.OnKeyDown's Key.Add path run — DoExactPayment.
            return;
        }

        if (!KeyboardRouter.IsEnter(e)) return;
        e.Handled = true;
        string raw = (TxtBarcode.Text ?? "").Trim();
        TxtBarcode.Text = "";
        if (raw.Length == 0) return;

        ProcessScanInput(raw);
    }

    // One line from the code box (typed or HID-scanned) or from the webcam scan (F7).
    private void ProcessScanInput(string raw)
    {
        if (_inputMode == InputMode.AwaitingMiscPrice)
        {
            HandleMiscPriceInput(raw);
            return;
        }

        // Normal mode: "<code>" or "<code>*<qty>"
        string code; int qty = 1;
        int star = raw.IndexOf('*');
        if (star >= 0)
        {
            code = raw.Substring(0, star).Trim();
            string qtyStr = raw.Substring(star + 1).Trim();
            if (!int.TryParse(qtyStr, out qty) || qty < 1)
            {
                FooterStatus.Show(StatusLabel, "Qty tidak valid.");
                return;
            }
        }
        else
        {
            code = raw;
        }

        // Barang tanpa kode: code "1" goes straight to the price as it always did; a typed
        // category code (AL, AT, PR, PL, MY, LL) does too, under that category (PR-K4).
        string? category = SalesService.ResolveCategoryKey(code);
        if (code == SalesService.MiscProductCode || category != null)
        {
            BeginMiscEntry(qty, category);
            return;
        }

        using var _ = PerfMetrics.Measure(PerfMetrics.BarcodeScanLine);
        AddItemByCode(code, qty);
    }

    // Webcam fallback for a dead barcode scanner (F7 or the "Kamera" button). The decoded
    // code goes through the same path as a scanned code + Enter.
    private async void OnCameraButtonClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        await UiGuard.RunAsync("Sale.CameraScan", OpenCameraScanAsync,
            ex => ShowSaleErrorAsync("Gagal membuka kamera", ex));
    }

    private async Task OpenCameraScanAsync()
    {
        if (_cameraScanOpen || SearchPanel.IsVisible) return;
        // A scan while the price prompt is open would be taken as the price.
        if (_inputMode == InputMode.AwaitingMiscPrice)
        {
            FooterStatus.Show(StatusLabel, "Selesaikan harga barang tanpa kode dulu (Esc = batal).");
            TxtBarcode.Focus();
            return;
        }
        // Same as typing into the code box: drop the Kembalian banner and any half-typed text.
        if (_bannerState != BannerState.Subtotal) ResetBanner();
        TxtBarcode.Text = "";

        string? code;
        _cameraScanOpen = true;
        try { code = await CameraScanOverlay.Show(NavigationService.Owner); }
        finally { _cameraScanOpen = false; }
        // Closing the overlay already puts focus back in the code box.
        if (string.IsNullOrWhiteSpace(code) || _inputMode == InputMode.AwaitingMiscPrice) return;
        ProcessScanInput(CameraCodeToProductCode(code.Trim()));
    }

    // ZXing reports an EAN-13 that starts with 0 as its 12-digit UPC-A; a HID scanner
    // sends all 13 digits, and some products are stored that way.
    private string CameraCodeToProductCode(string code)
    {
        if (code.Length != 12 || !IndonesianMoneyFormatter.IsDigitsOnly(code)) return code;
        if (_productRepo.GetByCode(code) != null) return code;
        return _productRepo.GetByCode("0" + code) != null ? "0" + code : code;
    }

    // Every async void handler on the sale screen runs through UiGuard: an exception
    // (e.g. SqliteException "database is locked" on a scan) is logged to crash.log and
    // shown, and the sale stays open instead of the app dying mid-transaction (F08/F28).
    private async void AddItemByCode(string code, int qty = 1)
    {
        await UiGuard.RunAsync("Sale.AddItemByCode", () => AddItemByCodeAsync(code, qty),
            ex => ShowSaleErrorAsync("Gagal menambah barang " + code, ex));
    }

    private async Task AddItemByCodeAsync(string code, int qty)
    {
        if (_currentShift == null && !await PromptOpenShiftAsync()) return;
        var item = _salesService.AddItem(code, qty);
        if (item == null)
        {
            // SUBTOTAL keeps the running total (as in the old program); the unknown code
            // only goes to the status line.
            FooterStatus.Show(StatusLabel, "Barang tidak ditemukan: " + code);
            return;
        }
        RefreshGrid();
        UpdateTotals();
        FooterStatus.Show(StatusLabel, $"Ditambahkan: {item.ProductCode} — {item.ProductName}" + (qty > 1 ? $" x{qty}" : ""));
    }

    // The cart in memory is intact (SalesService takes back a line it could not save),
    // so redraw it, tell the cashier, and put the cursor back in the scan box.
    private async Task ShowSaleErrorAsync(string what, Exception ex)
    {
        try { RefreshGrid(); UpdateTotals(); }
        catch (Exception redrawEx) { CrashLog.Write("Sale.Redraw", redrawEx); }
        FooterStatus.Show(StatusLabel, "⚠ " + what);
        await MsgBox.Show(NavigationService.Owner,
            what + ": " + ex.Message +
            "\n\nTransaksi yang sedang berjalan tetap aman. Coba lagi; jika terus terjadi, hubungi admin." +
            "\nDetail tersimpan di " + CrashLog.LogPath,
            "Kesalahan");
        TxtBarcode.Focus();
    }

    // ── Shift ──────────────────────────────────────────────────────
    private bool _shiftPromptOpen;

    private async void PromptShiftOnArrival()
    {
        CheckShift();
        if (_currentShift != null) return;
        await UiGuard.RunAsync("Sale.OpenShift", async () => { await PromptOpenShiftAsync(); },
            ex => ShowSaleErrorAsync("Gagal membuka shift", ex));
    }

    // Barang tanpa kode needs an open shift just like a coded item, then the price.
    // category null = plain code "1"; askCategory (F4) shows the category picker first.
    private async void BeginMiscEntry(int qty, string? category, bool askCategory = false)
    {
        await UiGuard.RunAsync("Sale.MiscEntry", async () =>
        {
            if (_currentShift == null && !await PromptOpenShiftAsync()) return;
            if (askCategory)
            {
                category = await CategoryPickerOverlay.Show(NavigationService.Owner);
                TxtBarcode.Focus();
                if (category == null)
                {
                    FooterStatus.Show(StatusLabel, "Input barang tanpa kode dibatalkan.");
                    return;
                }
            }
            EnterPricePromptMode(qty, category);
        }, ex => ShowSaleErrorAsync("Gagal input barang tanpa kode", ex));
    }

    // Opens the shift right here (opening-cash dialog), staying on Penjualan. True when a
    // shift is open afterwards.
    private async Task<bool> PromptOpenShiftAsync()
    {
        if (_shiftPromptOpen) return false;
        _shiftPromptOpen = true;
        try
        {
            CheckShift();
            if (_currentShift == null)
            {
                await ShiftOpener.PromptAndOpenAsync(_cashier.Id, "Belum ada shift terbuka. Kas awal (Rp)");
                CheckShift();
            }
            if (_currentShift == null)
            {
                FooterStatus.Show(StatusLabel, "Shift belum dibuka — barang belum bisa diinput. Ketik kode barang untuk membuka shift.");
                return false;
            }
            FooterStatus.Show(StatusLabel, $"Shift {_currentShift.ShiftNumber} dibuka. Silakan scan barang.");
            return true;
        }
        finally
        {
            _shiftPromptOpen = false;
            TxtBarcode.Focus();
        }
    }

    private void EnterPricePromptMode(int qty, string? category)
    {
        // The price starts from an empty box: nothing typed before (or leaked from the
        // picker key) may prefix it.
        TxtBarcode.Text = "";
        _pendingMiscQty = qty;
        _pendingCategory = category;
        _inputMode = InputMode.AwaitingMiscPrice;
        FooterStatus.Show(StatusLabel, $"{CategoryName(category)} (qty={qty}) — ketik harga (Rp), Enter utk simpan, Esc utk batal.");
    }

    private static string CategoryName(string? category) =>
        category == null
            ? SalesService.MiscProductName
            : SalesService.CategoryKeys.FirstOrDefault(k => k.Code == category).Name ?? category;

    private void ExitPricePromptMode()
    {
        _inputMode = InputMode.Normal;
        _pendingMiscQty = 1;
        _pendingCategory = null;
    }

    // Rp 999.999.999 is far above any unlabelled item; more digits means a barcode was
    // scanned into the price prompt (e.g. a scan while the category picker was open).
    // Category path only: plain code "1" keeps its pre-K4 behaviour (owner 2026-10-09).
    private const int MaxMiscPriceDigits = 9;

    private void HandleMiscPriceInput(string text)
    {
        if (_pendingCategory != null && text.Length > MaxMiscPriceDigits)
        {
            FooterStatus.Show(StatusLabel, "Harga terlalu besar (barcode?). Ketik harga atau Esc utk batal.");
            return;
        }
        if (!long.TryParse(text, out long rupiah) || rupiah <= 0)
        {
            FooterStatus.Show(StatusLabel, "Harga tidak valid. Ketik angka > 0 atau Esc utk batal.");
            return;
        }
        try
        {
            long unitPriceCents = rupiah * 100;
            var item = _salesService.AddMiscItem(_pendingMiscQty, unitPriceCents, _pendingCategory);
            RefreshGrid();
            UpdateTotals();
            FooterStatus.Show(StatusLabel, $"Ditambahkan: {item.ProductName} — {_pendingMiscQty} x {Formatting.FormatCurrency(unitPriceCents)}");
        }
        catch (Exception ex)
        {
            FooterStatus.Show(StatusLabel, "Gagal: " + ex.Message);
        }
        ExitPricePromptMode();
    }

    private void RefreshGrid()
    {
        _rows.Clear();
        int no = 1;
        foreach (var item in _salesService.CurrentItems)
            _rows.Add(new SaleItemRow(no++, item.ProductCode, item.ProductName ?? "", item.Quantity,
                Formatting.FormatCurrencyShort(item.UnitPrice),
                Formatting.FormatCurrencyShort(item.Value),
                item.DiscValue > 0 ? Formatting.FormatCurrencyShort(item.DiscValue) : ""));
    }

    private void UpdateTotals()
    {
        var t = _salesService.GetTotals();
        // Don't overwrite the banner while it's showing TUNAI/KEMBALIAN.
        if (_bannerState == BannerState.Subtotal)
            LblSubtotal.Text = (t.NetAmount / 100).ToString("N0");
        LblTotalRow.Text = $"TOTAL\u2192  {Formatting.FormatCurrency(t.NetAmount)}";
        LblItemCount.Text = _salesService.CurrentItems.Count.ToString();
    }

    private void UpdateFooter()
    {
        string regId = _configRepo.Get("register_id") ?? "01";
        string today = _clock.Now.ToString("yyyy-MM-dd");
        int cnt = _saleRepo.GetDailyCount(today);
        LblFooter.Text = $"JAM\u2192 {_clock.Now:HH:mm:ss}  MESIN#{regId}  ID#{_cashier.Id}  JRNL#{cnt:D5}";
        UpdatePrinterLine();
    }

    // Shows the last real print on its own full-width row, so a long message cannot squeeze
    // the sale status or the change due. A failure stays red and bold until a later print
    // goes out; it never blocks scanning or paying.
    private void UpdatePrinterLine()
    {
        RefreshPrinterConfigured();
        var status = LastPrintStatus.Current;
        var line = PrinterStatusText.SaleFooter(_printerConfigured, _printerPortProblem, status.Last, status.IsPending);
        LblPrinterStatus.Text = "🖨 " + line.Text;
        bool failed = line.Severity == PrintSeverity.Error;
        LblPrinterStatus.FontWeight = failed ? FontWeight.Bold : FontWeight.Normal;
        LblPrinterStatus.FontSize = failed ? 14 : 11;
        LblPrinterStatus.Foreground = line.Severity switch
        {
            PrintSeverity.Ok => ThemeResources.Brush("SuccessBrush"),
            PrintSeverity.Warning => ThemeResources.Brush("WarningBrush"),
            PrintSeverity.Error => ThemeResources.Brush("DangerBrush"),
            _ => ThemeResources.Brush("FgDimBrush")
        };
    }

    private async void OpenPayment()
    {
        await UiGuard.RunAsync("Sale.OpenPayment", OpenPaymentAsync,
            ex => ShowSaleErrorAsync("Gagal bayar", ex));
    }

    private async Task OpenPaymentAsync()
    {
        if (_salesService.CurrentItems.Count == 0) { FooterStatus.Show(StatusLabel, "Tidak ada item."); return; }
        var totals = _salesService.GetTotals();
        var result = await PaymentWindow.Show(NavigationService.Owner, totals.NetAmount);
        if (result == null) { TxtBarcode.Focus(); return; }
        try
        {
            Sale sale;
            using (var _ = PerfMetrics.Measure(PerfMetrics.SaleCommit))
                sale = _salesService.CompleteSale(result.CashAmount, result.CardAmount, result.VoucherAmount, result.CardCode, result.CardType, "");
            // The sale is saved: the cart is finished whatever the printer does next.
            _salesService.ClearCurrentSale();
            FooterStatus.Show(StatusLabel, $"LUNAS: {sale.JournalNo} — Kembali: {Formatting.FormatCurrency(sale.ChangeAmount)}");
            PrintReceipt(sale, openDrawer: result.CashAmount > 0);
            RefreshGrid();
            if (sale.ChangeAmount > 0) ShowKembalianBanner(sale.ChangeAmount);
            else UpdateTotals();
            UpdateFooter();
            TxtBarcode.Focus();
        }
        catch (Exception ex) { await MsgBox.Show(NavigationService.Owner, "Gagal bayar: " + ex.Message); }
    }

    // ── Banner state machine ────────────────────────────────────────
    private void ShowTunaiBanner(long cashCents)
    {
        _bannerState = BannerState.Tunai;
        LblSubtotal.Text = $"TUNAI: {Formatting.FormatCurrency(cashCents)}";
        if (_subtotalDefaultBrush != null) LblSubtotal.Foreground = _subtotalDefaultBrush;
    }

    private void ShowKembalianBanner(long changeCents)
    {
        _bannerState = BannerState.Kembalian;
        LblSubtotal.Text = $"KEMBALIAN: {Formatting.FormatCurrency(changeCents)}";
        LblSubtotal.Foreground = ThemeResources.Brush("BrandBrush");
        StartBannerTimer();
    }

    private void StartBannerTimer()
    {
        _bannerTimer?.Stop();
        _bannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _bannerTimer.Tick += (_, _) => { _bannerTimer?.Stop(); ResetBanner(); };
        _bannerTimer.Start();
    }

    private void ResetBanner()
    {
        _bannerTimer?.Stop();
        _bannerTimer = null;
        _bannerState = BannerState.Subtotal;
        if (_subtotalDefaultBrush != null) LblSubtotal.Foreground = _subtotalDefaultBrush;
        UpdateTotals();
    }

    private async void HandleQuickCash(string digits)
    {
        await UiGuard.RunAsync("Sale.HandleQuickCash", () => HandleQuickCashAsync(digits),
            ex => ShowSaleErrorAsync("Gagal bayar", ex));
    }

    private async Task HandleQuickCashAsync(string digits)
    {
        if (_salesService.CurrentItems.Count == 0)
        {
            FooterStatus.Show(StatusLabel, "Tidak ada item.");
            return;
        }
        // Cap so "rupiah * 100" cannot wrap into a bogus positive cash amount (#19).
        if (!long.TryParse(digits, out long rupiah) || rupiah <= 0 || rupiah > long.MaxValue / 100)
        {
            FooterStatus.Show(StatusLabel, "Jumlah tunai tidak valid.");
            return;
        }
        long cashCents = rupiah * 100;
        var totals = _salesService.GetTotals();
        if (cashCents < totals.NetAmount)
        {
            FooterStatus.Show(StatusLabel, "Tunai kurang", 3);
            return;
        }
        try
        {
            ShowTunaiBanner(cashCents);
            Sale sale;
            using (var _ = PerfMetrics.Measure(PerfMetrics.SaleCommit))
                sale = _salesService.CompleteSale(cashCents, 0, 0, "", "", "");
            _salesService.ClearCurrentSale();
            FooterStatus.Show(StatusLabel, $"LUNAS: {sale.JournalNo} — Kembali: {Formatting.FormatCurrency(sale.ChangeAmount)}");
            PrintReceipt(sale, openDrawer: true);
            TxtBarcode.Text = "";
            RefreshGrid(); UpdateFooter();
            // Show kembalian (overrides the brief Tunai banner). UpdateTotals
            // is intentionally NOT called here — ShowKembalianBanner sets the
            // banner text directly, and ResetBanner() will refresh totals.
            if (sale.ChangeAmount > 0)
                ShowKembalianBanner(sale.ChangeAmount);
            else
                ResetBanner();
            TxtBarcode.Focus();
        }
        catch (Exception ex)
        {
            ResetBanner();
            await MsgBox.Show(NavigationService.Owner, "Gagal bayar: " + ex.Message);
        }
    }

    private void DoExactPayment()
    {
        if (_salesService.CurrentItems.Count == 0) return;
        try
        {
            var t = _salesService.GetTotals();
            Sale sale;
            using (var _ = PerfMetrics.Measure(PerfMetrics.SaleCommit))
                sale = _salesService.CompleteSale(t.NetAmount, 0, 0, "", "", "");
            _salesService.ClearCurrentSale();
            FooterStatus.Show(StatusLabel, $"LUNAS (PAS): {sale.JournalNo}");
            PrintReceipt(sale, openDrawer: true);
            RefreshGrid(); UpdateTotals(); UpdateFooter();
            TxtBarcode.Focus();
        }
        catch (Exception ex) { _ = MsgBox.Show(NavigationService.Owner, "Gagal: " + ex.Message); }
    }

    // The sale is already saved. It goes to the print queue as one job (cash drawer kick in
    // front of the receipt, one port session) and the screen goes on at once; how it ended
    // goes to the printer line. The printer cannot fail or undo the sale.
    private void PrintReceipt(Sale sale, bool openDrawer) => _ = PrintReceiptAsync(sale, openDrawer);

    private async Task PrintReceiptAsync(Sale sale, bool openDrawer)
    {
        try
        {
            var result = await _receiptPrinter.PrintSaleAsync(sale, openDrawer);
            // No printer chosen is not a fault, and the drawer cannot open without one; for
            // any other reason the kick did not (certainly) go out, the cashier is told why,
            // and told "maybe" when it is not known whether it did.
            var drawer = result.Drawer;
            if (openDrawer && drawer != null && !drawer.DataSent && drawer.Failure != PrintFailure.NotConfigured)
                FooterStatus.Show(StatusLabel, "⚠ " + drawer.DrawerProblem);
        }
        catch (Exception ex)
        {
            CrashLog.Write("Sale.PrintReceipt", ex);
        }
    }

    // F11: the drawer on its own, as one more job in the print queue so it can never cut
    // into a receipt that is going out. "Laci dibuka." only once the kick went out.
    private async Task OpenDrawerAsync()
    {
        try
        {
            var settings = PrinterSettings.Load(_configRepo);
            if (string.IsNullOrWhiteSpace(settings.Name))
            {
                FooterStatus.Show(StatusLabel, "Printer belum diatur: laci tidak bisa dibuka.");
                return;
            }
            var drawer = new CashDrawer(_configRepo);
            var bound = PrintTiming.JobBound(EscPosCommands.KickDrawerPin0.Length, settings.Baud);
            var outcome = await PrintQueue.Current.Enqueue(new PrintJob("Laci", drawer.OpenWithOutcome, bound, showInFooter: false, target: settings.Name));
            FooterStatus.Show(StatusLabel, outcome.DataSent
                ? "Laci dibuka."
                : "⚠ " + outcome.DrawerProblem);
        }
        catch (Exception ex)
        {
            CrashLog.Write("Sale.OpenDrawer", ex);
            FooterStatus.Show(StatusLabel, "⚠ Laci tidak terbuka: " + ex.Message);
        }
    }

    // ── Inline product search ──────────────────────────────────────

    private void ShowSearch(bool byCode)
    {
        _searchByCode = byCode;
        LblSearchMode.Text = byCode ? "Cari Kode (F1):" : "Cari Nama (F2):";
        TxtSearchInput.Text = "";
        SearchPanel.IsVisible = true;
        TxtSearchInput.Focus();
        LoadSearchResults("");
    }

    private void HideSearch()
    {
        _debounce?.Stop();
        SearchPanel.IsVisible = false;
        _searchRows.Clear();
        TxtBarcode.Focus();
    }

    private void OnSearchTextChanged()
    {
        _debounce?.Stop();
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _debounce.Tick += (_, _) =>
        {
            _debounce?.Stop();
            LoadSearchResults(TxtSearchInput.Text?.Trim() ?? "");
        };
        _debounce.Start();
    }

    private void LoadSearchResults(string query)
    {
        _searchRows.Clear();
        if (string.IsNullOrEmpty(query)) return; // lazy: don't preload 24k products on F1/F2
        List<Product> results;
        if (_searchByCode) results = _productRepo.SearchByCodePrefix(query, 50);
        else
        {
            using var _ = PerfMetrics.Measure(PerfMetrics.ProductSearch);
            results = _productRepo.SearchByName(query, 50);
        }
        foreach (var p in results)
            _searchRows.Add(new SearchRow(p.ProductCode, p.Name, Formatting.FormatCurrencyShort(p.Price), p));
        if (_searchRows.Count > 0) DgvSearch.SelectedIndex = 0;
    }

    private void OnSearchInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (KeyboardRouter.IsEnter(e)) { e.Handled = true; SelectSearchResult(); }
        else if (KeyboardRouter.IsEscape(e)) { e.Handled = true; HideSearch(); }
        else if (e.Key == Key.Down && _searchRows.Count > 0) { e.Handled = true; DgvSearch.Focus(); }
    }

    private void OnSearchGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (KeyboardRouter.IsEnter(e)) { e.Handled = true; SelectSearchResult(); }
        else if (KeyboardRouter.IsEscape(e)) { e.Handled = true; HideSearch(); }
    }

    private void SelectSearchResult()
    {
        if (DgvSearch.SelectedItem is SearchRow row)
        {
            HideSearch();
            // Code "1" and the category keys are sold by typed price, never as a Rp 0
            // line from the product row (review M3).
            if (SalesService.IsNonStockCode(row.Tag.ProductCode))
                BeginMiscEntry(1, SalesService.ResolveCategoryKey(row.Tag.ProductCode));
            else
                AddItemByCode(row.Tag.ProductCode);
        }
    }

    // ── Keyboard handler ──────────────────────────────────────────

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        PerfMetrics.Record(PerfMetrics.KeypressEcho, 0); // key routed to handler — latency is sub-ms
        if (SearchPanel.IsVisible) return;
        // UiGuard runs the handler synchronously up to its first await, so e.Handled
        // is still set before this method returns to Avalonia's routing.
        await UiGuard.RunAsync("Sale.OnKeyDown", () => HandleSaleKeyAsync(e),
            ex => ShowSaleErrorAsync("Perintah gagal", ex));
    }

    private async Task HandleSaleKeyAsync(KeyEventArgs e)
    {
        if (KeyboardRouter.IsF1(e)) { e.Handled = true; ShowSearch(true); }
        else if (KeyboardRouter.IsF2(e)) { e.Handled = true; ShowSearch(false); }
        else if (KeyboardRouter.IsF3(e)) { e.Handled = true; await ChangeQty(); }
        else if (KeyboardRouter.IsF4(e)) { e.Handled = true; BeginMiscEntry(1, null, askCategory: true); }
        else if (KeyboardRouter.IsF5(e))
        {
            e.Handled = true;
            using (var _ = PerfMetrics.Measure(PerfMetrics.F8PaymentVisible))
                OpenPayment();
        }
        else if (KeyboardRouter.IsF7(e)) { e.Handled = true; await OpenCameraScanAsync(); }
        else if (KeyboardRouter.IsF8(e)) { e.Handled = true; await VoidItem(); }
        else if (KeyboardRouter.IsF9(e))
        {
            e.Handled = true;
            await CalculatorDialogWindow.Show(NavigationService.Owner);
            TxtBarcode.Focus();
        }
        else if (KeyboardRouter.IsF10(e))
        {
            e.Handled = true;
            if (_salesService.CurrentItems.Count > 0)
            {
                bool ok = await MsgBox.Confirm(NavigationService.Owner, "Batalkan seluruh transaksi?");
                if (ok) { _salesService.ClearCurrentSale(); RefreshGrid(); UpdateTotals(); FooterStatus.Show(StatusLabel, "Transaksi dibatalkan."); }
            }
        }
        else if (KeyboardRouter.IsF11(e)) { e.Handled = true; _ = OpenDrawerAsync(); }
        else if (e.Key == Key.Add || e.Key == Key.OemPlus) { e.Handled = true; DoExactPayment(); }
        else if (KeyboardRouter.IsEscape(e))
        {
            e.Handled = true;
            string prompt = _salesService.CurrentItems.Count > 0
                ? "Tinggalkan transaksi yang sedang berjalan dan kembali ke menu utama?"
                : "Kembali ke menu utama?";
            bool ok = await MsgBox.Confirm(NavigationService.Owner, prompt);
            if (!ok) return;
            _clockTimer?.Stop();
            _debounce?.Stop();
            _bannerTimer?.Stop();
            NavigationService.GoHome();
        }
    }

    private async Task ChangeQty()
    {
        if (DgvItems.SelectedIndex < 0) return;
        int idx = DgvItems.SelectedIndex;
        var item = _salesService.CurrentItems[idx];
        var (ok, vals) = await InputDialogWindow.Show(NavigationService.Owner, "Ubah Qty",
            new[] { $"Qty baru untuk {item.ProductCode}" }, new[] { item.Quantity.ToString() });
        if (!ok) return;
        if (!int.TryParse(vals[0], out int qty) || qty <= 0) { await MsgBox.Show(NavigationService.Owner, "Qty tidak valid."); return; }
        _salesService.UpdateItemQty(idx, qty);
        RefreshGrid(); UpdateTotals();
    }

    private async Task VoidItem()
    {
        if (DgvItems.SelectedIndex < 0) return;
        int idx = DgvItems.SelectedIndex;
        bool ok = await MsgBox.Confirm(NavigationService.Owner, "Void item ini?");
        if (!ok) return;
        _salesService.RemoveItem(idx);
        RefreshGrid(); UpdateTotals();
    }
}
