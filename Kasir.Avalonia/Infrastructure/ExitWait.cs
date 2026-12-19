using System;
using System.Threading.Tasks;
using Kasir.Hardware;

namespace Kasir.Avalonia.Infrastructure;

/// <summary>
/// What the till waits for while closing: a receipt still going to the printer, and telling the
/// website this is a normal close. The two run side by side under one bound, so closing takes
/// about 3.5 seconds at the very worst, not one wait after the other. Never throws.
/// Called from both places that close the till (the ShutdownRequested handler and
/// ShellWindow.OnClosed); a second call finds nothing left to wait for.
/// </summary>
public static class ExitWait
{
    public static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan PrintDrain = TimeSpan.FromSeconds(3);

    public static void Run() => Run(
        () => PrintQueue.Current.WaitForIdle(PrintDrain),
        CloudUploadService.ReportCleanClose,
        Bound);

    public static void Run(Action printDrain, Action cleanClose, TimeSpan bound)
    {
        try
        {
            var print = Task.Run(() => { try { printDrain(); } catch { } });
            var close = Task.Run(() => { try { cleanClose(); } catch { } });
            Task.WaitAll(new[] { print, close }, bound);
        }
        catch { }
    }
}
