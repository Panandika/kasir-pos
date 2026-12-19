using System;
using System.Globalization;

namespace Kasir.Hardware
{
    // The two status read-back methods (design A8, hardware test B3). Neither is verified on
    // the store's printer and cable; the test screen shows which one answers.
    //
    // Method 1, ESC/POS real-time status: DLE EOT n = 10 04 n, answered by one byte.
    //   n=1 printer status, n=2 offline cause, n=4 roll paper sensor.
    //   Every reply has fixed bits: bit0=0, bit1=1, bit4=1, bit7=0, so (reply & 0x93) == 0x12.
    //   n=1: bit3 = off-line.  n=2: bit2 = cover open, bit5 = paper end stopped printing,
    //   bit6 = error.  n=4: bits 2-3 = paper near end, bits 5-6 = paper end.
    // Method 2, DSR line: the printer raises its DTR output (the till's DSR input) while it
    //   is on, on-line and able to take data; low = off, off-line, buffer full or cable not
    //   carrying the line. It cannot tell paper-out from off.
    public static class EscPosStatus
    {
        public const int PrinterStatus = 1;
        public const int OfflineCause = 2;
        public const int PaperSensor = 4;

        // Pause after the data left the port, before the input buffer is cleared and the first
        // question asked: an echo of the data's last bytes must not pass for an answer.
        public const int SettleMs = 20;

        public static byte[] Request(int n) => new byte[] { 0x10, 0x04, (byte)n };

        // A genuine DLE EOT reply has the fixed bits; anything else is line noise or another device.
        public static bool IsStatusByte(int reply) => reply >= 0 && (reply & 0x93) == 0x12;

        public static bool IsOffline(int printerStatus) => (printerStatus & 0x08) != 0;
        public static bool IsCoverOpen(int offlineCause) => (offlineCause & 0x04) != 0;
        public static bool IsPaperEndStop(int offlineCause) => (offlineCause & 0x20) != 0;
        public static bool IsErrorOccurred(int offlineCause) => (offlineCause & 0x40) != 0;
        public static bool IsPaperEnd(int paperSensor) => (paperSensor & 0x60) != 0;
        public static bool IsPaperNearEnd(int paperSensor) => (paperSensor & 0x0C) != 0;

        public static string Hex(int b) => "0x" + b.ToString("X2", CultureInfo.InvariantCulture);

        // Method 1: asks all three questions. Ready (the only reading that confirms a print)
        // needs a valid reply to each of them saying on-line, cover closed and paper present.
        // A problem the printer reports is returned even when another answer is missing.
        // Never throws; a request that cannot be written counts as no answer.
        public static PrinterStatusReading ReadDleEot(ISerialPortLink link, int replyTimeoutMs, int writeTimeoutMs = PrintTiming.StatusRequestWriteTimeoutMs)
        {
            Pause(link, SettleMs);

            int status = Ask(link, PrinterStatus, replyTimeoutMs, writeTimeoutMs);
            if (status < 0)
                return Reading(PrinterReadingKind.NoAnswer, PrintFailure.None, false,
                    "Tidak ada jawaban dari printer (metode 1 tidak bekerja lewat kabel ini, atau printer mati).");
            if (!IsStatusByte(status))
                return Reading(PrinterReadingKind.Garbage, PrintFailure.None, false,
                    "Jawaban tidak dikenal (" + Hex(status) + "): bukan jawaban status printer.");

            int cause = Ask(link, OfflineCause, replyTimeoutMs, writeTimeoutMs);
            int paper = Ask(link, PaperSensor, replyTimeoutMs, writeTimeoutMs);
            bool causeOk = IsStatusByte(cause);
            bool paperOk = IsStatusByte(paper);
            bool offline = IsOffline(status);

            if (causeOk && IsCoverOpen(cause))
                return Reading(PrinterReadingKind.NotReady, PrintFailure.CoverOpen, false,
                    "Printer menjawab: " + (offline ? "OFFLINE, " : "") + "penutup terbuka.");
            if ((causeOk && IsPaperEndStop(cause)) || (paperOk && IsPaperEnd(paper)))
                return Reading(PrinterReadingKind.NotReady, PrintFailure.PaperOut, false,
                    "Printer menjawab: " + (offline ? "OFFLINE, " : "ONLINE, tetapi ") + "kertas habis.");
            if (causeOk && IsErrorOccurred(cause))
                return Reading(PrinterReadingKind.NotReady, PrintFailure.Other, false,
                    "Printer menjawab: " + (offline ? "OFFLINE, " : "ONLINE, tetapi ") + "ada kesalahan printer (jawaban 2, bit 6).");
            if (offline)
                return Reading(PrinterReadingKind.NotReady, PrintFailure.Offline, false,
                    "Printer menjawab: OFFLINE (sebab tidak diketahui).");

            if (!causeOk || !paperOk)
            {
                string missing = !causeOk && !paperOk ? "penutup dan sensor kertas"
                    : !causeOk ? "penutup/sebab offline" : "sensor kertas";
                return Reading(PrinterReadingKind.Partial, PrintFailure.None, false,
                    "Printer menjawab ONLINE, tetapi " + missing + " tidak menjawab dengan benar: tidak bisa dipastikan.");
            }

            if (IsPaperNearEnd(paper))
                return Reading(PrinterReadingKind.Ready, PrintFailure.None, true,
                    "Printer menjawab: ONLINE, kertas ada tetapi hampir habis.");
            return Reading(PrinterReadingKind.Ready, PrintFailure.None, false,
                "Printer menjawab: ONLINE, penutup tertutup, kertas ada.");
        }

        // Method 2: DSR high within the wait = ready. A printer still busy printing the receipt
        // may hold the line low for a moment, hence the wait. A port that cannot report the
        // line at all is "no answer", never an exception.
        public static PrinterStatusReading ReadDsr(ISerialPortLink link, int waitMs)
        {
            bool high;
            try
            {
                high = link.WaitForDsr(waitMs);
            }
            catch (Exception ex) when (ex is TimeoutException || ex is InvalidOperationException
                                       || ex is System.IO.IOException || ex is UnauthorizedAccessException
                                       || ex is NotSupportedException || ex is PlatformNotSupportedException)
            {
                return DsrReading(PrinterReadingKind.NoAnswer, PrintFailure.None,
                    "Garis DSR tidak bisa dibaca lewat port ini.");
            }
            return high
                ? DsrReading(PrinterReadingKind.Ready, PrintFailure.None, "Garis DSR tinggi: printer siap.")
                : DsrReading(PrinterReadingKind.NotReady, PrintFailure.Offline,
                    "Garis DSR rendah: printer mati, offline, sibuk, atau kabel tidak membawa garis DSR.");
        }

        private static PrinterStatusReading Reading(PrinterReadingKind kind, PrintFailure problem, bool nearEnd, string text)
        {
            return new PrinterStatusReading(PrinterStatusMethod.DleEot, kind, problem, nearEnd, text);
        }

        private static PrinterStatusReading DsrReading(PrinterReadingKind kind, PrintFailure problem, string text)
        {
            return new PrinterStatusReading(PrinterStatusMethod.Dsr, kind, problem, false, text);
        }

        private static void Pause(ISerialPortLink link, int ms)
        {
            try { link.Pause(ms); }
            catch (Exception) { /* a failed pause only means a shorter settle time */ }
        }

        private static int Ask(ISerialPortLink link, int n, int timeoutMs, int writeTimeoutMs)
        {
            try
            {
                link.DiscardInBuffer();
                link.Write(Request(n), writeTimeoutMs);
                return link.ReadByte(timeoutMs);
            }
            catch (Exception ex) when (ex is TimeoutException || ex is InvalidOperationException
                                       || ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                return -1;
            }
        }
    }
}
