using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Kasir.Data;
using Kasir.Data.Repositories;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Health
{
    // The till's alive signal (design A9). Every minute, on a timer of its own, it tells the
    // website: still here, how much is unsent (and whether the oldest unsent item is waiting or
    // just going out), how many id clashes are unresolved, what the till's clock says. Hosted next
    // to the uploader inside the POS, but it shares no connection with it: its own loop, its own
    // database connection (opened per beat by the state reader), its own Postgres connection (the
    // sink), so a stuck upload cannot silence it and a stuck signal cannot slow an upload.
    //
    // Safe by construction:
    //   - StartAsync returns at once; every beat runs on the thread pool, never the UI thread.
    //   - Each beat is bounded (state read and send each at most the beat timeout); a hung call is
    //     cut and the next beat comes one interval later, failure or success alike. No retry loop.
    //   - Nothing is thrown out of the loop or out of CloseAsync.
    //   - Failures are logged once per streak (and every 30th beat of a long one), recovery once.
    //   - A beat the website received but did not store (another run of the program is alive for
    //     this register) is logged once per streak as well, and its recovery once.
    //
    // The switch (config cloud_upload_enabled) is read on every beat. Off, the loop ends and
    // nothing is ever sent again until the POS is restarted, the same as the uploader. A till
    // with no usable register number sends nothing, and says why in the log.
    //
    // A clean close is the last beat of a run. Before it, one bounded final upload attempt when
    // something is unsent (DrainBeforeClose), then the counts are read again, then the closing beat
    // goes with everything that is left of the bound. If the process is still alive two minutes
    // after a closing beat (a shutdown that was cancelled), the loop carries on and its beats
    // reopen the day.
    //
    // The website decides what is red; this class only reports facts.
    public sealed class AliveSignalService : IHostedService, IDisposable
    {
        public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(1);
        public static readonly TimeSpan DefaultBeatTimeout = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan DefaultResumeAfterClose = TimeSpan.FromMinutes(2);

        // A failure streak is logged at its first beat and then every this many beats.
        private const int FailureLogEvery = 30;
        // The beats go out about once a minute: a reminder of an ignored streak every half hour.
        private const int IgnoredLogEvery = 30;

        // A clock that steps back by less than this (a time sync) does not count as "the shutdown
        // did not happen"; only a bigger step does.
        private static readonly TimeSpan ClockStepTolerance = TimeSpan.FromSeconds(10);

        private static readonly Regex PlainRegisterId = new Regex("^[A-Za-z0-9_-]{1,16}$", RegexOptions.Compiled);

        private readonly IAliveSink _sink;
        private readonly Func<AliveState> _readState;
        private readonly ILogger _logger;
        private readonly TimeSpan _interval;
        private readonly TimeSpan _beatTimeout;
        private readonly TimeSpan _resumeAfterClose;
        private readonly Func<DateTime> _utcNow;
        private readonly string _appVersion;

        private readonly string _session = Guid.NewGuid().ToString("N");
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly object _beatLock = new object();
        private Task _loop = Task.CompletedTask;
        private long _seq;
        private int _closeStarted;
        private volatile bool _switchedOff;
        private AliveState _lastGood;
        private IReadOnlyList<long> _lastOldest;
        private int _failures;
        private int _ignored;
        private AliveAck _ignoredFor;
        private string _registerWarnedFor;

        // Both guarded by _beatLock: the beat of the loop that is in flight (the close cancels it)
        // and when the closing beat was started (the loop sends nothing until two minutes later).
        private CancellationTokenSource _beatInFlight;
        private DateTime? _closedAt;

        public AliveSignalService(IAliveSink sink, Func<AliveState> readState, ILogger logger,
            TimeSpan? interval = null, TimeSpan? beatTimeout = null, Func<DateTime> utcNow = null, string appVersion = null,
            TimeSpan? resumeAfterClose = null)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _readState = readState ?? throw new ArgumentNullException(nameof(readState));
            _logger = logger;
            _interval = interval ?? DefaultInterval;
            _beatTimeout = beatTimeout ?? DefaultBeatTimeout;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _appVersion = appVersion;
            _resumeAfterClose = resumeAfterClose ?? DefaultResumeAfterClose;
        }

        // One last attempt to upload what is unsent, run once before the closing beat when
        // something is unsent. The token is cancelled when the attempt has had its share of the
        // close; whatever it does is abandoned then. Set by the host that owns the uploader.
        public Func<CancellationToken, Task> DrainBeforeClose { get; set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _loop = Task.Run(() => LoopAsync(_stop.Token));
            return Task.CompletedTask;
        }

        // Ends the loop for good. This is not a clean close: no closing beat is sent (CloseAsync does that).
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try { _stop.Cancel(); } catch (ObjectDisposedException) { }
            try { await _loop.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch { /* stopping must not depend on the loop ending politely */ }
        }

        public void Dispose()
        {
            try { _stop.Cancel(); } catch (ObjectDisposedException) { }
            try { _stop.Dispose(); } catch (ObjectDisposedException) { }
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && !_switchedOff)
            {
                try
                {
                    await _gate.WaitAsync(ct).ConfigureAwait(false);
                    try { await LoopBeatAsync(ct).ConfigureAwait(false); }
                    finally { _gate.Release(); }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    RecordFailure("beat", ex);
                }

                try { await Task.Delay(_interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        // One beat of the loop, gate held. Skipped while a close is recent; cut short, without
        // being a failure, when a close takes over.
        private async Task LoopBeatAsync(CancellationToken ct)
        {
            using var beat = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_beatLock)
            {
                if (!BeatsAllowed()) return;
                _beatInFlight = beat;
            }
            try
            {
                var state = await ReadStateAsync(beat.Token, _beatTimeout).ConfigureAwait(false);
                if (state == null) return;
                await SendBeatAsync(false, beat.Token, state, _beatTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && beat.IsCancellationRequested)
            {
                // The close took over this beat.
            }
            finally
            {
                lock (_beatLock) _beatInFlight = null;
            }
        }

        // Caller holds _beatLock. False while the closing beat is recent; after the resume delay
        // (or a clock that moved far back) the close is over: the till is still here, so it is open
        // again. A small step back (a time sync) changes nothing.
        private bool BeatsAllowed()
        {
            if (_closedAt == null) return true;
            var since = _utcNow() - _closedAt.Value;
            if (since >= _resumeAfterClose || since < -ClockStepTolerance)
            {
                _closedAt = null;
                Interlocked.Exchange(ref _closeStarted, 0);
                _logger?.LogInformation("Alive signal: the till is still running after its closing beat; the beats start again");
                return true;
            }
            return false;
        }

        // Reports "closed cleanly": the last beat of a run. Everything fits in the bound: the beat
        // in progress is cancelled, the counts are read, one last upload attempt runs when
        // something is unsent, the counts are read again and the closing beat is sent with all the
        // time that is left. Never throws. Only the first call does anything; later and concurrent
        // calls return false at once. True = the closing beat reached the website.
        public async Task<bool> CloseAsync(TimeSpan bound)
        {
            if (Interlocked.Exchange(ref _closeStarted, 1) == 1) return false;
            try
            {
                var clock = Stopwatch.StartNew();
                CancellationTokenSource inFlight;
                lock (_beatLock)
                {
                    _closedAt = _utcNow();
                    inFlight = _beatInFlight;
                }
                try { inFlight?.Cancel(); } catch (ObjectDisposedException) { }
                if (_switchedOff) return false;

                if (!await _gate.WaitAsync(bound).ConfigureAwait(false))
                {
                    Warn("The closing beat was not sent: the beat in progress did not end in time");
                    return false;
                }
                try
                {
                    var left = bound - clock.Elapsed;
                    if (left <= TimeSpan.Zero) return false;
                    using var overall = new CancellationTokenSource(left);
                    return await CloseBeatAsync(overall.Token, bound, clock).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                Warn("The closing beat was not sent in time");
                return false;
            }
            catch (Exception ex)
            {
                RecordFailure("closing beat", ex);
                return false;
            }
        }

        private async Task<bool> CloseBeatAsync(CancellationToken ct, TimeSpan bound, Stopwatch clock)
        {
            // Looking at the local database is quick; it gets a sixth of the bound at most.
            var readTimeout = TimeSpan.FromTicks(bound.Ticks / 6);
            TimeSpan Left() => TimeSpan.FromTicks(Math.Max(0, (bound - clock.Elapsed).Ticks));

            var state = await ReadStateAsync(ct, Min(readTimeout, Left())).ConfigureAwait(false);
            // The register is known from this first read even when the second one fails.
            string knownRegister = state?.RegisterId ?? _lastGood?.RegisterId;

            var drain = DrainBeforeClose;
            if (state != null && state.Enabled && state.Unsent > 0 && drain != null)
            {
                await TryUploadOnceAsync(drain, ct, TimeSpan.FromTicks(Left().Ticks * 2 / 5)).ConfigureAwait(false);
                // What is unsent is counted after the attempt, never before it.
                state = await ReadStateAsync(ct, Min(readTimeout, Left())).ConfigureAwait(false);
            }

            if (state == null)
            {
                // The closing beat is worth sending even when the database cannot be read right
                // now: the register is known from an earlier read, the counts are not.
                if (knownRegister == null) return false;
                state = new AliveState { Enabled = true, RegisterId = knownRegister };
            }

            // Everything that is left of the bound, not a slice reserved up front.
            return await SendBeatAsync(true, ct, state, Left()).ConfigureAwait(false);
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        // Runs the host's upload attempt for at most the budget. Whatever it ends in (a timeout, an
        // error, not finishing at all) is not the close's problem: the attempt is abandoned.
        private async Task TryUploadOnceAsync(Func<CancellationToken, Task> drain, CancellationToken ct, TimeSpan budget)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var run = Task.Run(() => drain(cts.Token));
            _ = run.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            try
            {
                await run.WaitAsync(budget, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException)
            {
                _logger?.LogInformation("Alive signal: the last upload attempt before closing did not finish in time and was left");
            }
            catch (Exception ex)
            {
                _logger?.LogInformation("Alive signal: the last upload attempt before closing failed: {Message}", ex.Message);
            }
            finally
            {
                cts.Cancel();
            }
        }

        // Builds the report from a look at the database and sends it, bounded by sendTimeout.
        // Never throws except for the cancellation of ct itself. True = delivered and stored.
        private async Task<bool> SendBeatAsync(bool closing, CancellationToken ct, AliveState state, TimeSpan sendTimeout)
        {
            if (!state.Enabled)
            {
                _switchedOff = true;
                return false;
            }
            _lastGood = state;

            string register = NormalizeRegister(state.RegisterId);
            NoteRegister(state.RegisterId, register != null);
            if (register == null) return false;

            var report = new AliveReport(
                register,
                ProductRepository.IsTestRegister(state.RegisterId),
                _session,
                Interlocked.Increment(ref _seq),
                closing,
                state.Unsent,
                IsStuck(state),
                state.IdConflicts,
                _utcNow(),
                _appVersion);

            AliveAck ack;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                // The token alone is not trusted: a sink stuck in a call that ignores it is
                // abandoned at the timeout so it can never hold up the loop or the close.
                var send = _sink.SendAsync(report, cts.Token);
                _ = send.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                ack = await send.WaitAsync(sendTimeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordFailure(closing ? "closing beat" : "beat", ex);
                return false;
            }
            finally
            {
                // Whatever ended the wait, the sink's own call is told to stop before the source goes.
                cts.Cancel();
            }

            // The website answered, so the link works; what it did with the beat is a separate streak.
            RecordSuccess();
            return RecordAck(ack, register);
        }

        // True when the beat was stored. A beat the website did not store is logged when the streak
        // starts, when its reason changes, and as a reminder every IgnoredLogEvery beats; the way
        // back is logged once. (Beats are sent one at a time, so the streak's fields need no lock.)
        private bool RecordAck(AliveAck ack, string register)
        {
            if (ack == AliveAck.Accepted)
            {
                int was = Interlocked.Exchange(ref _ignored, 0);
                if (was > 0)
                    _logger?.LogInformation("Alive signal: the website stores the beats of register {Register} again (after {Count} ignored beat(s))", register, was);
                return true;
            }

            int n = Interlocked.Increment(ref _ignored);
            bool newReason = _ignoredFor != ack;
            _ignoredFor = ack;
            if (n == 1 || newReason || n % IgnoredLogEvery == 0)
            {
                string why = ack == AliveAck.IgnoredOtherSession
                    ? "another run of the program is reporting for it (a second copy of the program, or a copy of this database on another PC); the beats are stored again by themselves a few minutes after the other run stops"
                    : "it already holds a beat of this run with the same or a higher number";
                if (n == 1)
                    _logger?.LogWarning("Alive signal: the website ignored a beat of register {Register}: {Why}", register, why);
                else
                    _logger?.LogWarning("Alive signal: the website is still ignoring the beats of register {Register} ({Count} beats in a row): {Why}", register, n, why);
            }
            return false;
        }

        // Is the oldest unsent item of some kind the same one as at the previous look? Judged by
        // item identity, never by time. A look with nothing unsent is "no". The first look of a
        // run has nothing to compare with, and a look that could not be read has nothing to say:
        // both are "unknown" (null), which makes the website keep how long it has already seen
        // something stuck; a look that could not be read also leaves the previous one in place.
        private bool? IsStuck(AliveState state)
        {
            var now = state.OldestUnsent;
            if (state.Unsent == null || now == null) return null;

            var before = _lastOldest;
            _lastOldest = now;
            if (before == null || before.Count != now.Count)
            {
                foreach (var oldest in now)
                    if (oldest != 0) return null;
                return false;
            }
            for (int i = 0; i < now.Count; i++)
                if (now[i] != 0 && now[i] == before[i]) return true;
            return false;
        }

        // null = could not be read (logged); the caller decides what that means.
        private async Task<AliveState> ReadStateAsync(CancellationToken ct, TimeSpan timeout)
        {
            var read = Task.Run(_readState);
            try
            {
                return await read.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException)
            {
                // The read keeps running on its own thread; whatever it ends in is not our concern.
                _ = read.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                RecordFailure("state read", new TimeoutException("reading the till database took longer than " + timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s"));
                return null;
            }
            catch (Exception ex)
            {
                RecordFailure("state read", ex);
                return null;
            }
        }

        // Says once, with the value, that the configured register number cannot be reported, and
        // says again only when the value changes; a usable one clears it (no restart needed).
        private void NoteRegister(string configured, bool usable)
        {
            if (usable)
            {
                if (_registerWarnedFor != null)
                    _logger?.LogInformation("Alive signal: config register_id is usable again; the beats are sent");
                _registerWarnedFor = null;
                return;
            }
            string shown = configured ?? "";
            if (_registerWarnedFor == shown) return;
            _registerWarnedFor = shown;
            Warn("The alive signal is not sent: config register_id \"" + shown + "\" is empty or not a usable register number (a number such as 01, or up to 16 letters, digits, - or _)");
        }

        // "01", "1", "KLR-01", " 099 " -> "01", "01", "01", "99". Anything with no number in it
        // is kept as typed when it is a plain id; otherwise null (nothing true to report).
        internal static string NormalizeRegister(string configured)
        {
            string digits = DbConnection.NormalizeRegisterId(configured);
            if (digits != null && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                return number.ToString("00", CultureInfo.InvariantCulture);
            string plain = (configured ?? "").Trim();
            return PlainRegisterId.IsMatch(plain) ? plain : null;
        }

        private void RecordSuccess()
        {
            int was = Interlocked.Exchange(ref _failures, 0);
            if (was > 0)
                _logger?.LogInformation("The alive signal is reaching the website again (after {Count} missed beat(s))", was);
        }

        private void RecordFailure(string what, Exception ex)
        {
            int n = Interlocked.Increment(ref _failures);
            if (n == 1 || n % FailureLogEvery == 0)
                _logger?.LogWarning("Alive signal: {What} failed ({Count} in a row): {Message}", what, n, ex.Message);
        }

        private void Warn(string message) => _logger?.LogWarning("{Message}", message);
    }
}
