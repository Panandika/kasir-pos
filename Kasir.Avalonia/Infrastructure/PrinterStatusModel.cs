using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Kasir.Hardware;

namespace Kasir.Avalonia.Infrastructure;

// Shell status bar badge. The 30-second poll only learns whether the port exists; that is
// never shown as "ok". The tick comes from the last real print (LastPrintStatus). A tick
// that was earned before the port went missing is not shown again when the port comes back:
// the printer may have been swapped or switched off meanwhile, so it takes a new print.
public sealed class PrinterStatusModel : INotifyPropertyChanged
{
    private static readonly Lazy<PrinterStatusModel> _instance = new(() => new PrinterStatusModel());
    public static PrinterStatusModel Current => _instance.Value;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private PortCheck _port = PortCheck.Missing;
    // The print whose tick was withdrawn because the port went missing after it.
    private volatile PrintOutcome? _staleOutcome;
    private Timer? _timer;
    private Func<IReceiptPrinter?>? _printerFactory;
    private int _polling; // 0=idle, 1=in-flight

    private PrinterStatusModel()
    {
        LastPrintStatus.Current.Changed += RaiseDisplayChanged;
    }

    public PortCheck Port
    {
        get => _port;
        private set
        {
            if (_port == value) return;
            if (value != PortCheck.Present) WithdrawTick();
            _port = value;
            OnPropertyChanged();
            RaiseDisplayChanged();
        }
    }

    // Only a print that went out without a problem can be withdrawn; a failure stays red.
    private void WithdrawTick()
    {
        var last = LastPrintStatus.Current.Last;
        if (last != null && !last.IsProblem) _staleOutcome = last;
    }

    // The last print as far as the badge may trust it.
    private PrintOutcome? EffectiveLast
    {
        get
        {
            var last = LastPrintStatus.Current.Last;
            return ReferenceEquals(last, _staleOutcome) ? null : last;
        }
    }

    private PrintStatusLine Line => PrinterStatusText.Badge(_port, EffectiveLast, LastPrintStatus.Current.IsPending);

    public string DisplayText => Line.Text;

    // What the badge means, for its tooltip.
    public string ToolTip
    {
        get
        {
            var last = LastPrintStatus.Current.Last;
            if (!LastPrintStatus.Current.IsPending && last != null && ReferenceEquals(last, _staleOutcome))
                return "Printer sempat terputus. Belum ada struk yang dikirim sejak itu, jadi belum bisa dipastikan.";
            return PrinterStatusText.BadgeTip(_port, last, LastPrintStatus.Current.IsPending);
        }
    }

    // A missing port with nothing wrong stays a plain "Printer offline" with no dot, as before.
    public bool ShowDot => _port != PortCheck.Missing || (EffectiveLast?.IsProblem ?? false);

    public IBrush DotBrush => Line.Severity switch
    {
        PrintSeverity.Ok      => ResolveBrush("SuccessBrush"),
        PrintSeverity.Error   => ResolveBrush("DangerBrush"),
        PrintSeverity.Warning => ResolveBrush("WarningBrush"),
        _                     => ResolveBrush("FgDimBrush")
    };

    private void RaiseDisplayChanged()
    {
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(ToolTip));
        OnPropertyChanged(nameof(ShowDot));
        OnPropertyChanged(nameof(DotBrush));
    }

    /// <summary>
    /// Start the poll loop. Factory may return null when no printer is configured;
    /// the model then reports the port as missing.
    /// </summary>
    public void Start(Func<IReceiptPrinter?> printerFactory)
    {
        _printerFactory = printerFactory ?? throw new ArgumentNullException(nameof(printerFactory));
        _timer?.Dispose();
        _timer = new Timer(_ => Poll(), null, TimeSpan.Zero, PollInterval);
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private void Poll()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            var factory = _printerFactory;
            if (factory is null)
            {
                Port = PortCheck.Missing;
                return;
            }

            IReceiptPrinter? printer;
            try
            {
                printer = factory();
            }
            catch
            {
                Port = PortCheck.Error;
                return;
            }

            if (printer is null)
            {
                Port = PortCheck.Missing;
                return;
            }

            try
            {
                Port = printer.IsAvailable() ? PortCheck.Present : PortCheck.Missing;
            }
            catch
            {
                Port = PortCheck.Error;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private static IBrush ResolveBrush(string key)
    {
        var app = Application.Current;
        if (app is not null && app.Resources.TryGetResource(key, app.ActualThemeVariant, out var res) && res is IBrush brush)
        {
            return brush;
        }
        return Brushes.Gray;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
