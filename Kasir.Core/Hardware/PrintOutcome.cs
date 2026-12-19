using System;

namespace Kasir.Hardware
{
    // How one print attempt ended. Exactly one of four, and only Confirmed may be shown as
    // a success to the cashier:
    //   Confirmed       - after the data was sent the printer itself answered every status
    //                     question: on-line, cover closed, paper present. It says the printer
    //                     received the receipt, not that every line is on paper.
    //   SentUnconfirmed - every byte was handed to the printer port, nothing says whether it
    //                     printed. This is all the "none" status method can ever report.
    //   SentWithProblem - every byte was sent and the printer then reported a problem (paper
    //                     out, cover open, off-line). The printer keeps what it received, so
    //                     the receipt may come out by itself once the problem is fixed.
    //   Failed          - the receipt did not come out as it should. "TIDAK tercetak" is said
    //                     only when it is certain that no byte left for the printer (no
    //                     port, port busy, nothing configured). Once the first byte may have
    //                     left (BytesMayHaveLeft) or the job was given up on, the outcome is
    //                     unknown: the receipt may be on paper and the drawer may have opened.
    //                     A job refused only because an earlier job is still stuck on the same
    //                     printer (StillStuck) never started, so it is definite: not printed.
    public enum PrintResultKind
    {
        Confirmed,
        SentUnconfirmed,
        SentWithProblem,
        Failed
    }

    public enum PrintFailure
    {
        None,
        NotConfigured,
        PortMissing,
        PortBusy,
        WriteTimeout,
        NotResponding,
        StillStuck,
        Offline,
        PaperOut,
        CoverOpen,
        Other
    }

    // Detail: technical text for the log and the test screen (exception text, raw status
    // byte). Reference: the receipt number the attempt was for, when there is one.
    // PaperNearEnd: a Confirmed print where the printer also said the roll is nearly empty.
    // BytesMayHaveLeft: a failure at or after the moment the first byte was handed to the port
    // or device, so some of it may have reached the printer.
    public sealed record PrintOutcome(PrintResultKind Kind, PrintFailure Failure, string Detail, string Reference,
        bool PaperNearEnd = false, bool BytesMayHaveLeft = false)
    {
        public const string SentUnconfirmedMessage = "Struk terkirim, periksa kertas";
        public const string ConfirmedMessage = "Struk diterima printer";
        public const string NearEndMessage = "kertas hampir habis";

        public static PrintOutcome Confirmed(string detail = null, bool paperNearEnd = false) =>
            new PrintOutcome(PrintResultKind.Confirmed, PrintFailure.None, detail, null, paperNearEnd);

        public static PrintOutcome SentUnconfirmed(string detail = null) =>
            new PrintOutcome(PrintResultKind.SentUnconfirmed, PrintFailure.None, detail, null);

        public static PrintOutcome SentWithProblem(PrintFailure problem, string detail = null) =>
            new PrintOutcome(PrintResultKind.SentWithProblem, problem == PrintFailure.None ? PrintFailure.Other : problem, detail, null);

        public static PrintOutcome Failed(PrintFailure failure, string detail = null, bool bytesMayHaveLeft = false) =>
            new PrintOutcome(PrintResultKind.Failed, failure == PrintFailure.None ? PrintFailure.Other : failure, detail, null,
                false, bytesMayHaveLeft);

        // A failure from an exception. The message of an exception can itself throw; the log
        // line must still be written.
        public static PrintOutcome FailedBy(Exception ex, bool bytesMayHaveLeft = false) =>
            Failed(PrintFailure.Other, DescribeException(ex), bytesMayHaveLeft);

        public static string DescribeException(Exception ex)
        {
            try { return ex.GetType().Name + ": " + ex.Message; }
            catch (Exception) { return ex?.GetType().Name ?? "Exception"; }
        }

        // The receipt did not come out as it should.
        public bool IsFailure => Kind == PrintResultKind.Failed;

        // Needs somebody's attention: the data did not go out, or the printer reported a problem.
        public bool IsProblem => Kind == PrintResultKind.Failed || Kind == PrintResultKind.SentWithProblem;

        // True when the bytes were certainly handed to the printer (so a cash-drawer kick in them
        // went out). False for a failure, including an unknown one: see IsOutcomeUnknown.
        public bool DataSent => Kind != PrintResultKind.Failed;

        // A failure where nobody knows whether any bytes went out: the first byte may already
        // have left, or the job was given up on after its time bound.
        public bool IsOutcomeUnknown =>
            Kind == PrintResultKind.Failed && (BytesMayHaveLeft || Failure == PrintFailure.NotResponding);

        // The cashier's line when a drawer kick did not (certainly) go out.
        public string DrawerProblem =>
            (IsOutcomeUnknown ? "Laci mungkin tidak terbuka: " : "Laci tidak terbuka: ") + FailureReason(Failure);

        public PrintOutcome ForReceipt(string reference) => this with { Reference = reference };

        // A few words on what is wrong, for the line shown while the next receipt is going out
        // ("KLR-01-0007, kertas habis"). Meaningful for a problem only.
        public string ProblemSummary
        {
            get
            {
                string reason = Kind == PrintResultKind.SentWithProblem ? ProblemReason(Failure)
                    : IsOutcomeUnknown ? "mungkin tidak tercetak, " + FailureReason(Failure)
                    : FailureReason(Failure);
                return string.IsNullOrEmpty(Reference) ? reason : Reference + ", " + reason;
            }
        }

        // Plain Indonesian for the cashier.
        public string Message => Kind switch
        {
            PrintResultKind.Confirmed => PaperNearEnd ? ConfirmedMessage + ", " + NearEndMessage : ConfirmedMessage,
            PrintResultKind.SentUnconfirmed => SentUnconfirmedMessage,
            PrintResultKind.SentWithProblem => "Printer: " + ProblemReason(Failure) + " — struk mungkin tercetak setelah diperbaiki",
            _ when IsOutcomeUnknown => "Struk mungkin tidak tercetak: " + FailureReason(Failure),
            _ => "Struk TIDAK tercetak: " + FailureReason(Failure)
        };

        // Why the data did not go out.
        public static string FailureReason(PrintFailure failure) => failure switch
        {
            PrintFailure.NotConfigured => "printer belum diatur",
            PrintFailure.PortMissing => "port printer tidak ditemukan",
            PrintFailure.PortBusy => "port printer sedang dipakai",
            PrintFailure.WriteTimeout => "printer tidak menerima data",
            PrintFailure.NotResponding => "printer tidak menjawab",
            PrintFailure.StillStuck => "printer masih macet dari cetakan sebelumnya; jika tetap begitu, tutup dan buka lagi program",
            PrintFailure.Offline => "printer mati atau offline",
            PrintFailure.PaperOut => "kertas habis",
            PrintFailure.CoverOpen => "penutup printer terbuka",
            _ => "printer bermasalah"
        };

        // What the printer reported after the data was sent.
        public static string ProblemReason(PrintFailure problem) => problem switch
        {
            PrintFailure.PaperOut => "kertas habis",
            PrintFailure.CoverOpen => "penutup terbuka",
            PrintFailure.Offline => "offline",
            PrintFailure.Other => "melaporkan kesalahan",
            _ => FailureReason(problem)
        };
    }
}
