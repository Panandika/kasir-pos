namespace Kasir.Hardware
{
    // Whether the printer's port exists, as the 30-second footer poll sees it. Port present
    // says nothing about the printer itself: it is never shown as a tick.
    public enum PortCheck
    {
        Present,
        Missing,
        Error
    }

    // The wording of the two printer indicators, from real state only: the last print and
    // the port check. A green tick (Ok) appears only after a print the printer confirmed.
    public static class PrinterStatusText
    {
        public const string NotTriedText = "Printer: belum dicoba";
        public const string NotSetUpText = "Printer belum diatur";

        // Shell status bar badge (every screen).
        public static PrintStatusLine Badge(PortCheck port, PrintOutcome last, bool pending = false)
        {
            if (pending)
                return last != null && last.IsProblem
                    ? new PrintStatusLine("Printer: mencetak... (sebelumnya bermasalah)", PrintSeverity.Error)
                    : new PrintStatusLine("Printer: mencetak...", PrintSeverity.None);
            if (last != null && last.IsOutcomeUnknown)
                return new PrintStatusLine("Printer: struk mungkin gagal", PrintSeverity.Error);
            if (last != null && last.IsFailure)
                return new PrintStatusLine("Printer: struk gagal", PrintSeverity.Error);
            if (last != null && last.Kind == PrintResultKind.SentWithProblem)
                return new PrintStatusLine("Printer: " + PrintOutcome.ProblemReason(last.Failure), PrintSeverity.Error);
            if (port == PortCheck.Missing)
                return new PrintStatusLine("Printer offline", PrintSeverity.Warning);
            if (port == PortCheck.Error)
                return new PrintStatusLine("Printer error", PrintSeverity.Error);
            if (last == null)
                return new PrintStatusLine(NotTriedText, PrintSeverity.None);
            if (last.Kind == PrintResultKind.Confirmed)
                return last.PaperNearEnd
                    ? new PrintStatusLine("Printer: " + PrintOutcome.NearEndMessage, PrintSeverity.Warning)
                    : new PrintStatusLine("Printer ✓", PrintSeverity.Ok);
            return new PrintStatusLine("Printer: terkirim", PrintSeverity.Warning);
        }

        // What the tick means, for the badge's tooltip: the printer answered "ready" after the
        // last receipt was sent. It is not proof that every line is on paper.
        public static string BadgeTip(PortCheck port, PrintOutcome last, bool pending = false)
        {
            if (pending)
                return last != null && last.IsProblem
                    ? "Struk sedang dikirim ke printer. " + BadgeTip(port, last)
                    : "Struk sedang dikirim ke printer.";
            if (last == null) return "Belum ada struk yang dikirim sejak program dibuka.";
            switch (last.Kind)
            {
                case PrintResultKind.Confirmed:
                    return "Printer menjawab siap setelah struk terakhir dikirim. Ini belum menjamin semua baris sudah keluar di kertas.";
                case PrintResultKind.SentUnconfirmed:
                    return "Struk terakhir sudah dikirim ke printer, tetapi printer tidak bisa memastikan. Lihat apakah struk keluar.";
                case PrintResultKind.SentWithProblem:
                    return "Struk sudah dikirim, tetapi printer melaporkan masalah. Perbaiki; struk mungkin keluar sendiri.";
                default:
                    return last.IsOutcomeUnknown
                        ? "Tidak diketahui apakah struk terakhir sampai ke printer. Periksa kertas sebelum cetak ulang."
                        : "Struk terakhir TIDAK sampai ke printer. Cetak ulang setelah masalahnya diperbaiki.";
            }
        }

        // Sale screen footer: while a receipt is going out, "printing"; otherwise the last real
        // print when there is one; before the first print, what is already known to be wrong
        // (port missing). A till with no printer chosen is not an error: neutral, never red.
        public static PrintStatusLine SaleFooter(bool configured, string portProblem, PrintOutcome last, bool pending = false)
        {
            if (!configured) return new PrintStatusLine(NotSetUpText, PrintSeverity.None);
            if (pending) return LastPrintStatus.PendingLineAfter(last);
            if (last != null) return LastPrintStatus.Describe(last);
            if (!string.IsNullOrEmpty(portProblem)) return new PrintStatusLine("Printer: " + portProblem, PrintSeverity.Error);
            return new PrintStatusLine("Printer: belum ada struk", PrintSeverity.None);
        }
    }
}
