using System;
using System.Diagnostics;
using System.Threading;
using Kasir.Avalonia.Infrastructure;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Infrastructure;

// Closing the till waits for the printer and for the "normal close" message side by side,
// under one bound: never one after the other, never longer than the bound, never an exception.
[TestFixture]
public class ExitWaitTests
{
    [Test]
    public void BothWaits_RunSideBySide_NotOneAfterTheOther()
    {
        var clock = Stopwatch.StartNew();
        ExitWait.Run(() => Thread.Sleep(600), () => Thread.Sleep(600), TimeSpan.FromSeconds(5));
        Assert.That(clock.ElapsedMilliseconds, Is.InRange(550, 1100));
    }

    [Test]
    public void BothWaits_AreStarted()
    {
        int print = 0, close = 0;
        ExitWait.Run(() => Interlocked.Increment(ref print), () => Interlocked.Increment(ref close), TimeSpan.FromSeconds(5));
        Assert.That((print, close), Is.EqualTo((1, 1)));
    }

    [Test]
    public void AWaitThatHangs_IsLeftBehindAtTheBound()
    {
        using var never = new ManualResetEventSlim(false);
        var clock = Stopwatch.StartNew();
        ExitWait.Run(() => never.Wait(TimeSpan.FromSeconds(20)), () => never.Wait(TimeSpan.FromSeconds(20)), TimeSpan.FromMilliseconds(400));
        Assert.That(clock.ElapsedMilliseconds, Is.InRange(350, 1500));
        never.Set();
    }

    [Test]
    public void AWaitThatThrows_DoesNotStopTheOther_AndNothingEscapes()
    {
        int close = 0;
        Assert.DoesNotThrow(() => ExitWait.Run(
            () => throw new InvalidOperationException("printer"),
            () => Interlocked.Increment(ref close),
            TimeSpan.FromSeconds(5)));
        Assert.That(close, Is.EqualTo(1));
    }

    [Test]
    public void TheBound_IsThreeAndAHalfSeconds()
    {
        Assert.That(ExitWait.Bound, Is.EqualTo(TimeSpan.FromMilliseconds(3500)));
    }
}
