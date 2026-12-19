using System;
using System.Threading;
using System.Threading.Tasks;
using Kasir.Hardware;

namespace Kasir.Avalonia.Infrastructure;

/// <summary>
/// What the till waits for while closing: a receipt still going to the printer, and telling the
/// website this is a normal close. The two run side by side under one bound, so closing takes
/// about 3.5 seconds at the very worst, not one wait after the other. Never throws.
/// Both places that close the till call <see cref="RunOnce"/> (the ShutdownRequested handler and
/// ShellWindow.OnClosed); only the first call of a closing waits, so a printer that is still stuck is not
/// waited for a second time.
/// </summary>
public static class ExitWait
{
    public static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan PrintDrain = TimeSpan.FromSeconds(3);
    // A closing that was called off (a Windows shutdown the user cancelled) must not use up the
    // wait for the real exit later: the first call counts for this long, then a new one may wait.
    private static readonly long OnceWindowTicks = System.Diagnostics.Stopwatch.Frequency * 30;
    private static long _lastRunAt;   // Stopwatch timestamp of the last wait; 0 = none yet

    /// <summary>Waits once per closing of the program; a second call soon after returns at once.</summary>
    public static void RunOnce()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now == 0) now = 1;
        var last = Interlocked.Read(ref _lastRunAt);
        if (last != 0 && now - last < OnceWindowTicks) return;
        if (Interlocked.CompareExchange(ref _lastRunAt, now, last) != last) return;
        Run(() => PrintQueue.Current.WaitForIdle(PrintDrain), CloudUploadService.ReportCleanClose, Bound);
    }

    /// <summary>Tests close several windows in one process: each needs its own wait.</summary>
    public static void ResetForTests() => Interlocked.Exchange(ref _lastRunAt, 0);

    public static void Run(Action printDrain, Action cleanClose, TimeSpan bound)
    {
        try
        {
            // Each wait blocks its thread, so each gets a thread of its own: the shared pool stays
            // free for the work the closing signal itself hands to it (two blocked pool threads on
            // a two-core till would otherwise hold that work up).
            var print = Task.Factory.StartNew(() => { try { printDrain(); } catch { } },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var close = Task.Factory.StartNew(() => { try { cleanClose(); } catch { } },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (!Task.WaitAll(new[] { print, close }, bound))
            {
                // A slow close reported from the store: this says which side ran out of time.
                try
                {
                    Kasir.Utils.CrashLog.WriteMessage("Exit",
                        "Closing stopped waiting after " + (int)bound.TotalMilliseconds + " ms. Printer done: "
                        + print.IsCompleted + ", closing signal done: " + close.IsCompleted + ".");
                }
                catch { }
            }
        }
        catch { }
    }
}
