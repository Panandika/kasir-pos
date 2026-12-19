using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kasir.CloudSync.Health
{
    // One alive beat, as the till sends it. There is deliberately no "last seen" time here: the
    // website stamps every time itself when the beat arrives. The only time in a report is the
    // till's own clock reading, which the website turns into a clock difference and nothing else.
    public sealed class AliveReport
    {
        public AliveReport(string registerId, bool isTest, string sessionId, long seq, bool closing,
            int? unsent, bool? unsentStuck, int? idConflicts, DateTime tillClockUtc, string appVersion)
        {
            RegisterId = registerId;
            IsTest = isTest;
            SessionId = sessionId;
            Seq = seq;
            Closing = closing;
            Unsent = unsent;
            UnsentStuck = unsentStuck;
            IdConflicts = idConflicts;
            TillClockUtc = tillClockUtc;
            AppVersion = appVersion;
        }

        // Two digits for a numbered register ("01"), the configured text otherwise.
        public string RegisterId { get; }

        // Register 99 under any spelling. The website never raises the banner for it.
        public bool IsTest { get; }

        // One run of the POS app. A new one is a new run.
        public string SessionId { get; }

        // Beat counter inside the session, from 1; the website applies a beat only when it is
        // above the stored one, so a late beat cannot undo a clean close.
        public long Seq { get; }

        // True only in the beat sent when the POS is closed on purpose or Windows shuts down.
        public bool Closing { get; }

        // Sales plus stock lines not yet in the cloud; null = could not be read (the website keeps
        // what it has instead of believing "nothing unsent").
        public int? Unsent { get; }

        // Whether the oldest unsent item of any kind is the same one as at the previous look
        // (it is waiting, not just in the middle of going out). True = it has not moved; false =
        // it moved on or nothing is waiting; null = cannot tell: the first look of the run (there
        // is nothing to compare with) or the counts could not be read. The website keeps its own
        // clock on null, so a restart never resets how long something has been stuck. Judged by
        // what is waiting, never by a clock, so a busy half hour in which every sale goes out
        // within a minute is never mistaken for a stall.
        public bool? UnsentStuck { get; }

        // Refused sales / stock lines / shifts not yet resolved; null = could not be read.
        public int? IdConflicts { get; }

        public DateTime TillClockUtc { get; }

        public string AppVersion { get; }
    }

    // What one beat needs from the till's database, read on a connection of its own.
    public sealed class AliveState
    {
        // The upload switch (config cloud_upload_enabled) as it is right now.
        public bool Enabled { get; set; }

        // config register_id, as typed.
        public string RegisterId { get; set; }

        public int? Unsent { get; set; }

        // The id of the longest-waiting item of each kind that is counted in Unsent (sales, and the
        // three stock-line passes), in a fixed order, 0 = nothing of that kind is waiting. null when
        // Unsent could not be read: the two always succeed or fail together.
        public System.Collections.Generic.IReadOnlyList<long> OldestUnsent { get; set; }

        public int? IdConflicts { get; set; }
    }

    // What the website did with a beat it received.
    public enum AliveAck
    {
        // The beat was stored.
        Accepted,

        // Not stored: the website already holds a beat of this run with the same or a higher number.
        IgnoredOldSeq,

        // Not stored: another run of the program reports for this register and is alive (a second
        // copy of the program, or a copy of this database on another PC).
        IgnoredOtherSession
    }

    public interface IAliveSink
    {
        // Throws when the beat could not be delivered; the caller treats that as "try again at the
        // next beat". Returns what the website did with it.
        Task<AliveAck> SendAsync(AliveReport report, CancellationToken ct);
    }
}
