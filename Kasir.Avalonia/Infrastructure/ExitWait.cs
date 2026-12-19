using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Kasir.Hardware;
using Kasir.Utils;

namespace Kasir.Avalonia.Infrastructure;

/// <summary>
/// What the till waits for while closing: a receipt still going to the printer, and telling the
/// website this is a normal close. The two run side by side under one bound, so closing takes
/// about 3.5 seconds at the very worst (plus one log line when something was slow), not one wait
/// after the other. Never throws.
/// Both places that close the till call <see cref="RunOnce()"/> (the ShutdownRequested handler and
/// ShellWindow.OnClosed), one after the other on the UI thread; only the first call of a closing
/// waits, so a printer that is still stuck is not waited for a second time.
/// </summary>
public static class ExitWait
{
    public static readonly TimeSpan Bound = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan PrintDrain = TimeSpan.FromSeconds(3);
    // The closing signal gives up at 3 s; a call that took nearly that long counts as slow
    // (timers fire a little early or late).
    private const long CloseSlowMs = 2900;

    // The first call counts for this long; after that a new closing may wait again (a closing
    // that did not end the program must not use up the wait of the real exit later).
    public static readonly long OnceWindowTicks = Stopwatch.Frequency * 30;
    private static long _lastRunAt;   // Stopwatch timestamp of the last wait; 0 = none yet

    /// <summary>Waits once per closing of the program; a second call soon after returns at once.</summary>
    public static void RunOnce()
    {
        // 0 = did not finish in time, 1 = printer idle, 2 = a receipt was still going out.
        int print = 0;
        long closeMs = -1;   // -1 = did not finish in time
        bool all = false;
        var waited = RunOnce(
            () => Volatile.Write(ref print, PrintQueue.Current.WaitForIdle(PrintDrain) ? 1 : 2),
            () =>
            {
                var took = Stopwatch.StartNew();
                CloudUploadService.ReportCleanClose();
                Volatile.Write(ref closeMs, took.ElapsedMilliseconds);
            },
            Bound, Stopwatch.GetTimestamp, r => all = r);
        if (!waited) return;

        // A slow close reported from the store: this says which side ran out of time.
        try
        {
            var line = SlowCloseLine(all, Volatile.Read(ref print), Volatile.Read(ref closeMs));
            if (line != null) CrashLog.WriteMessage("Exit", line);
        }
        catch { }
    }

    /// <summary>
    /// The log line for a slow closing, or null when nothing was slow. It reports only what was
    /// measured here: whether the printer went idle, and how long the closing-signal call took to
    /// come back (not whether the website received it; the uploader logs that itself).
    /// print: 0 = no answer in time, 1 = idle, 2 = a receipt was still going out.
    /// closeMs: how long the call took, -1 = it had not come back in time.
    /// </summary>
    public static string? SlowCloseLine(bool bothInTime, int print, long closeMs)
    {
        bool closeLate = closeMs < 0 || closeMs >= CloseSlowMs;
        if (bothInTime && print == 1 && !closeLate) return null;
        return "Closing was slow. Printer: "
            + (print == 1 ? "idle" : print == 2 ? "a receipt was still going out after 3 s" : "no answer in time")
            + ". Closing signal: "
            + (closeMs < 0 ? "the call had not come back in time" : "the call came back after " + closeMs + " ms")
            + ".";
    }

    /// <summary>
    /// The guard on its own, with the clock and the two waits handed in. Returns true when this
    /// call did the waiting, false when an earlier call inside the window already had.
    /// </summary>
    public static bool RunOnce(Action printDrain, Action cleanClose, TimeSpan bound, Func<long> clock, Action<bool>? finishedInTime = null)
    {
        var now = clock();
        if (now == 0) now = 1;   // 0 means "never ran"
        var last = Interlocked.Read(ref _lastRunAt);
        if (last != 0 && now - last < OnceWindowTicks) return false;
        if (Interlocked.CompareExchange(ref _lastRunAt, now, last) != last) return false;
        var inTime = Run(printDrain, cleanClose, bound);
        finishedInTime?.Invoke(inTime);
        return true;
    }

    /// <summary>Tests close several windows in one process: each needs its own wait.</summary>
    public static void ResetForTests() => Interlocked.Exchange(ref _lastRunAt, 0);

    /// <summary>Runs the two waits side by side; true when both finished inside the bound.</summary>
    public static bool Run(Action printDrain, Action cleanClose, TimeSpan bound)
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
            return Task.WaitAll(new[] { print, close }, bound);
        }
        catch { return false; }
    }
}
