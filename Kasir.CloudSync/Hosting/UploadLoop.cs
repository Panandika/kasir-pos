using System;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Outbox;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Hosting
{
    // The tick loop of the cloud uploader, shared by the standalone worker (Program.cs) and
    // the in-process host inside the POS (CloudUploadHost).
    //
    // Whatever a tick does, the loop survives it: an exception out of the tick (a SQLite
    // lock beyond its timeout, a bug, a driver fault) is logged and counted as a failed tick,
    // and the next try comes after the backoff. Only cancellation, or the caller's stopWhen
    // saying so (asked before every tick), ends the loop. Nothing here throws to the caller,
    // shows a dialog or touches the UI.
    //
    // The standalone worker keeps its older behaviour while the cloud upload switch is off:
    // there surviveTickException says false and an exception out of a tick ends the loop.
    internal static class UploadLoop
    {
        public static async Task RunAsync(
            Func<CancellationToken, Task<bool>> tick,
            Func<bool> permanentError,
            int baseIntervalSeconds,
            ILogger logger,
            CancellationToken ct,
            Func<TimeSpan, CancellationToken, Task> delay = null,
            Func<bool> surviveTickException = null,
            Func<bool> stopWhen = null)
        {
            delay ??= Task.Delay;
            int consecutiveFailures = 0;
            while (!ct.IsCancellationRequested)
            {
                if (stopWhen != null && stopWhen()) break;
                bool ok;
                try
                {
                    ok = await tick(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested
                    || (surviveTickException != null && !surviveTickException()))
                {
                    // A stop request; or, where the caller keeps the older behaviour, any cancellation
                    // out of a tick, which has always ended the loop quietly.
                    break;
                }
                catch (Exception ex) when (surviveTickException == null || surviveTickException())
                {
                    ok = false;
                    logger.LogError(ex, "Cloud upload tick crashed; carrying on after a backoff");
                }

                consecutiveFailures = ok ? 0 : consecutiveFailures + 1;

                // A problem a person has to fix (register_id is not a number) cannot fix itself:
                // wait the long calm interval instead of failing every minute. Everything else
                // (a dropped link, a hiccup at Supabase) retries within a minute.
                bool permanent = false;
                try { permanent = !ok && permanentError(); }
                catch (Exception ex) { logger.LogError(ex, "Reading the reconcile state failed"); }

                var wait = permanent
                    ? BackoffPolicy.PermanentErrorDelay
                    : BackoffPolicy.Delay(consecutiveFailures,
                        baseIntervalSeconds > 0 ? baseIntervalSeconds : BackoffPolicy.DefaultBaseIntervalSeconds);
                if (consecutiveFailures > 0)
                    logger.LogWarning("Tick failed ({N} consecutive); backing off {Delay}", consecutiveFailures, wait);

                try
                {
                    await delay(wait, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
