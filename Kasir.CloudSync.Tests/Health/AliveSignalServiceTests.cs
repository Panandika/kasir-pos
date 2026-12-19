using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Health;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Health
{
    // The till's alive signal: what is sent, when, and that a failing or slow signal can never
    // reach a sale, the upload loop or the screen. Time-based tests use tiny intervals and
    // generous waits.
    [TestFixture]
    public class AliveSignalServiceTests
    {
        private sealed class RecordingSink : IAliveSink
        {
            private readonly object _lock = new object();
            private readonly List<AliveReport> _reports = new List<AliveReport>();
            public Func<AliveReport, CancellationToken, Task> Behaviour = (r, ct) => Task.CompletedTask;

            // What the website says it did with each beat; accepted unless a test says otherwise.
            public Func<AliveReport, AliveAck> Ack = r => AliveAck.Accepted;

            public List<AliveReport> Reports { get { lock (_lock) return _reports.ToList(); } }

            public Task<AliveAck> SendAsync(AliveReport report, CancellationToken ct)
            {
                lock (_lock) _reports.Add(report);
                var done = Behaviour(report, ct);
                return Answer(done, report);
            }

            private async Task<AliveAck> Answer(Task done, AliveReport report)
            {
                await done.ConfigureAwait(false);
                return Ack(report);
            }
        }

        private sealed class CapturingLogger : ILogger
        {
            private readonly object _lock = new object();
            private readonly List<(LogLevel Level, string Text)> _entries = new List<(LogLevel, string)>();
            public List<(LogLevel Level, string Text)> Entries { get { lock (_lock) return _entries.ToList(); } }
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                lock (_lock) _entries.Add((logLevel, formatter(state, exception)));
            }
        }

        private readonly List<AliveSignalService> _services = new List<AliveSignalService>();
        private readonly List<ManualResetEventSlim> _gates = new List<ManualResetEventSlim>();
        private RecordingSink _sink;
        private CapturingLogger _log;
        private AliveState _state;
        private int _stateReads;

        [SetUp]
        public void SetUp()
        {
            _sink = new RecordingSink();
            _log = new CapturingLogger();
            _state = new AliveState { Enabled = true, RegisterId = "01", Unsent = 0, IdConflicts = 0, OldestUnsent = new long[] { 0, 0, 0, 0 } };
            _stateReads = 0;
        }

        [TearDown]
        public async Task TearDown()
        {
            foreach (var g in _gates) g.Set();
            foreach (var s in _services)
            {
                try { await s.StopAsync(new CancellationToken(true)); } catch { }
                s.Dispose();
            }
        }

        private AliveSignalService Make(TimeSpan? interval = null, TimeSpan? beatTimeout = null,
            Func<AliveState> read = null, Func<DateTime> utcNow = null, TimeSpan? resumeAfterClose = null)
        {
            var s = new AliveSignalService(
                _sink,
                read ?? (() => { Interlocked.Increment(ref _stateReads); return _state; }),
                _log,
                interval ?? TimeSpan.FromMilliseconds(40),
                beatTimeout ?? TimeSpan.FromSeconds(5),
                utcNow,
                "2.13.0",
                resumeAfterClose);
            _services.Add(s);
            return s;
        }

        // A test that waits on something must fail by assertion, never by hanging the run.
        private static async Task<T> Bounded<T>(Task<T> task, int seconds = 15)
        {
            var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds)));
            if (finished != task) Assert.Fail("did not finish within " + seconds + " s");
            return await task;
        }

        private static AliveState Look(int? unsent, params long[] oldest) =>
            new AliveState
            {
                Enabled = true, RegisterId = "01", Unsent = unsent, IdConflicts = 0,
                OldestUnsent = unsent == null ? null : (oldest.Length == 4 ? oldest : new long[] { 0, 0, 0, 0 })
            };

        // One look per beat, in order; the last one repeats.
        private static Func<AliveState> Script(params AliveState[] looks)
        {
            int i = -1;
            return () => looks[Math.Min(Interlocked.Increment(ref i), looks.Length - 1)];
        }

        private static async Task<bool> WaitFor(Func<bool> condition, int seconds = 10)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                if (condition()) return true;
                await Task.Delay(10);
            }
            return condition();
        }

        // ---------------- what a beat says ----------------

        [Test]
        public async Task FirstBeat_IsSentAtOnce_WithRegisterVersionCountsAndSession()
        {
            _state = new AliveState { Enabled = true, RegisterId = "KLR-01", Unsent = 7, IdConflicts = 2, OldestUnsent = new long[] { 3, 0, 0, 0 } };
            var s = Make(interval: TimeSpan.FromMinutes(10));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue("the first beat does not wait one interval");

            var r = _sink.Reports[0];
            r.RegisterId.Should().Be("01");
            r.IsTest.Should().BeFalse();
            r.AppVersion.Should().Be("2.13.0");
            r.Unsent.Should().Be(7);
            r.IdConflicts.Should().Be(2);
            r.Closing.Should().BeFalse();
            r.Seq.Should().Be(1);
            r.SessionId.Should().NotBeNullOrWhiteSpace();
        }

        [TestCase("01", "01", false)]
        [TestCase("1", "01", false)]
        [TestCase("KLR-02", "02", false)]
        [TestCase("klr-03", "03", false)]
        [TestCase("99", "99", true)]
        [TestCase("099", "99", true)]
        [TestCase(" 99 ", "99", true)]
        [TestCase("KLR-99", "99", true)]
        public async Task RegisterId_IsSentAsTwoDigits_AndTheTestTillIsMarkedAsTest(string configured, string sent, bool isTest)
        {
            _state = new AliveState { Enabled = true, RegisterId = configured, Unsent = 0, IdConflicts = 0 };
            var s = Make(interval: TimeSpan.FromMinutes(10));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            _sink.Reports[0].RegisterId.Should().Be(sent);
            _sink.Reports[0].IsTest.Should().Be(isTest);
        }

        [Test]
        public async Task ARegisterIdThatIsNotANumber_IsSentAsItIs_AndAnEmptyOneSendsNothing()
        {
            _state = new AliveState { Enabled = true, RegisterId = "HUB", Unsent = 0, IdConflicts = 0 };
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Reports[0].RegisterId.Should().Be("HUB");
            _sink.Reports[0].IsTest.Should().BeFalse();

            _sink.Reports.Clear();
            var none = new RecordingSink();
            var empty = new AliveSignalService(none, () => new AliveState { Enabled = true, RegisterId = "  " },
                _log, TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(5), null, "2.13.0");
            _services.Add(empty);
            await empty.StartAsync(CancellationToken.None);
            await Task.Delay(300);
            none.Reports.Should().BeEmpty("a till with no register number has nothing true to say");
        }

        // The website stamps the time: the report has no "last seen" of its own, only the till's
        // clock reading, which the website uses for the clock difference and for nothing else.
        [Test]
        public async Task TheReport_HasNoLastSeenTime_OnlyTheTillsClockReading()
        {
            var dateProps = typeof(AliveReport).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?)
                         || p.PropertyType == typeof(DateTimeOffset) || p.PropertyType == typeof(DateTimeOffset?))
                .Select(p => p.Name).ToList();
            dateProps.Should().Equal(new[] { nameof(AliveReport.TillClockUtc) });

            var fixedNow = new DateTime(2031, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            var s = Make(interval: TimeSpan.FromMinutes(10), utcNow: () => fixedNow);
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Reports[0].TillClockUtc.Should().Be(fixedNow);
        }

        [Test]
        public async Task UnknownCounts_AreSentAsNothing_NotAsZero()
        {
            _state = new AliveState { Enabled = true, RegisterId = "01", Unsent = null, IdConflicts = null };
            var s = Make(interval: TimeSpan.FromMinutes(10));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            _sink.Reports[0].Unsent.Should().BeNull("a failed read must not look like 'nothing unsent'");
            _sink.Reports[0].IdConflicts.Should().BeNull();
        }

        [Test]
        public async Task Beats_AreNumberedInOrder_InOneSession_AndANewServiceIsANewSession()
        {
            var a = Make();
            await a.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 4)).Should().BeTrue();
            var first = _sink.Reports.Take(4).ToList();
            first.Select(r => r.Seq).Should().Equal(1, 2, 3, 4);
            first.Select(r => r.SessionId).Distinct().Should().HaveCount(1);

            var otherSink = new RecordingSink();
            var b = new AliveSignalService(otherSink, () => _state, _log, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5), null, "2.13.0");
            _services.Add(b);
            await b.StartAsync(CancellationToken.None);
            (await WaitFor(() => otherSink.Reports.Count >= 1)).Should().BeTrue();
            otherSink.Reports[0].SessionId.Should().NotBe(first[0].SessionId);
            otherSink.Reports[0].Seq.Should().Be(1);
        }

        // ---------------- the switch ----------------

        [Test]
        public async Task SwitchOff_SendsNothing_AndTheLoopEnds()
        {
            _state = new AliveState { Enabled = false };
            var s = Make(interval: TimeSpan.FromMilliseconds(20));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _stateReads >= 1)).Should().BeTrue();
            await Task.Delay(300);

            _sink.Reports.Should().BeEmpty("off means off: nothing is sent");
            _stateReads.Should().Be(1, "the loop ended at once instead of polling an off switch");
        }

        [Test]
        public async Task SwitchTurnedOffWhileRunning_NoMoreBeats()
        {
            var s = Make(interval: TimeSpan.FromMilliseconds(30));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 2)).Should().BeTrue();

            _state = new AliveState { Enabled = false };
            await Task.Delay(200);
            var count = _sink.Reports.Count;
            await Task.Delay(300);

            _sink.Reports.Count.Should().Be(count, "after the switch is turned off nothing more is sent");
        }

        [Test]
        public async Task Close_WithTheSwitchOff_SendsNothing()
        {
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            _state = new AliveState { Enabled = false };
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            sent.Should().BeFalse();
            _sink.Reports.Should().OnlyContain(r => !r.Closing);
        }

        [Test]
        public async Task AnUnreadableState_SkipsTheBeat_AndTheNextOneTriesAgain()
        {
            int calls = 0;
            var s = Make(interval: TimeSpan.FromMilliseconds(30), read: () =>
            {
                if (Interlocked.Increment(ref calls) <= 2) throw new InvalidOperationException("database is locked");
                return _state;
            });

            await s.StartAsync(CancellationToken.None);

            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            calls.Should().BeGreaterOrEqualTo(3);
            _log.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
        }

        // ---------------- a bad signal never hurts anything else ----------------

        [Test]
        public async Task SinkFailure_DoesNotStopTheLoop_IsLoggedOnce_AndRecoveryIsLogged()
        {
            int failures = 0;
            _sink.Behaviour = (r, ct) =>
            {
                if (Interlocked.Increment(ref failures) <= 6) throw new InvalidOperationException("no internet");
                return Task.CompletedTask;
            };
            var s = Make(interval: TimeSpan.FromMilliseconds(20));

            await s.StartAsync(CancellationToken.None);

            (await WaitFor(() => _sink.Reports.Count >= 9)).Should().BeTrue("the loop carries on after failures");
            var warnings = _log.Entries.Where(e => e.Level >= LogLevel.Warning).ToList();
            warnings.Should().HaveCount(1, "six failed minutes in a row are one log line, not six");
            _log.Entries.Should().Contain(e => e.Level == LogLevel.Information && e.Text.Contains("again"));
        }

        [Test]
        public async Task ASlowSink_IsCancelledAtTheBeatTimeout_AndTheNextBeatStillRuns()
        {
            _sink.Behaviour = (r, ct) => Task.Delay(Timeout.Infinite, ct);
            var s = Make(interval: TimeSpan.FromMilliseconds(20), beatTimeout: TimeSpan.FromMilliseconds(100));

            await s.StartAsync(CancellationToken.None);

            (await WaitFor(() => _sink.Reports.Count >= 3)).Should().BeTrue("a hung call is cut at the timeout and the loop goes on");
        }

        // A sink that ignores its cancellation token (a driver stuck in a blocking call) must not
        // freeze the loop or the close either: the service stops waiting for it at the timeout.
        [Test]
        public async Task ASinkThatIgnoresCancellation_DoesNotFreezeTheLoop()
        {
            var never = new TaskCompletionSource<bool>();
            _sink.Behaviour = (r, ct) => never.Task;
            var s = Make(interval: TimeSpan.FromMilliseconds(20), beatTimeout: TimeSpan.FromMilliseconds(100));

            await s.StartAsync(CancellationToken.None);

            (await WaitFor(() => _sink.Reports.Count >= 3)).Should().BeTrue("each stuck beat is given up on at the timeout");
        }

        // Giving up on a send always tells the sink's call to stop first, whichever ran out first
        // (the wait or the sink's own timer), so its connection is not left open for its own limit.
        [Test]
        public async Task WhenASendIsGivenUpOn_TheSinksCallIsToldToStop()
        {
            var never = new TaskCompletionSource<bool>();
            var tokens = new List<CancellationToken>();
            _sink.Behaviour = (r, ct) => { lock (tokens) tokens.Add(ct); return never.Task; };
            var s = Make(interval: TimeSpan.FromMilliseconds(20), beatTimeout: TimeSpan.FromMilliseconds(100));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 4)).Should().BeTrue();

            List<CancellationToken> given;
            lock (tokens) given = tokens.ToList();
            given.Take(3).Should().OnlyContain(ct => ct.IsCancellationRequested, "a send that was given up on is cancelled, not left running");
        }

        [Test]
        public async Task ASinkThatIgnoresCancellation_DoesNotHoldUpTheClose()
        {
            var never = new TaskCompletionSource<bool>();
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Behaviour = (r, ct) => never.Task;

            var sw = Stopwatch.StartNew();
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromMilliseconds(600)));

            sent.Should().BeFalse();
            sw.ElapsedMilliseconds.Should().BeLessThan(2500);
        }

        [Test]
        public async Task Start_ReturnsAtOnce_EvenWithAHangingSink()
        {
            _sink.Behaviour = (r, ct) => Task.Delay(Timeout.Infinite, ct);
            var s = Make(interval: TimeSpan.FromMinutes(1), beatTimeout: TimeSpan.FromSeconds(30));

            var sw = Stopwatch.StartNew();
            await s.StartAsync(CancellationToken.None);

            sw.ElapsedMilliseconds.Should().BeLessThan(500);
        }

        [Test]
        public async Task TheInterval_IsHonoured_NoHotLoop()
        {
            var s = Make(interval: TimeSpan.FromMilliseconds(250));

            await s.StartAsync(CancellationToken.None);
            await Task.Delay(1100);

            _sink.Reports.Count.Should().BeInRange(3, 7);
        }

        [Test]
        public async Task AFailingBeat_DoesNotRetryInAHotLoop()
        {
            _sink.Behaviour = (r, ct) => throw new InvalidOperationException("no internet");
            var s = Make(interval: TimeSpan.FromMilliseconds(250));

            await s.StartAsync(CancellationToken.None);
            await Task.Delay(1100);

            _sink.Reports.Count.Should().BeInRange(3, 7, "a failure waits for the next interval like a success");
        }

        [Test]
        public async Task Stop_EndsTheLoop_WithoutAClosingBeat()
        {
            var s = Make(interval: TimeSpan.FromMilliseconds(30));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 2)).Should().BeTrue();

            await s.StopAsync(new CancellationToken(true));
            await Task.Delay(150);
            var count = _sink.Reports.Count;
            await Task.Delay(250);

            _sink.Reports.Count.Should().Be(count);
            _sink.Reports.Should().OnlyContain(r => !r.Closing, "stopping the uploader is not a clean close");
        }

        // ---------------- waiting or just going out? ----------------

        // The first look of a run has nothing to compare with: it says "cannot tell" (null), never
        // "not stuck", so a restart cannot reset how long the website has seen the same item stuck.
        [Test]
        public async Task TheFirstLookOfARun_SaysCannotTell_WithLeftovers()
        {
            _state = Look(5, 12, 0, 0, 0);
            var s = Make(interval: TimeSpan.FromMinutes(10));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            _sink.Reports[0].Unsent.Should().Be(5);
            _sink.Reports[0].UnsentStuck.Should().BeNull();
        }

        [Test]
        public async Task TheFirstLookOfARun_WithNothingUnsent_SaysNotStuck()
        {
            _state = Look(0, 0, 0, 0, 0);
            var s = Make(interval: TimeSpan.FromMinutes(10));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            _sink.Reports[0].UnsentStuck.Should().BeFalse("with nothing waiting there is nothing to be stuck");
        }

        [Test]
        public async Task TheSameOldestItemAtTheNextLook_IsStuck_ForEveryLookAfterTheFirst()
        {
            var s = Make(interval: TimeSpan.FromMilliseconds(5), read: Script(Look(5, 12, 0, 0, 0)));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 40)).Should().BeTrue();

            var flags = _sink.Reports.Take(40).Select(r => r.UnsentStuck).ToList();
            flags[0].Should().BeNull();
            flags.Skip(1).Should().OnlyContain(f => f == true, "forty minutes with the same sale at the front of the queue is a stall");
        }

        // A busy half hour: new sales keep arriving and each one goes out within the minute, so the
        // count is above zero at every look but it is never the same item. Never stuck.
        [Test]
        public async Task ABusyHalfHour_WhereEverySaleGoesOut_IsNeverStuck()
        {
            int n = 0;
            var s = Make(interval: TimeSpan.FromMilliseconds(5),
                read: () => Look(3, 100 + Interlocked.Increment(ref n), 0, 0, 0));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 40)).Should().BeTrue();

            _sink.Reports.Take(40).Select(r => r.Unsent).Should().OnlyContain(c => c == 3, "something is waiting at every look");
            var flags = _sink.Reports.Take(40).Select(r => r.UnsentStuck).ToList();
            flags[0].Should().BeNull("nothing to compare with yet");
            flags.Skip(1).Should().OnlyContain(f => f == false, "a different sale is at the front every time");
        }

        [Test]
        public async Task EachKindOfItemIsJudgedOnItsOwn_OneStalledKindIsNotHiddenByAnotherThatMoves()
        {
            var s = Make(interval: TimeSpan.FromMilliseconds(5), read: Script(
                Look(5, 5, 10, 0, 0),    // first look
                Look(6, 6, 10, 0, 0),    // sales moved, the stock line did not
                Look(7, 7, 11, 0, 0),    // both moved
                Look(1, 0, 12, 0, 0),    // sales gone, stock moved
                Look(1, 0, 12, 0, 0),    // stock line unchanged
                Look(0, 0, 0, 0, 0),     // everything out
                Look(0, 0, 0, 0, 0)));   // still nothing: zero is not an item

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 7)).Should().BeTrue();

            _sink.Reports.Take(7).Select(r => r.UnsentStuck).Should().Equal(null, true, false, false, true, false, false);
        }

        [Test]
        public async Task UnknownCounts_AreNotJudged_AndTheNextKnownLookStillComparesWithTheLastKnownOne()
        {
            var s = Make(interval: TimeSpan.FromMilliseconds(5), read: Script(
                Look(5, 12, 0, 0, 0),
                Look(null),
                Look(5, 12, 0, 0, 0)));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 3)).Should().BeTrue();

            _sink.Reports.Take(3).Select(r => r.UnsentStuck).Should().Equal(null, null, true);
        }

        [Test]
        public async Task ANewRun_StartsFresh_WhateverTheLastRunLeftBehind()
        {
            var first = Make(interval: TimeSpan.FromMilliseconds(5), read: Script(Look(5, 12, 0, 0, 0)));
            await first.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 3)).Should().BeTrue();
            _sink.Reports[2].UnsentStuck.Should().BeTrue();
            await first.StopAsync(CancellationToken.None);

            var nextRunSink = new RecordingSink();
            var next = new AliveSignalService(nextRunSink, Script(Look(5, 12, 0, 0, 0)), _log,
                TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(5), null, "2.13.0");
            _services.Add(next);
            await next.StartAsync(CancellationToken.None);
            (await WaitFor(() => nextRunSink.Reports.Count >= 3)).Should().BeTrue();

            // The same leftovers: the run's first look cannot tell, they are stuck again from its second.
            nextRunSink.Reports.Take(3).Select(r => r.UnsentStuck).Should().Equal(null, true, true);
        }

        // ---------------- an unusable register number ----------------

        [Test]
        public async Task AnUnusableRegisterId_IsLoggedWithItsValue_OnceUntilItChanges_AndBeatsStartWhenItIsFixed()
        {
            _state = new AliveState { Enabled = true, RegisterId = "HUB #", Unsent = 0, IdConflicts = 0, OldestUnsent = new long[] { 0, 0, 0, 0 } };
            var s = Make(interval: TimeSpan.FromMilliseconds(10));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _stateReads >= 30)).Should().BeTrue();

            _sink.Reports.Should().BeEmpty();
            var warnings = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
            warnings.Should().HaveCount(1, "thirty beats are one line, not thirty");
            warnings[0].Text.Should().Contain("HUB #").And.Contain("register_id");

            _state = new AliveState { Enabled = true, RegisterId = "01", Unsent = 0, IdConflicts = 0, OldestUnsent = new long[] { 0, 0, 0, 0 } };
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue("a fixed register number needs no restart");

            // Broken the very same way again after a fix: said again (the first line is not the last word).
            _state = new AliveState { Enabled = true, RegisterId = "HUB #", Unsent = 0, IdConflicts = 0, OldestUnsent = new long[] { 0, 0, 0, 0 } };
            (await WaitFor(() => _log.Entries.Count(e => e.Level == LogLevel.Warning && e.Text.Contains("HUB #")) >= 2))
                .Should().BeTrue("the same register number broken again after a fix is reported again");

            _state = new AliveState { Enabled = true, RegisterId = "", Unsent = 0, IdConflicts = 0, OldestUnsent = new long[] { 0, 0, 0, 0 } };
            (await WaitFor(() => _log.Entries.Count(e => e.Level == LogLevel.Warning) >= 3)).Should().BeTrue("a new problem is a new line");
        }

        // ---------------- clean close ----------------

        [Test]
        public async Task Close_SendsOneClosingBeat_WithFreshCounts_AndStopsTheLoop()
        {
            var s = Make(interval: TimeSpan.FromMilliseconds(30));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 2)).Should().BeTrue();

            _state = new AliveState { Enabled = true, RegisterId = "01", Unsent = 3, IdConflicts = 1, OldestUnsent = new long[] { 4, 0, 0, 0 } };
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            sent.Should().BeTrue();
            var closing = _sink.Reports.Where(r => r.Closing).ToList();
            closing.Should().HaveCount(1);
            closing[0].Unsent.Should().Be(3, "what is still unsent at the close is reported with it");
            closing[0].IdConflicts.Should().Be(1);
            closing[0].Seq.Should().BeGreaterThan(_sink.Reports.Where(r => !r.Closing).Max(r => r.Seq));

            await Task.Delay(250);
            _sink.Reports.Last().Closing.Should().BeTrue("no normal beat after the closing one could undo it");
        }

        [Test]
        public async Task Close_IsIdempotent_AndConcurrentCallsSendOnce()
        {
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            var results = await Bounded(Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => s.CloseAsync(TimeSpan.FromSeconds(2))))));
            await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            _sink.Reports.Count(r => r.Closing).Should().Be(1);
            results.Count(x => x).Should().Be(1);
        }

        [Test]
        public async Task Close_IsBounded_WhenTheSinkHangs()
        {
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Behaviour = (r, ct) => Task.Delay(Timeout.Infinite, ct);

            var sw = Stopwatch.StartNew();
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromMilliseconds(400)));

            sw.ElapsedMilliseconds.Should().BeLessThan(2000, "closing the till must never wait on the network");
            sent.Should().BeFalse();
        }

        [Test]
        public async Task Close_IsBounded_WhenTheStateReadHangs_AndStillTellsTheWebsite()
        {
            var gate = new ManualResetEventSlim(false);
            _gates.Add(gate);
            int reads = 0;
            var s = Make(interval: TimeSpan.FromMinutes(10), read: () =>
            {
                if (Interlocked.Increment(ref reads) == 1) return new AliveState { Enabled = true, RegisterId = "01", Unsent = 5, IdConflicts = 0, OldestUnsent = new long[] { 3, 0, 0, 0 } };
                gate.Wait(TimeSpan.FromSeconds(15));
                return _state;
            });
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            var sw = Stopwatch.StartNew();
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(3)));

            sw.ElapsedMilliseconds.Should().BeLessThan(4500);
            sent.Should().BeTrue();
            var closing = _sink.Reports.Single(r => r.Closing);
            closing.RegisterId.Should().Be("01");
            closing.Unsent.Should().BeNull("counts that could not be read are not guessed; the website keeps what it has");
        }

        [Test]
        public async Task Close_NeverThrows_WhenTheSinkThrows()
        {
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Behaviour = (r, ct) => throw new InvalidOperationException("no internet");

            bool? sent = null;
            Func<Task> act = async () => sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            await act.Should().NotThrowAsync();
            sent.Should().BeFalse();
        }

        [Test]
        public async Task Close_WhileABeatIsInFlight_CancelsIt_AndTheClosingBeatGoesAfterIt()
        {
            int calls = 0;
            _sink.Behaviour = (r, ct) =>
                Interlocked.Increment(ref calls) == 1 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
            var s = Make(interval: TimeSpan.FromMinutes(10), beatTimeout: TimeSpan.FromSeconds(30));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            var sw = Stopwatch.StartNew();
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(3)));

            sent.Should().BeTrue();
            sw.ElapsedMilliseconds.Should().BeLessThan(2500);
            var all = _sink.Reports;
            all.Last().Closing.Should().BeTrue();
            all.Last().Seq.Should().BeGreaterThan(all.First().Seq);
        }
        // ---------------- the last upload attempt before the close ----------------

        [Test]
        public async Task Close_TriesOneLastUpload_WhenSomethingIsUnsent_AndReportsWhatIsLeftAfterIt()
        {
            _state = Look(5, 12, 0, 0, 0);
            var order = new List<string>();
            var s = Make(interval: TimeSpan.FromMinutes(10));
            s.DrainBeforeClose = ct =>
            {
                lock (order) order.Add("upload attempt");
                _state = Look(1, 15, 0, 0, 0);
                return Task.CompletedTask;
            };
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Behaviour = (r, ct) => { lock (order) order.Add(r.Closing ? "closing beat" : "beat"); return Task.CompletedTask; };

            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(3)));

            sent.Should().BeTrue();
            order.Should().Equal("upload attempt", "closing beat");
            var closing = _sink.Reports.Single(r => r.Closing);
            closing.Unsent.Should().Be(1, "the counts are taken after the attempt, not before it");
            closing.UnsentStuck.Should().BeFalse("the oldest item moved on");
        }

        [Test]
        public async Task Close_DoesNotTryToUpload_WhenNothingIsUnsent_OrTheCountIsUnknown()
        {
            int attempts = 0;
            var s = Make(interval: TimeSpan.FromMinutes(10));
            s.DrainBeforeClose = ct => { Interlocked.Increment(ref attempts); return Task.CompletedTask; };
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)))).Should().BeTrue();

            attempts.Should().Be(0, "nothing waits, so there is nothing to attempt");
        }

        [Test]
        public async Task Close_WithTheSwitchOff_DoesNotTryToUpload()
        {
            _state = Look(5, 12, 0, 0, 0);
            int attempts = 0;
            var s = Make(interval: TimeSpan.FromMinutes(10));
            s.DrainBeforeClose = ct => { Interlocked.Increment(ref attempts); return Task.CompletedTask; };
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            // Something is unsent, so only the switch keeps the attempt from running.
            _state = new AliveState { Enabled = false, RegisterId = "01", Unsent = 5, IdConflicts = 0, OldestUnsent = new long[] { 12, 0, 0, 0 } };
            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)))).Should().BeFalse();

            attempts.Should().Be(0, "only a till that uploads attempts an upload");
        }

        // Whatever is left of the bound belongs to the closing beat: a beat that needs most of the
        // bound still goes, because nothing is reserved for it in advance.
        [Test]
        public async Task TheClosingBeat_GetsEverythingThatIsLeftOfTheBound_NotASliceCutInAdvance()
        {
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Behaviour = async (r, ct) =>
            {
                if (r.Closing) await Task.Delay(1500, ct);
            };

            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            sent.Should().BeTrue("1.5 s of a 2 s bound is available to a closing beat with nothing else to do");
        }

        // The attempt gets a share of the bound, never all of it: the closing beat is what matters.
        [Test]
        public async Task TheLastUploadAttempt_IsCutAtAShareOfTheBound_AndTheClosingBeatStillGoes()
        {
            _state = Look(5, 12, 0, 0, 0);
            var s = Make(interval: TimeSpan.FromMinutes(10));
            var cancelledAfter = new TaskCompletionSource<long>();
            Stopwatch sw = null;
            s.DrainBeforeClose = async ct =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { cancelledAfter.TrySetResult(sw.ElapsedMilliseconds); throw; }
            };
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            sw = Stopwatch.StartNew();
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(3)));

            sent.Should().BeTrue("a slow upload attempt never costs the closing beat");
            sw.ElapsedMilliseconds.Should().BeLessThan(3600);
            var cut = await Bounded(cancelledAfter.Task);
            cut.Should().BeInRange(500, 1800, "about two fifths of what was left");
            _sink.Reports.Single(r => r.Closing).Unsent.Should().Be(5);
        }

        [Test]
        public async Task AnUploadAttemptThatIgnoresItsCancellation_DoesNotHoldUpTheClose()
        {
            _state = Look(5, 12, 0, 0, 0);
            var never = new TaskCompletionSource<bool>();
            var s = Make(interval: TimeSpan.FromMinutes(10));
            s.DrainBeforeClose = ct => never.Task;
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            var sw = Stopwatch.StartNew();
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(3)));

            sent.Should().BeTrue();
            sw.ElapsedMilliseconds.Should().BeLessThan(3600);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AnUploadAttemptThatThrows_NeverStopsTheClosingBeat_AndNothingIsThrown(bool throwsBeforeItsFirstAwait)
        {
            _state = Look(5, 12, 0, 0, 0);
            var s = Make(interval: TimeSpan.FromMinutes(10));
            s.DrainBeforeClose = throwsBeforeItsFirstAwait
                ? (Func<CancellationToken, Task>)(ct => throw new InvalidOperationException("boom"))
                : async ct => { await Task.Yield(); throw new InvalidOperationException("boom"); };
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            bool? sent = null;
            Func<Task> act = async () => sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            await act.Should().NotThrowAsync();
            sent.Should().BeTrue();
        }

        // Everything together (attempt, counts, beat) stays inside the bound, whatever hangs.
        [Test]
        public async Task TheWholeClose_NeverTakesLongerThanItsBound_WhateverHangs()
        {
            var gate = new ManualResetEventSlim(false);
            _gates.Add(gate);
            int reads = 0;
            var s = Make(interval: TimeSpan.FromMinutes(10), read: () =>
            {
                int n = Interlocked.Increment(ref reads);
                if (n == 1 || n == 2) return Look(5, 12, 0, 0, 0);
                gate.Wait(TimeSpan.FromSeconds(15));
                return Look(5, 12, 0, 0, 0);
            });
            s.DrainBeforeClose = ct => Task.Delay(Timeout.Infinite);
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            _sink.Behaviour = (r, ct) => Task.Delay(Timeout.Infinite);

            var sw = Stopwatch.StartNew();
            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            sent.Should().BeFalse();
            sw.ElapsedMilliseconds.Should().BeLessThan(2600, "closing the till never waits longer than its bound");
        }

        // A beat that is past the point where it can be cancelled (building its report) still goes out
        // BEFORE the closing beat: the close waits for it, so the website never sees them swapped.
        [Test]
        public async Task TheClosingBeat_WaitsForABeatThatIsAlreadyBuildingItsReport_AndGoesAfterIt()
        {
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            _gates.Add(release);
            int blockNext = 0;
            Func<DateTime> now = () =>
            {
                if (Volatile.Read(ref blockNext) == 1 && Interlocked.Exchange(ref blockNext, 0) == 1)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(15));
                }
                return DateTime.UtcNow;
            };
            var s = Make(interval: TimeSpan.FromMilliseconds(50), utcNow: now);
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            Volatile.Write(ref blockNext, 1);
            (await WaitFor(() => entered.IsSet)).Should().BeTrue("a beat is now stuck while building its report");

            var closing = s.CloseAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(300);
            _sink.Reports.Should().NotContain(r => r.Closing, "the close waits for the beat that cannot be cancelled yet");
            release.Set();

            (await Bounded(closing)).Should().BeTrue();
            var seqs = _sink.Reports.Select(r => r.Seq).ToList();
            seqs.Should().BeInAscendingOrder("beats reach the website in the order they were numbered");
            _sink.Reports.Last().Closing.Should().BeTrue();
        }

        [Test]
        public async Task Close_WhileABeatIsInFlight_DoesNotCountItAsAFailure()
        {
            int calls = 0;
            _sink.Behaviour = (r, ct) =>
                Interlocked.Increment(ref calls) == 1 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
            var s = Make(interval: TimeSpan.FromMinutes(10), beatTimeout: TimeSpan.FromSeconds(30));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(3)))).Should().BeTrue();

            _log.Entries.Where(e => e.Level >= LogLevel.Warning).Should().BeEmpty("a beat the close took over is not a failed beat");
        }

        // ---------------- a close the process did not follow ----------------

        private sealed class FakeClock
        {
            private long _ticks;
            public FakeClock(DateTime start) { _ticks = start.Ticks; }
            public DateTime Now => new DateTime(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
            public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        }

        [Test]
        public async Task IfTheProcessIsStillThereTwoMinutesAfterTheClosingBeat_TheBeatsResume_AndALaterCloseWorks()
        {
            var clock = new FakeClock(new DateTime(2026, 12, 18, 13, 0, 0, DateTimeKind.Utc));
            var s = Make(interval: TimeSpan.FromMilliseconds(15), utcNow: () => clock.Now, resumeAfterClose: TimeSpan.FromMinutes(2));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 2)).Should().BeTrue();

            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)))).Should().BeTrue();
            var afterClose = _sink.Reports.Count;
            _sink.Reports.Last().Closing.Should().BeTrue();

            clock.Advance(TimeSpan.FromSeconds(119));
            await Task.Delay(300);
            _sink.Reports.Count.Should().Be(afterClose, "no beat can undo the close inside the two minutes");

            clock.Advance(TimeSpan.FromSeconds(2));
            (await WaitFor(() => _sink.Reports.Count > afterClose)).Should().BeTrue("a till that is still running says so again");
            var resumed = _sink.Reports.Last();
            resumed.Closing.Should().BeFalse();
            resumed.SessionId.Should().Be(_sink.Reports.First().SessionId);
            resumed.Seq.Should().BeGreaterThan(_sink.Reports.Single(r => r.Closing).Seq, "the website applies it: it is newer than the close");

            clock.Advance(TimeSpan.FromSeconds(1));
            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)))).Should().BeTrue("the next real close is reported too");
            _sink.Reports.Count(r => r.Closing).Should().Be(2);
        }

        [Test]
        public async Task AStopAfterTheClose_EndsTheBeatsForGood_NoMatterHowMuchTimePasses()
        {
            var clock = new FakeClock(new DateTime(2026, 12, 18, 13, 0, 0, DateTimeKind.Utc));
            var s = Make(interval: TimeSpan.FromMilliseconds(15), utcNow: () => clock.Now);
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)))).Should().BeTrue();

            await s.StopAsync(CancellationToken.None);
            var count = _sink.Reports.Count;
            clock.Advance(TimeSpan.FromHours(3));
            await Task.Delay(300);

            _sink.Reports.Count.Should().Be(count);
        }

        [Test]
        public async Task AClockThatJumpsBack_DoesNotSilenceTheBeatsUntilItCatchesUp()
        {
            var clock = new FakeClock(new DateTime(2026, 12, 18, 13, 0, 0, DateTimeKind.Utc));
            var s = Make(interval: TimeSpan.FromMilliseconds(15), utcNow: () => clock.Now, resumeAfterClose: TimeSpan.FromMinutes(2));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)))).Should().BeTrue();
            var afterClose = _sink.Reports.Count;

            clock.Advance(TimeSpan.FromDays(-1));

            (await WaitFor(() => _sink.Reports.Count > afterClose)).Should().BeTrue();
        }

        // A time sync that steps the clock back a few seconds is not "the shutdown did not happen".
        [Test]
        public async Task ASmallStepBackOfTheClock_AfterTheClose_DoesNotReopenTheDay_ButABigOneDoes()
        {
            var clock = new FakeClock(new DateTime(2026, 12, 18, 13, 0, 0, DateTimeKind.Utc));
            var s = Make(interval: TimeSpan.FromMilliseconds(15), utcNow: () => clock.Now, resumeAfterClose: TimeSpan.FromMinutes(2));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();
            (await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)))).Should().BeTrue();
            var afterClose = _sink.Reports.Count;

            clock.Advance(TimeSpan.FromSeconds(-9));
            await Task.Delay(300);
            _sink.Reports.Count.Should().Be(afterClose, "a 9 second step back is a time sync, not a till that kept running");

            clock.Advance(TimeSpan.FromSeconds(-2));
            (await WaitFor(() => _sink.Reports.Count > afterClose)).Should().BeTrue("a step of 11 seconds is not");
        }

        // ---------------- a beat the website received but did not store ----------------

        [Test]
        public async Task ABeatTheWebsiteIgnored_IsLoggedOncePerStreak_WithItsReason_AndTheRecoveryOnce()
        {
            int n = 0;
            _sink.Ack = r => Interlocked.Increment(ref n) <= 6 ? AliveAck.IgnoredOtherSession : AliveAck.Accepted;
            var s = Make(interval: TimeSpan.FromMilliseconds(20));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 10)).Should().BeTrue();

            var warnings = _log.Entries.Where(e => e.Level >= LogLevel.Warning).ToList();
            warnings.Should().ContainSingle("six ignored beats in a row are one line, not six");
            warnings[0].Text.Should().Contain("another run").And.Contain("01");
            _log.Entries.Count(e => e.Level == LogLevel.Information && e.Text.Contains("stores the beats")).Should().Be(1, "the way back is said once");
            _log.Entries.Should().NotContain(e => e.Text.Contains("reaching the website"), "the link itself never failed");
        }

        // A streak that goes on all day is visible in the log: a reminder every 30 ignored beats (one
        // a minute: every half hour), with the count.
        [Test]
        public async Task ALongStreakOfIgnoredBeats_IsRemindedOfEveryThirtyBeats_WithTheCount()
        {
            int n = 0;
            _sink.Ack = r => Interlocked.Increment(ref n) <= 65 ? AliveAck.IgnoredOtherSession : AliveAck.Accepted;
            var s = Make(interval: TimeSpan.FromMilliseconds(5));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _log.Entries.Any(e => e.Text.Contains("stores the beats")), 20)).Should().BeTrue();

            var warnings = _log.Entries.Where(e => e.Level >= LogLevel.Warning).ToList();
            warnings.Should().HaveCount(3, "the first beat, then the 30th and the 60th");
            warnings[0].Text.Should().NotContain("in a row");
            warnings[1].Text.Should().Contain("30 beats in a row").And.Contain("another run");
            warnings[2].Text.Should().Contain("60 beats in a row");
            _log.Entries.Single(e => e.Text.Contains("stores the beats")).Text.Should().Contain("65");
        }

        [Test]
        public async Task AStreakThatChangesItsReason_IsLoggedAgain_WithTheNewReason()
        {
            int n = 0;
            _sink.Ack = r => Interlocked.Increment(ref n) switch
            {
                <= 3 => AliveAck.IgnoredOldSeq,
                <= 6 => AliveAck.IgnoredOtherSession,
                _ => AliveAck.Accepted
            };
            var s = Make(interval: TimeSpan.FromMilliseconds(20));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _log.Entries.Any(e => e.Text.Contains("stores the beats")))).Should().BeTrue();

            var warnings = _log.Entries.Where(e => e.Level >= LogLevel.Warning).ToList();
            warnings.Should().HaveCount(2);
            warnings[0].Text.Should().Contain("same or a higher number");
            warnings[1].Text.Should().Contain("another run");
        }

        [Test]
        public async Task ABeatIgnoredForItsNumber_SaysSo_NotThatAnotherRunHoldsTheSignal()
        {
            _sink.Ack = r => AliveAck.IgnoredOldSeq;
            var s = Make(interval: TimeSpan.FromMilliseconds(20));

            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 3)).Should().BeTrue();

            var warnings = _log.Entries.Where(e => e.Level >= LogLevel.Warning).ToList();
            warnings.Should().ContainSingle();
            warnings[0].Text.Should().Contain("same or a higher number").And.NotContain("another run");
        }

        [Test]
        public async Task AClosingBeatTheWebsiteIgnored_IsNotReportedAsSent()
        {
            _sink.Ack = r => r.Closing ? AliveAck.IgnoredOtherSession : AliveAck.Accepted;
            var s = Make(interval: TimeSpan.FromMinutes(10));
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => _sink.Reports.Count >= 1)).Should().BeTrue();

            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(2)));

            sent.Should().BeFalse("the website did not store the close");
            _sink.Reports.Last().Closing.Should().BeTrue();
        }

        // The register comes from the first look of the close even when the second one (after the
        // last upload attempt) cannot be read, and when no beat ever got through before.
        [Test]
        public async Task Close_WhenTheSecondReadFails_StillSendsWithTheRegisterOfTheFirstRead()
        {
            int reads = 0;
            var s = Make(interval: TimeSpan.FromMinutes(10), read: () =>
            {
                int n = Interlocked.Increment(ref reads);
                if (n == 2) return new AliveState { Enabled = true, RegisterId = "KLR-02", Unsent = 5, IdConflicts = 0, OldestUnsent = new long[] { 3, 0, 0, 0 } };
                throw new InvalidOperationException("database is locked");
            });
            s.DrainBeforeClose = ct => Task.CompletedTask;
            await s.StartAsync(CancellationToken.None);
            (await WaitFor(() => Volatile.Read(ref reads) >= 1)).Should().BeTrue("the loop's own beat could not read the database");

            var sent = await Bounded(s.CloseAsync(TimeSpan.FromSeconds(3)));

            sent.Should().BeTrue();
            var closing = _sink.Reports.Single();
            closing.Closing.Should().BeTrue();
            closing.RegisterId.Should().Be("02");
            closing.Unsent.Should().BeNull("the counts of the first look are from before the last upload attempt, so they are not reported");
        }
    }
}
