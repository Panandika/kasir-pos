using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Hosting;
using Kasir.CloudSync.Outbox;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Hosting
{
    // The tick loop shared by the standalone worker and the in-process host: nothing a tick
    // does may end it, only a stop request does.
    [TestFixture]
    public class UploadLoopTests
    {
        // Runs the loop with a delay that does not wait: records each wait, and cancels after
        // the given number of waits so RunAsync returns.
        private static async Task<List<TimeSpan>> RunAsync(
            Func<CancellationToken, Task<bool>> tick,
            Func<bool> permanent,
            int waits,
            int baseSeconds = 30,
            Func<bool> surviveTickException = null,
            Func<bool> stopWhen = null)
        {
            var recorded = new List<TimeSpan>();
            using var cts = new CancellationTokenSource();
            Task Delay(TimeSpan wait, CancellationToken ct)
            {
                recorded.Add(wait);
                if (recorded.Count >= waits) cts.Cancel();
                return Task.CompletedTask;
            }
            await UploadLoop.RunAsync(tick, permanent, baseSeconds, NullLogger.Instance, cts.Token, Delay, surviveTickException, stopWhen);
            return recorded;
        }

        [Test]
        public async Task ATickThatThrows_DoesNotStopTheLoop_ItTicksAgainAfterABackoff()
        {
            int calls = 0;
            var waits = await RunAsync(
                _ =>
                {
                    calls++;
                    if (calls <= 2) throw new InvalidOperationException("sqlite busy beyond its timeout");
                    return Task.FromResult(true);
                },
                () => false, waits: 4);

            calls.Should().Be(4, "two crashes, then the loop kept ticking");
            waits.Should().Equal(
                BackoffPolicy.Delay(1), BackoffPolicy.Delay(2), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            waits[0].Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(60), "a transient failure backs off at most a minute");
        }

        [Test]
        public async Task WhenTheCallerSaysNotToSurvive_ATickThatThrows_EndsTheLoopWithThatException()
        {
            // The standalone worker with the cloud upload switch off: a crashing tick ends the
            // loop (and so the service) exactly as it did before the loop survived crashes.
            int calls = 0;

            Func<Task> act = () => RunAsync(
                _ => { calls++; throw new InvalidOperationException("boom"); },
                () => false, waits: 3, surviveTickException: () => false);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
            calls.Should().Be(1);
        }

        [Test]
        public async Task WhenTheCallerSaysNotToSurvive_ACancellationThatWasNotRequested_EndsTheLoopQuietly()
        {
            // A timeout surfacing as a cancellation: the older standalone worker ended quietly on any
            // cancellation out of a tick. With the switch on it is one more failed tick.
            int calls = 0;

            var waitsOff = await RunAsync(
                _ => { calls++; throw new OperationCanceledException("timeout, not a stop"); },
                () => false, waits: 3, surviveTickException: () => false);

            waitsOff.Should().BeEmpty();
            calls.Should().Be(1);

            int callsOn = 0;
            var waitsOn = await RunAsync(
                _ => { callsOn++; throw new OperationCanceledException("timeout, not a stop"); },
                () => false, waits: 2, surviveTickException: () => true);

            callsOn.Should().Be(2, "survived, backed off and tried again");
            waitsOn.Should().HaveCount(2);
        }

        [Test]
        public async Task ATickThatReturnsFalse_BacksOffAtMostAMinute_ThenReturnsToTheNormalPace()
        {
            var results = new Queue<bool>(new[] { false, false, false, true });
            var waits = await RunAsync(_ => Task.FromResult(results.Dequeue()), () => false, waits: 4, baseSeconds: 30);

            waits.Should().Equal(
                TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30));
        }

        [Test]
        public async Task APermanentError_WaitsTheLongCalmInterval_NotAMinute()
        {
            var waits = await RunAsync(_ => Task.FromResult(false), () => true, waits: 3);

            waits.Should().OnlyContain(w => w == BackoffPolicy.PermanentErrorDelay);
            BackoffPolicy.PermanentErrorDelay.Should().BeGreaterThan(TimeSpan.FromSeconds(BackoffPolicy.MaxBackoffSeconds));
        }

        [Test]
        public async Task ASuccessfulTick_IgnoresAStalePermanentFlag()
        {
            var waits = await RunAsync(_ => Task.FromResult(true), () => true, waits: 2);

            waits.Should().OnlyContain(w => w == TimeSpan.FromSeconds(30));
        }

        [Test]
        public async Task AFailingPermanentCheck_DoesNotStopTheLoop()
        {
            var waits = await RunAsync(_ => Task.FromResult(false),
                () => throw new InvalidOperationException("reconciler state unreadable"), waits: 2);

            waits.Should().HaveCount(2).And.OnlyContain(w => w == TimeSpan.FromSeconds(60));
        }

        [Test]
        public async Task WhenStopWhenSaysStop_TheLoopEndsCleanly_BeforeTheNextTick()
        {
            int calls = 0;
            var waits = await RunAsync(
                _ => { calls++; return Task.FromResult(true); },
                () => false, waits: 10, stopWhen: () => calls >= 2);

            calls.Should().Be(2, "it was asked before every tick and stopped once the answer was yes");
            waits.Should().HaveCount(2);
        }

        [Test]
        public async Task WhenStopWhenSaysStopAtOnce_NoTickRuns()
        {
            int calls = 0;
            await RunAsync(_ => { calls++; return Task.FromResult(true); }, () => false, waits: 10, stopWhen: () => true);

            calls.Should().Be(0);
        }

        [Test]
        public async Task AStopRequest_EndsTheLoopWithoutThrowing()
        {
            using var cts = new CancellationTokenSource();
            var task = UploadLoop.RunAsync(
                async ct => { await Task.Delay(Timeout.Infinite, ct); return true; },
                () => false, 30, NullLogger.Instance, cts.Token);

            cts.CancelAfter(50);

            await task.WaitAsync(TimeSpan.FromSeconds(5));
            task.IsCompletedSuccessfully.Should().BeTrue();
        }
    }
}
