using System;
using System.Diagnostics;
using System.Threading;
using Kasir.Avalonia.Infrastructure;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Infrastructure;

// Closing the till waits for the printer and for the "normal close" message side by side,
// under one bound: never one after the other, never longer than the bound, never an exception,
// and only once per run of the program.
[TestFixture]
[NonParallelizable]
public class ExitWaitTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    [SetUp]
    public void Fresh() => ExitWait.ResetForTests();

    [TearDown]
    public void Leave() => ExitWait.ResetForTests();

    [Test]
    public void BothWaits_RunSideBySide_NotOneAfterTheOther()
    {
        // Each side only gets past the barrier if the other is running at the same moment.
        using var bothRunning = new Barrier(2);
        bool print = false, close = false;
        ExitWait.Run(
            () => print = bothRunning.SignalAndWait(Long),
            () => close = bothRunning.SignalAndWait(Long),
            Long);
        Assert.That((print, close), Is.EqualTo((true, true)));
    }

    [Test]
    public void TheWait_IsForBoth_NotForWhicheverEndsFirst()
    {
        int slowDone = 0;
        ExitWait.Run(
            () => { },
            () => { Thread.Sleep(300); Interlocked.Exchange(ref slowDone, 1); },
            Long);
        Assert.That(slowDone, Is.EqualTo(1), "print side quick, closing signal slow");

        slowDone = 0;
        ExitWait.Run(
            () => { Thread.Sleep(300); Interlocked.Exchange(ref slowDone, 1); },
            () => { },
            Long);
        Assert.That(slowDone, Is.EqualTo(1), "closing signal quick, print side slow");
    }

    [Test]
    public void AWaitThatHangs_IsLeftBehindAtTheBound()
    {
        using var release = new ManualResetEventSlim(false);
        using var left = new CountdownEvent(2);
        try
        {
            var clock = Stopwatch.StartNew();
            ExitWait.Run(
                () => { try { release.Wait(TimeSpan.FromSeconds(30)); } finally { left.Signal(); } },
                () => { try { release.Wait(TimeSpan.FromSeconds(30)); } finally { left.Signal(); } },
                TimeSpan.FromMilliseconds(400));
            Assert.That(clock.ElapsedMilliseconds, Is.InRange(350, 10_000), "gave up at the bound, far short of 30 s");
        }
        finally
        {
            release.Set();
            left.Wait(Long);
        }
    }

    [Test]
    public void AWaitThatThrows_DoesNotStopTheOther_AndNothingEscapes()
    {
        int close = 0;
        Assert.DoesNotThrow(() => ExitWait.Run(
            () => throw new InvalidOperationException("printer"),
            () => Interlocked.Increment(ref close),
            Long));
        Assert.That(close, Is.EqualTo(1));
    }

    [Test]
    public void TheBound_IsThreeAndAHalfSeconds()
    {
        Assert.That(ExitWait.Bound, Is.EqualTo(TimeSpan.FromMilliseconds(3500)));
    }

    private static (int print, int close) Count(long at, out bool waited)
    {
        int print = 0, close = 0;
        waited = ExitWait.RunOnce(() => Interlocked.Increment(ref print), () => Interlocked.Increment(ref close), Long, () => at);
        return (print, close);
    }

    [Test]
    public void TheSecondCaller_DoesNotWaitAgain()
    {
        // Both exit paths call RunOnce, moments apart.
        Assert.That(Count(1_000, out var first), Is.EqualTo((1, 1)));
        Assert.That(first, Is.True);
        Assert.That(Count(1_001, out var second), Is.EqualTo((0, 0)), "the waits must not start again");
        Assert.That(second, Is.False);
        Assert.That(Count(1_000 + ExitWait.OnceWindowTicks - 1, out _), Is.EqualTo((0, 0)), "still inside the window");
    }

    [Test]
    public void ALaterClosing_WaitsAgain_OnceTheWindowHasPassed()
    {
        Assert.That(Count(1_000, out _), Is.EqualTo((1, 1)));
        Assert.That(Count(1_000 + ExitWait.OnceWindowTicks, out var later), Is.EqualTo((1, 1)));
        Assert.That(later, Is.True);
    }

    [Test]
    public void AfterAReset_TheNextCallWaits()
    {
        Assert.That(Count(1_000, out _), Is.EqualTo((1, 1)));
        ExitWait.ResetForTests();
        Assert.That(Count(1_001, out var again), Is.EqualTo((1, 1)));
        Assert.That(again, Is.True);
    }

    [Test]
    public void AClockReadingOfZero_StillCountsAsARun()
    {
        Assert.That(Count(0, out var first), Is.EqualTo((1, 1)));
        Assert.That(first, Is.True);
        Assert.That(Count(5, out var second), Is.EqualTo((0, 0)));
        Assert.That(second, Is.False);
    }

    [Test]
    public void Run_SaysWhetherBothFinishedInTime()
    {
        Assert.That(ExitWait.Run(() => { }, () => { }, Long), Is.True);

        using var release = new ManualResetEventSlim(false);
        using var left = new CountdownEvent(1);
        try
        {
            Assert.That(ExitWait.Run(
                () => { try { release.Wait(TimeSpan.FromSeconds(30)); } finally { left.Signal(); } },
                () => { },
                TimeSpan.FromMilliseconds(200)), Is.False);
        }
        finally
        {
            release.Set();
            left.Wait(Long);
        }
    }

    [Test]
    public void AQuickClose_WritesNoLogLine()
    {
        Assert.That(ExitWait.SlowCloseLine(true, 1, 0), Is.Null, "uploader off: the call comes back at once");
        Assert.That(ExitWait.SlowCloseLine(true, 1, 850), Is.Null);
        Assert.That(ExitWait.SlowCloseLine(true, 1, 2899), Is.Null);
    }

    [Test]
    public void ASlowClose_NamesTheSlowSide()
    {
        Assert.That(ExitWait.SlowCloseLine(true, 2, 120),
            Is.EqualTo("Closing was slow. Printer: a receipt was still going out after 3 s. Closing signal: the call came back after 120 ms."));
        Assert.That(ExitWait.SlowCloseLine(true, 1, 2900),
            Is.EqualTo("Closing was slow. Printer: idle. Closing signal: the call came back after 2900 ms."));
        Assert.That(ExitWait.SlowCloseLine(false, 1, -1),
            Is.EqualTo("Closing was slow. Printer: idle. Closing signal: the call had not come back in time."));
        Assert.That(ExitWait.SlowCloseLine(false, 0, -1),
            Is.EqualTo("Closing was slow. Printer: no answer in time. Closing signal: the call had not come back in time."));
        Assert.That(ExitWait.SlowCloseLine(false, 1, 100), Is.Not.Null, "the bound was hit: always a line");
    }

    [Test]
    public void TheGuard_ReportsWhetherBothFinishedInTime()
    {
        bool? inTime = null;
        Assert.That(ExitWait.RunOnce(() => { }, () => { }, Long, () => 1_000, r => inTime = r), Is.True);
        Assert.That(inTime, Is.True);

        inTime = null;
        Assert.That(ExitWait.RunOnce(() => { }, () => { }, Long, () => 1_001, r => inTime = r), Is.False);
        Assert.That(inTime, Is.Null, "a call that does not wait reports nothing");
    }
}
