using System;

namespace Kasir.CloudSync.Outbox
{
    // Exponential backoff for worker ticks after a transient failure (a dropped link, a
    // Supabase hiccup). Worker calls Delay(consecutiveFailures) to compute the next sleep.
    // 0 failures -> base interval; each subsequent failure doubles the sleep up to
    // MaxBackoffSeconds. The cap is one minute: a till that was offline for hours must
    // start sending again within a minute of the link coming back, and a minute is
    // still gentle enough not to storm the Postgres connection budget during an outage.
    //
    // Sequence (base 30s, max 60s):
    //   failures=0 ->  30s
    //   failures=1+-> 60s (capped)
    //
    // A PERMANENT error (config register_id is not a number 0..99, see
    // CloudCounterReconciler.LastErrorIsPermanent) cannot fix itself, so retrying every
    // minute only fills the log: the worker waits PermanentErrorSeconds instead.
    public static class BackoffPolicy
    {
        public const int MaxBackoffSeconds = 60;
        public const int DefaultBaseIntervalSeconds = 30;
        public const int PermanentErrorSeconds = 600;

        public static TimeSpan Delay(int consecutiveFailures, int baseIntervalSeconds = DefaultBaseIntervalSeconds)
        {
            if (consecutiveFailures < 0)
                consecutiveFailures = 0;

            // Use long arithmetic so 1 << 30 doesn't overflow into negatives
            // even though we cap well before that.
            long multiplier = 1L << Math.Min(consecutiveFailures, 30);
            long seconds = baseIntervalSeconds * multiplier;
            // A poll interval the operator set above the cap is their normal cadence: a
            // failure never makes the worker poll faster than that, so the cap is never
            // below the base interval.
            long cap = Math.Max(MaxBackoffSeconds, baseIntervalSeconds);
            if (seconds > cap) seconds = cap;
            return TimeSpan.FromSeconds(seconds);
        }

        public static TimeSpan PermanentErrorDelay => TimeSpan.FromSeconds(PermanentErrorSeconds);
    }
}
