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

    [Test]
    public void TheSecondCaller_DoesNotWaitAgain()
    {
        // Both exit paths call RunOnce. Nothing is printing and no uploader runs in tests, so the
        // first call is quick; what matters is that the guard is taken and a later call returns
        // without starting the waits again.
        ExitWait.RunOnce();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++) ExitWait.RunOnce();
        Assert.That(clock.ElapsedMilliseconds, Is.LessThan(1000), "1000 later calls start no waits");
    }
}
