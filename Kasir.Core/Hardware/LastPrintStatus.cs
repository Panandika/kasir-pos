using System;

namespace Kasir.Hardware
{
    public enum PrintSeverity
    {
        None,     // nothing printed yet, or still printing
        Ok,       // the printer received the receipt and reported no problem
        Warning,  // sent but not confirmed, or a notice such as "paper nearly out"
        Error     // failed, or the printer reported a problem
    }

    public sealed record PrintStatusLine(string Text, PrintSeverity Severity);

    // The result of the last real receipt print, for the sale screen footer. A problem stays
    // here until the next print that went out: nothing else clears it except saving the printer
    // settings, so it survives screen changes and never blocks a scan or a sale.
    public sealed class LastPrintStatus
    {
        public const string PendingText = "Mencetak...";

        public static LastPrintStatus Current { get; } = new LastPrintStatus();

        private readonly object _lock = new object();
        private PrintOutcome _last;
        private int _pending;

        // Raised on whichever thread changed the status; UI code must hop to its own thread.
        public event Action Changed;

        public PrintOutcome Last
        {
            get { lock (_lock) return _last; }
        }

        // True while at least one receipt is waiting for the printer or being sent.
        public bool IsPending
        {
            get { lock (_lock) return _pending > 0; }
        }

        public void Record(PrintOutcome outcome)
        {
            if (outcome == null) return;
            lock (_lock) _last = outcome;
            Changed?.Invoke();
        }

        // A receipt was handed to the print queue.
        public void BeginPending()
        {
            lock (_lock) _pending++;
            Changed?.Invoke();
        }

        // A receipt left the print queue; its outcome becomes the last print in the same step,
        // so the footer never shows "printing" next to an old result or the reverse.
        public void CompletePending(PrintOutcome outcome)
        {
            lock (_lock)
            {
                if (_pending > 0) _pending--;
                if (outcome != null) _last = outcome;
            }
            Changed?.Invoke();
        }

        public void Clear()
        {
            lock (_lock) _last = null;
            Changed?.Invoke();
        }

        public PrintStatusLine Describe() => IsPending ? PendingLineAfter(Last) : Describe(Last);

        public static PrintStatusLine PendingLine => new PrintStatusLine(PendingText, PrintSeverity.None);

        // "Mencetak..." while a receipt goes out. When the print before it ended in a problem, the
        // problem is shown too, in red: a rush of sales would otherwise keep the line on
        // "Mencetak..." all afternoon and nobody would see that receipts are not coming out.
        public static PrintStatusLine PendingLineAfter(PrintOutcome last)
        {
            if (last == null || !last.IsProblem) return PendingLine;
            return new PrintStatusLine(PendingText + " (struk sebelumnya bermasalah: " + last.ProblemSummary + ")",
                PrintSeverity.Error);
        }

        public static PrintStatusLine Describe(PrintOutcome outcome)
        {
            if (outcome == null) return new PrintStatusLine("Belum ada struk dicetak", PrintSeverity.None);
            switch (outcome.Kind)
            {
                case PrintResultKind.Confirmed:
                    return outcome.PaperNearEnd
                        ? new PrintStatusLine(Prefix(outcome, "Struk diterima printer, " + PrintOutcome.NearEndMessage), PrintSeverity.Warning)
                        : new PrintStatusLine(Prefix(outcome, PrintOutcome.ConfirmedMessage), PrintSeverity.Ok);
                case PrintResultKind.SentUnconfirmed:
                    return new PrintStatusLine(Prefix(outcome, PrintOutcome.SentUnconfirmedMessage), PrintSeverity.Warning);
                case PrintResultKind.SentWithProblem:
                    string which = string.IsNullOrEmpty(outcome.Reference) ? "struk" : "struk " + outcome.Reference;
                    return new PrintStatusLine("Printer: " + PrintOutcome.ProblemReason(outcome.Failure)
                        + " — " + which + " mungkin tercetak setelah diperbaiki", PrintSeverity.Error);
                default:
                    string who = string.IsNullOrEmpty(outcome.Reference) ? "STRUK" : "STRUK " + outcome.Reference;
                    string verdict = outcome.IsOutcomeUnknown ? " MUNGKIN TIDAK TERCETAK: " : " TIDAK TERCETAK: ";
                    return new PrintStatusLine(who + verdict + PrintOutcome.FailureReason(outcome.Failure),
                        PrintSeverity.Error);
            }
        }

        private static string Prefix(PrintOutcome outcome, string text) =>
            string.IsNullOrEmpty(outcome.Reference) ? text : outcome.Reference + ": " + text;
    }
}
