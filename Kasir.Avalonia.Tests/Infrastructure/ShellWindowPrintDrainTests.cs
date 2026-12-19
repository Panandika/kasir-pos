using Kasir.Avalonia.Infrastructure;
using System;
using System.Diagnostics;
using System.Threading;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Kasir.Hardware;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Infrastructure;

// Closing the program gives a receipt that is still going to the printer a few seconds to
// finish, then exits whatever the printer is doing: it never waits for a hung printer.
[TestFixture]
[NonParallelizable]
public class ShellWindowPrintDrainTests
{
    private static readonly PrintQueue Queue = PrintQueue.Current;

    // The program waits once per run; each test here is its own "run".
    [SetUp]
    public void FreshExitWait() => ExitWait.ResetForTests();

    private static ShellWindow OpenShell()
    {
        var window = new ShellWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaTest]
    public void Closing_WaitsForAReceiptThatIsStillGoingOut()
    {
        var window = OpenShell();
        var job = Queue.Enqueue(new PrintJob("DRAIN-1", () =>
        {
            Thread.Sleep(600);
            return PrintOutcome.Confirmed();
        }, TimeSpan.FromSeconds(10), showInFooter: false));

        window.Close();

        Assert.That(job.IsCompleted, Is.True, "the receipt was given time to finish before the program went on");
    }

    [AvaloniaTest]
    public void Closing_NeverWaitsLongerThanAFewSeconds_ForAHungPrinter()
    {
        var window = OpenShell();
        using var release = new ManualResetEventSlim(false);
        var hung = Queue.Enqueue(new PrintJob("DRAIN-2", () =>
        {
            release.Wait(TimeSpan.FromSeconds(30));
            return PrintOutcome.Confirmed();
        }, TimeSpan.FromSeconds(30), showInFooter: false));

        var clock = Stopwatch.StartNew();
        try
        {
            Assert.DoesNotThrow(() => window.Close());
            clock.Stop();

            Assert.That(clock.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(2)), "it did wait a little");
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(6)), "but gave up at about 3 s");
            Assert.That(hung.IsCompleted, Is.False, "the stuck job is left behind, not waited for");
        }
        finally
        {
            release.Set();
            hung.Wait(TimeSpan.FromSeconds(5));
        }
    }

    [AvaloniaTest]
    public void Closing_WithNothingQueued_IsImmediate()
    {
        var window = OpenShell();

        var clock = Stopwatch.StartNew();
        window.Close();

        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
    }
}
