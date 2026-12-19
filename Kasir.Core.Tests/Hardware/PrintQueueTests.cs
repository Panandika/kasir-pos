using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.Hardware;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    // One FIFO worker for all printer work: jobs never overlap, run in the order they were
    // queued, record their outcome before the next one starts, and a job that hangs is given
    // up on after its bound so later jobs still go out.
    [TestFixture]
    public class PrintQueueTests
    {
        private LastPrintStatus _status;
        private ConcurrentQueue<string> _log;
        private PrintQueue _queue;

        [SetUp]
        public void SetUp()
        {
            _status = new LastPrintStatus();
            _log = new ConcurrentQueue<string>();
            _queue = new PrintQueue(_status, _log.Enqueue);
        }

        // Gates a job waits on. Whatever a test asserts, they are all opened at the end, so no
        // job is left waiting on a handle that is no longer there.
        private readonly List<ManualResetEventSlim> _gates = new List<ManualResetEventSlim>();

        private ManualResetEventSlim Gate()
        {
            var gate = new ManualResetEventSlim(false);
            lock (_gates) _gates.Add(gate);
            return gate;
        }

        [TearDown]
        public void TearDown()
        {
            lock (_gates) foreach (var gate in _gates) gate.Set();
            _queue.Dispose();
        }

        private static PrintJob Job(string reference, Func<PrintOutcome> work, int boundMs = 5000, bool footer = true) =>
            new PrintJob(reference, work, TimeSpan.FromMilliseconds(boundMs), footer);

        private static PrintJob JobFor(string target, string reference, Func<PrintOutcome> work, int boundMs = 5000,
            bool footer = true, bool usesDevice = true) =>
            new PrintJob(reference, work, TimeSpan.FromMilliseconds(boundMs), footer, target, usesDevice);

        [Test]
        public async Task Jobs_RunInTheOrderTheyWereQueued_EvenWhenTheFirstIsSlow()
        {
            var order = new ConcurrentQueue<string>();
            var first = _queue.Enqueue(Job("A", () => { Thread.Sleep(150); order.Enqueue("A"); return PrintOutcome.Confirmed(); }));
            var second = _queue.Enqueue(Job("B", () => { order.Enqueue("B"); return PrintOutcome.Confirmed(); }));
            var third = _queue.Enqueue(Job("C", () => { order.Enqueue("C"); return PrintOutcome.Confirmed(); }));

            await Task.WhenAll(first, second, third);

            order.Should().Equal("A", "B", "C");
        }

        [Test]
        public async Task Jobs_NeverOverlap()
        {
            int running = 0, maxRunning = 0;
            Func<PrintOutcome> work = () =>
            {
                int now = Interlocked.Increment(ref running);
                int seen;
                while ((seen = Volatile.Read(ref maxRunning)) < now && Interlocked.CompareExchange(ref maxRunning, now, seen) != seen) { }
                Thread.Sleep(20);
                Interlocked.Decrement(ref running);
                return PrintOutcome.SentUnconfirmed();
            };

            var tasks = new List<Task<PrintOutcome>>();
            Parallel.For(0, 12, i => { lock (tasks) tasks.Add(_queue.Enqueue(Job("J" + i, work))); });
            await Task.WhenAll(tasks);

            maxRunning.Should().Be(1);
        }

        [Test]
        public async Task NewerFailure_IsNotErasedByAnOlderSuccessFinishingLater()
        {
            var recorded = new ConcurrentQueue<string>();
            _status.Changed += () =>
            {
                var last = _status.Last;
                if (last != null) recorded.Enqueue(last.Reference + ":" + last.Kind);
            };

            var older = _queue.Enqueue(Job("OLD", () => { Thread.Sleep(200); return PrintOutcome.Confirmed(); }));
            var newer = _queue.Enqueue(Job("NEW", () => PrintOutcome.Failed(PrintFailure.PaperOut)));
            await Task.WhenAll(older, newer);

            _status.Last.Reference.Should().Be("NEW");
            _status.Last.Kind.Should().Be(PrintResultKind.Failed);
            recorded.Distinct().Should().Equal("OLD:Confirmed", "NEW:Failed");
        }

        [Test]
        public async Task OutcomeIsRecordedBeforeTheCallerSeesItAndBeforeTheNextJobStarts()
        {
            PrintOutcome seenByNextJob = null;
            var first = _queue.Enqueue(Job("A", () => PrintOutcome.Failed(PrintFailure.PortMissing)));
            var second = _queue.Enqueue(Job("B", () => { seenByNextJob = _status.Last; return PrintOutcome.Confirmed(); }));

            await Task.WhenAll(first, second);

            seenByNextJob.Should().NotBeNull("the first outcome is recorded inside the worker, before job B starts");
            seenByNextJob.Reference.Should().Be("A");
        }

        [Test]
        public async Task WhileAJobIsQueuedOrRunning_StatusIsPending_AndClearsWithTheOutcome()
        {
            var release = Gate();
            var task = _queue.Enqueue(Job("A", () => { release.Wait(5000); return PrintOutcome.Confirmed(); }));

            _status.IsPending.Should().BeTrue();
            _status.Describe().Text.Should().Be("Mencetak...");

            release.Set();
            await task;

            _status.IsPending.Should().BeFalse();
            _status.Last.Reference.Should().Be("A");
            _status.Describe().Severity.Should().Be(PrintSeverity.Ok);
        }

        [Test]
        public async Task AJobThatNeverReturns_IsGivenUpOnAfterItsBound_AndANewJobIsNotStartedBehindIt()
        {
            var hang = Gate();
            int started = 0;
            var sw = Stopwatch.StartNew();
            var stuck = _queue.Enqueue(Job("STUCK", () => { Interlocked.Increment(ref started); hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 300));
            var next = _queue.Enqueue(Job("NEXT", () => { Interlocked.Increment(ref started); return PrintOutcome.Confirmed(); }));

            var stuckOutcome = await stuck;
            var nextOutcome = await next;

            stuckOutcome.Kind.Should().Be(PrintResultKind.Failed);
            stuckOutcome.Failure.Should().Be(PrintFailure.NotResponding);
            stuckOutcome.IsOutcomeUnknown.Should().BeTrue("the job that was given up on may still print");
            stuckOutcome.Reference.Should().Be("STUCK");
            nextOutcome.Failure.Should().Be(PrintFailure.StillStuck, "the printer is still stuck on the job before it");
            started.Should().Be(1, "no second thread is started on a printer that is stuck");
            sw.ElapsedMilliseconds.Should().BeLessThan(4000);
            _status.Last.Reference.Should().Be("NEXT");

            // The abandoned call finally returns: it must not overwrite what came after it.
            hang.Set();
            Thread.Sleep(100);
            _status.Last.Reference.Should().Be("NEXT");
            _status.Last.Failure.Should().Be(PrintFailure.StillStuck);
        }

        // A job refused because the printer is still stuck never started: nothing was sent, so
        // it is said plainly (TIDAK tercetak, drawer not opened) with something to do about it.
        // Only the job that was actually given up on stays "mungkin".
        [Test]
        public async Task AJobRefusedBecauseThePrinterIsStillStuck_IsDefinite_AndSaysWhatToDo()
        {
            var hang = Gate();
            var first = await _queue.Enqueue(Job("FIRST", () => { hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));
            bool ran = false;

            var refused = await _queue.Enqueue(Job("SECOND", () => { ran = true; return PrintOutcome.Confirmed(); }));

            ran.Should().BeFalse();
            first.IsOutcomeUnknown.Should().BeTrue();
            first.Message.Should().StartWith("Struk mungkin tidak tercetak");
            refused.Kind.Should().Be(PrintResultKind.Failed);
            refused.IsOutcomeUnknown.Should().BeFalse("it never started, so nothing was sent");
            refused.DataSent.Should().BeFalse();
            refused.Message.Should().StartWith("Struk TIDAK tercetak: printer masih macet dari cetakan sebelumnya")
                .And.Contain("tutup dan buka lagi program");
            refused.DrawerProblem.Should().StartWith("Laci tidak terbuka: printer masih macet");
            LastPrintStatus.Describe(refused).Text.Should().Contain("SECOND TIDAK TERCETAK: printer masih macet");
        }

        // A frozen printer must not stop a different printer that the owner picks afterwards.
        [Test]
        public async Task AFrozenPrinter_DoesNotHoldUpAnotherPrinter_ButStillBlocksItsOwnName()
        {
            var hang = Gate();
            int started = 0;
            var frozen = await _queue.Enqueue(JobFor("COM3", "A", () => { Interlocked.Increment(ref started); hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));
            frozen.Failure.Should().Be(PrintFailure.NotResponding);

            var other = await _queue.Enqueue(JobFor("COM4", "B", () => PrintOutcome.Confirmed()));
            var sameName = await _queue.Enqueue(JobFor("COM3", "C", () => { Interlocked.Increment(ref started); return PrintOutcome.Confirmed(); }));
            var sameNameOtherCase = await _queue.Enqueue(JobFor(" com3 ", "D", () => { Interlocked.Increment(ref started); return PrintOutcome.Confirmed(); }));

            other.Kind.Should().Be(PrintResultKind.Confirmed, "COM4 is not the frozen port");
            sameName.Failure.Should().Be(PrintFailure.StillStuck);
            sameNameOtherCase.Failure.Should().Be(PrintFailure.StillStuck, "the same port written another way is still one device");
            started.Should().Be(1, "never a second writer on the frozen port");
        }

        // The owner retypes the port while it is frozen: every way of writing the same device
        // is still that device, so there is never a second writer on it (an LPT port opened
        // with shared access would take one).
        private async Task Freeze(string target)
        {
            var hang = Gate();
            var frozen = await _queue.Enqueue(JobFor(target, "FROZEN", () => { hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));
            frozen.Failure.Should().Be(PrintFailure.NotResponding);
        }

        [TestCase(@"\\.\COM3")]
        [TestCase("COM3:")]
        [TestCase(" com3 ")]
        [TestCase(@"\\.\com3:")]
        public async Task AFrozenCom3_BlocksEveryOtherWayOfWritingCom3(string retyped)
        {
            await Freeze("COM3");
            bool ran = false;

            var next = await _queue.Enqueue(JobFor(retyped, "NEXT", () => { ran = true; return PrintOutcome.Confirmed(); }));

            next.Failure.Should().Be(PrintFailure.StillStuck, retyped + " is COM3");
            ran.Should().BeFalse("never a second writer on the frozen device");
        }

        [TestCase("COM4")]
        [TestCase("COM30")]
        [TestCase(@"\\.\COM30")]
        [TestCase("COM")]
        [TestCase("LPT3")]
        public async Task AFrozenCom3_DoesNotBlockAnotherDevice(string other)
        {
            await Freeze("COM3");

            var next = await _queue.Enqueue(JobFor(other, "NEXT", () => PrintOutcome.Confirmed()));

            next.Kind.Should().Be(PrintResultKind.Confirmed, other + " is not COM3");
        }

        [TestCase(@"\\.\LPT1")]
        [TestCase("LPT1:")]
        [TestCase("lpt1")]
        public async Task AFrozenLpt1_BlocksEveryOtherWayOfWritingLpt1(string retyped)
        {
            await Freeze("LPT1");

            var next = await _queue.Enqueue(JobFor(retyped, "NEXT", () => PrintOutcome.Confirmed()));

            next.Failure.Should().Be(PrintFailure.StillStuck, retyped + " is LPT1");
        }

        [TestCase("LPT2")]
        [TestCase("LPT10")]
        [TestCase("COM1")]
        public async Task AFrozenLpt1_DoesNotBlockAnotherDevice(string other)
        {
            await Freeze("LPT1");

            var next = await _queue.Enqueue(JobFor(other, "NEXT", () => PrintOutcome.Confirmed()));

            next.Kind.Should().Be(PrintResultKind.Confirmed);
        }

        // A spooler queue name or a Unix path is compared as it is: nothing is cut off it
        // that would make it match a different printer.
        [Test]
        public async Task ASpoolerNameOrAUnixPath_IsNotMangledIntoMatchingSomethingElse()
        {
            await Freeze("EPSON TM-U220");
            await Freeze("/dev/usb/lp0");
            await Freeze(@"\\SERVER\EPSON");

            var sameSpooler = await _queue.Enqueue(JobFor("epson tm-u220", "A", () => PrintOutcome.Confirmed()));
            var otherSpooler = await _queue.Enqueue(JobFor("EPSON TM-T88", "B", () => PrintOutcome.Confirmed()));
            var otherPath = await _queue.Enqueue(JobFor("/dev/usb/lp1", "C", () => PrintOutcome.Confirmed()));
            var relativePath = await _queue.Enqueue(JobFor("dev/usb/lp0", "D", () => PrintOutcome.Confirmed()));
            var sameUnc = await _queue.Enqueue(JobFor(@"\\SERVER\EPSON", "E", () => PrintOutcome.Confirmed()));
            var uncWithoutSlashes = await _queue.Enqueue(JobFor(@"SERVER\EPSON", "F", () => PrintOutcome.Confirmed()));

            sameSpooler.Failure.Should().Be(PrintFailure.StillStuck);
            otherSpooler.Kind.Should().Be(PrintResultKind.Confirmed);
            otherPath.Kind.Should().Be(PrintResultKind.Confirmed);
            relativePath.Kind.Should().Be(PrintResultKind.Confirmed);
            sameUnc.Failure.Should().Be(PrintFailure.StillStuck);
            uncWithoutSlashes.Kind.Should().Be(PrintResultKind.Confirmed);
        }

        [Test]
        public async Task AnEmptyTarget_StillMatchesEverything()
        {
            await Freeze("COM3");

            var empty = await _queue.Enqueue(JobFor("", "A", () => PrintOutcome.Confirmed()));
            var blank = await _queue.Enqueue(JobFor("  ", "B", () => PrintOutcome.Confirmed()));
            var colonOnly = await _queue.Enqueue(JobFor(":", "C", () => PrintOutcome.Confirmed()));

            empty.Failure.Should().Be(PrintFailure.StillStuck);
            blank.Failure.Should().Be(PrintFailure.StillStuck);
            colonOnly.Failure.Should().Be(PrintFailure.StillStuck);
        }

        [Test]
        public async Task TwoFrozenPrinters_AreFreedOneByOne_WhenTheirOwnCallReturns()
        {
            var hangA = Gate();
            var hangB = Gate();
            await _queue.Enqueue(JobFor("COM3", "A", () => { hangA.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));
            await _queue.Enqueue(JobFor("COM4", "B", () => { hangB.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));

            hangA.Set();
            PrintOutcome a = null;
            for (int i = 0; i < 40 && (a == null || a.Failure == PrintFailure.StillStuck); i++)
            {
                a = await _queue.Enqueue(JobFor("COM3", "A" + i, () => PrintOutcome.Confirmed()));
                if (a.Failure == PrintFailure.StillStuck) await Task.Delay(50);
            }
            var b = await _queue.Enqueue(JobFor("COM4", "B2", () => PrintOutcome.Confirmed()));

            a.Kind.Should().Be(PrintResultKind.Confirmed, "COM3's own call returned");
            b.Failure.Should().Be(PrintFailure.StillStuck, "COM4's call has not returned yet");
        }

        // When the target of a job is not known, one writer at a time is the safe answer.
        [Test]
        public async Task AJobWithoutATarget_IsHeldUpByAnyStuckJob_AndHoldsUpEveryOther()
        {
            var hangNamed = Gate();
            await _queue.Enqueue(JobFor("COM3", "A", () => { hangNamed.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));

            var unnamed = await _queue.Enqueue(JobFor(null, "U", () => PrintOutcome.Confirmed()));

            unnamed.Failure.Should().Be(PrintFailure.StillStuck);

            hangNamed.Set();
            var hangUnnamed = Gate();
            PrintOutcome given = null;
            for (int i = 0; i < 40 && (given == null || given.Failure == PrintFailure.StillStuck); i++)
            {
                given = await _queue.Enqueue(JobFor(null, "V" + i, () => { hangUnnamed.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));
                if (given.Failure == PrintFailure.StillStuck) await Task.Delay(50);
            }
            given.Failure.Should().Be(PrintFailure.NotResponding, "once COM3 returned, the unnamed job runs and is then given up on");

            var named = await _queue.Enqueue(JobFor("COM9", "N", () => PrintOutcome.Confirmed()));

            named.Failure.Should().Be(PrintFailure.StillStuck);
        }

        // A receipt that could not be built has nothing to send: a stuck printer must not
        // replace the real reason with its own.
        [Test]
        public async Task AJobThatTouchesNoPrinter_RunsEvenWhileThePrinterIsStuck()
        {
            var hang = Gate();
            await _queue.Enqueue(JobFor("COM3", "A", () => { hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));
            var real = PrintOutcome.Failed(PrintFailure.Other, "InvalidOperationException: tabel rusak");

            var outcome = await _queue.Enqueue(JobFor("COM3", "B", () => real, usesDevice: false));

            outcome.Failure.Should().Be(PrintFailure.Other);
            outcome.Detail.Should().Be("InvalidOperationException: tabel rusak");
            _status.Last.Reference.Should().Be("B");
            _log.Should().Contain(l => l.Contains("tabel rusak"));
        }

        // 20 sales in a rush against a printer that never answers: one stuck thread, not 20,
        // and the rest are refused at once instead of each waiting out a bound.
        [Test]
        public async Task TwentyJobsAgainstAPrinterThatNeverReturns_LeaveExactlyOneStuckThread_AndFailFast()
        {
            var hang = Gate();
            int started = 0;
            Func<PrintOutcome> stuck = () => { Interlocked.Increment(ref started); hang.Wait(); return PrintOutcome.Confirmed(); };
            var sw = Stopwatch.StartNew();

            var tasks = Enumerable.Range(0, 20).Select(i => _queue.Enqueue(Job("H" + i, stuck, boundMs: 300))).ToArray();
            var outcomes = await Task.WhenAll(tasks);

            started.Should().Be(1, "exactly one extra thread exists");
            outcomes[0].Failure.Should().Be(PrintFailure.NotResponding, "the job that was given up on may still print");
            outcomes[0].IsOutcomeUnknown.Should().BeTrue();
            outcomes.Skip(1).Should().OnlyContain(o => o.Failure == PrintFailure.StillStuck && !o.IsOutcomeUnknown,
                "the others never started");
            sw.ElapsedMilliseconds.Should().BeLessThan(2500, "only the first job waits out its bound");
            _status.IsPending.Should().BeFalse();
            _queue.WaitForIdle(TimeSpan.FromSeconds(2)).Should().BeTrue();

            // The stuck call finally returns: printing resumes with the next job.
            hang.Set();
            PrintOutcome after = null;
            for (int i = 0; i < 40 && (after == null || after.Failure == PrintFailure.StillStuck); i++)
            {
                after = await _queue.Enqueue(Job("AFTER" + i, () => PrintOutcome.Confirmed()));
                if (after.Failure == PrintFailure.StillStuck) await Task.Delay(50);
            }
            after.Kind.Should().Be(PrintResultKind.Confirmed, "the printer is free again, so a job prints");
            _status.Last.Kind.Should().Be(PrintResultKind.Confirmed);
        }

        [Test]
        public async Task AJobWhoseWorkReturnsLate_NeverOverwritesTheNewerStatus_AndFreesTheQueue()
        {
            var hang = Gate();
            await _queue.Enqueue(Job("STUCK", () => { hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));
            hang.Set();
            await Task.Delay(100);

            var next = await _queue.Enqueue(Job("NEXT", () => PrintOutcome.SentUnconfirmed()));

            next.Kind.Should().Be(PrintResultKind.SentUnconfirmed);
            _status.Last.Reference.Should().Be("NEXT");
        }

        [Test]
        public async Task AJobThatThrows_IsAFailedOutcome_AndTheQueueKeepsGoing()
        {
            var bad = _queue.Enqueue(Job("BAD", () => throw new InvalidOperationException("boom")));
            var good = _queue.Enqueue(Job("GOOD", () => PrintOutcome.Confirmed()));

            (await bad).Failure.Should().Be(PrintFailure.Other);
            (await good).Kind.Should().Be(PrintResultKind.Confirmed);
        }

        [Test]
        public async Task AJobThatReturnsNothing_IsAFailedOutcome()
        {
            var outcome = await _queue.Enqueue(Job("A", () => null));

            outcome.Kind.Should().Be(PrintResultKind.Failed);
        }

        [Test]
        public async Task JobsNotForTheFooter_NeverTouchTheLastPrintStatus()
        {
            var outcome = await _queue.Enqueue(Job("TES", () => PrintOutcome.Failed(PrintFailure.PortMissing), footer: false));

            outcome.Failure.Should().Be(PrintFailure.PortMissing);
            _status.Last.Should().BeNull();
            _status.IsPending.Should().BeFalse();
            _log.Should().BeEmpty("test prints are not receipts");
        }

        [Test]
        public async Task EveryReceiptWithAProblemIsLogged_WithItsNumber_NotTheGoodOnes()
        {
            await _queue.Enqueue(Job("KLR-01-0001", () => PrintOutcome.Confirmed()));
            await _queue.Enqueue(Job("KLR-01-0002", () => PrintOutcome.Failed(PrintFailure.PortMissing, "COM9 hilang")));
            await _queue.Enqueue(Job("KLR-01-0003", () => PrintOutcome.SentWithProblem(PrintFailure.PaperOut, "kertas habis")));
            await _queue.Enqueue(Job("KLR-01-0004", () => PrintOutcome.SentUnconfirmed()));

            _log.Should().HaveCount(2);
            _log.ElementAt(0).Should().Contain("KLR-01-0002").And.Contain("COM9 hilang");
            _log.ElementAt(1).Should().Contain("KLR-01-0003").And.Contain("PaperOut");
        }

        [Test]
        public async Task AGivenUpJob_IsLogged()
        {
            var hang = Gate();
            await _queue.Enqueue(Job("KLR-01-0009", () => { hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 150));

            _log.Should().ContainSingle().Which.Should().Contain("KLR-01-0009");
            hang.Set();
        }

        [Test]
        public async Task WaitForIdle_ReturnsTrueOnceQueuedWorkIsDone()
        {
            _ = _queue.Enqueue(Job("A", () => { Thread.Sleep(250); return PrintOutcome.Confirmed(); }));
            _ = _queue.Enqueue(Job("B", () => { Thread.Sleep(100); return PrintOutcome.Confirmed(); }));

            bool idle = _queue.WaitForIdle(TimeSpan.FromSeconds(5));

            idle.Should().BeTrue();
            _status.Last.Reference.Should().Be("B");
            await Task.CompletedTask;
        }

        [Test]
        public void WaitForIdle_GivesUpAtItsBound_WhenAJobIsStuck_AndNeverThrows()
        {
            var hang = Gate();
            _ = _queue.Enqueue(Job("STUCK", () => { hang.Wait(); return PrintOutcome.Confirmed(); }, boundMs: 60000));
            var sw = Stopwatch.StartNew();

            bool idle = _queue.WaitForIdle(TimeSpan.FromMilliseconds(400));

            idle.Should().BeFalse();
            sw.ElapsedMilliseconds.Should().BeInRange(350, 3000);
            hang.Set();
        }

        [Test]
        public void WaitForIdle_OnAnEmptyQueue_ReturnsAtOnce()
        {
            var sw = Stopwatch.StartNew();

            _queue.WaitForIdle(TimeSpan.FromSeconds(3)).Should().BeTrue();

            sw.ElapsedMilliseconds.Should().BeLessThan(500);
        }

        [Test]
        public async Task EnqueueNeverThrows_ForNullOrAfterDispose()
        {
            (await _queue.Enqueue(null)).Kind.Should().Be(PrintResultKind.Failed);

            _queue.Dispose();
            var outcome = await _queue.Enqueue(Job("LATE", () => PrintOutcome.Confirmed()));

            outcome.Kind.Should().Be(PrintResultKind.Failed);
        }

        [Test]
        public async Task AJobRefusedBecauseTheQueueIsClosed_NeverLeavesMencetakOn()
        {
            _queue.Dispose();
            bool ran = false;

            var outcome = await _queue.Enqueue(Job("LATE", () => { ran = true; return PrintOutcome.Confirmed(); }, footer: true));

            outcome.Kind.Should().Be(PrintResultKind.Failed);
            outcome.Detail.Should().Contain("ditutup", "a closed queue says so; it is not an exception message");
            outcome.IsOutcomeUnknown.Should().BeFalse("nothing was sent to any printer");
            ran.Should().BeFalse();
            _status.IsPending.Should().BeFalse();
            _queue.WaitForIdle(TimeSpan.FromMilliseconds(200)).Should().BeTrue();
        }

        [Test]
        public void Enqueue_ReturnsWithoutWaitingForTheJob()
        {
            var release = Gate();
            var sw = Stopwatch.StartNew();

            var task = _queue.Enqueue(Job("A", () => { release.Wait(5000); return PrintOutcome.Confirmed(); }));

            sw.ElapsedMilliseconds.Should().BeLessThan(200);
            task.IsCompleted.Should().BeFalse();
            release.Set();
        }

        // ── Accounting: every "Mencetak..." is balanced by exactly one completion ──

        private sealed class HostileException : Exception
        {
            public override string Message => throw new InvalidOperationException("this exception cannot even describe itself");
        }

        [Test]
        public async Task AJobWhoseExceptionThrowsFromItsMessage_IsStillFinishedAndRecorded()
        {
            var bad = await _queue.Enqueue(Job("BAD", () => throw new HostileException()));
            var good = await _queue.Enqueue(Job("GOOD", () => PrintOutcome.Confirmed()));

            bad.Kind.Should().Be(PrintResultKind.Failed);
            bad.Reference.Should().Be("BAD");
            good.Kind.Should().Be(PrintResultKind.Confirmed);
            _status.IsPending.Should().BeFalse("every job that was shown as pending is completed");
            _queue.WaitForIdle(TimeSpan.FromSeconds(2)).Should().BeTrue();
            _log.Should().Contain(l => l.Contains("BAD"));
        }

        [Test]
        public async Task AJobThatThrowsMidWay_IsAnUnknownOutcome_BecauseSomeBytesMayHaveGone()
        {
            var outcome = await _queue.Enqueue(Job("A", () => throw new InvalidOperationException("device vanished")));

            outcome.IsOutcomeUnknown.Should().BeTrue();
            outcome.Detail.Should().Contain("device vanished");
        }

        [Test]
        public async Task EnqueueRacingDispose_NeverLeavesAJobPending_OrTheQueueBusy()
        {
            for (int round = 0; round < 400; round++)
            {
                var status = new LastPrintStatus();
                var queue = new PrintQueue(status, _ => { });
                var start = new ManualResetEventSlim(false);
                var tasks = new Task<PrintOutcome>[3];

                var enqueuer = Task.Run(() =>
                {
                    start.Wait();
                    for (int k = 0; k < tasks.Length; k++)
                        tasks[k] = queue.Enqueue(Job("R" + round + "-" + k, () => PrintOutcome.Confirmed()));
                });
                var disposer = Task.Run(() => { start.Wait(); queue.Dispose(); });
                start.Set();
                await Task.WhenAll(enqueuer, disposer);

                var all = Task.WhenAll(tasks);
                (await Task.WhenAny(all, Task.Delay(5000))).Should().BeSameAs(all, "every job gets an answer, run or refused");
                queue.WaitForIdle(TimeSpan.FromSeconds(5)).Should().BeTrue("round " + round);
                status.IsPending.Should().BeFalse("round " + round + ": a job refused by Dispose must not stay 'Mencetak...'");
            }
        }

        // ── Bounds ────────────────────────────────────────────────────

        [Test]
        public async Task ANegativeBound_IsRaisedToASafeMinimum_NeverAnEndlessWait()
        {
            var hang = Gate();
            var task = _queue.Enqueue(new PrintJob("NEG", () => { hang.Wait(); return PrintOutcome.Confirmed(); },
                TimeSpan.FromMilliseconds(-1), showInFooter: true));

            var done = await Task.WhenAny(task, Task.Delay(5000));

            done.Should().BeSameAs(task, "Wait(-1) would wait for ever");
            (await task).Failure.Should().Be(PrintFailure.NotResponding);
            hang.Set();
        }

        [Test]
        public async Task AZeroBound_DoesNotGiveUpOnAJobThatIsAboutToFinish()
        {
            var outcome = await _queue.Enqueue(new PrintJob("ZERO", () => { Thread.Sleep(20); return PrintOutcome.Confirmed(); },
                TimeSpan.Zero, showInFooter: true));

            outcome.Kind.Should().Be(PrintResultKind.Confirmed);
        }
    }
}
