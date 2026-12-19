using System;
using System.IO;

namespace Kasir.Hardware
{
    // Serial (COM) receipt printer, 9600 8 N <stop bits> by default 2. Send only writes;
    // SendAndConfirm also asks the printer how it went, by the configured status method.
    // One call is one port session (open, write, drain, optional status read, close); the
    // print queue makes sure two sessions never overlap.
    public class SerialRawPrinter : IRawPrinter, IConfirmingPrinter
    {
        // The most the till waits for one status byte when no data was sent, and for the DSR
        // line to come up after the data is sent. Short on purpose: these run on a worker
        // thread right after a sale, and a printer that never answers must cost the sale
        // screen nothing. After data, the reply wait grows with the data (PrintTiming).
        public const int StatusReplyTimeoutMs = PrintTiming.BaseStatusReplyMs;
        public const int DsrWaitMs = PrintTiming.DsrWaitMs;

        private readonly string _port;
        private readonly int _baud;
        private readonly int _stopBits;
        private readonly PrinterStatusMethod _statusMethod;
        private readonly ISerialPortLinkFactory _links;
        private readonly bool _isWindows;

        public SerialRawPrinter(string port, int baud)
            : this(port, baud, PrinterSettings.DefaultStopBits, PrinterStatusMethod.None, null)
        {
        }

        public SerialRawPrinter(string port, int baud, int stopBits, PrinterStatusMethod statusMethod,
            ISerialPortLinkFactory links, bool? isWindows = null)
        {
            _port = port;
            _baud = baud;
            _stopBits = stopBits == 1 ? 1 : 2;
            _statusMethod = statusMethod;
            _links = links ?? SystemSerialPortLinkFactory.Instance;
            _isWindows = isWindows ?? OperatingSystem.IsWindows();
        }

        public int StopBits => _stopBits;
        public int Baud => _baud;
        public PrinterStatusMethod StatusMethod => _statusMethod;

        public string LastError { get; private set; }

        // Port existence only: opening it would take exclusive access away from a print.
        public bool IsReachable()
        {
            LastError = null;
            if (string.IsNullOrEmpty(_port)) { LastError = "Port serial kosong"; return false; }
            if (_links.PortExists(_port)) return true;
            LastError = $"Port serial '{_port}' tidak ditemukan";
            return false;
        }

        // Writes the data and nothing else (plain sends).
        public bool Send(byte[] data)
        {
            var outcome = SendOnly(data);
            return !outcome.IsFailure;
        }

        public PrintOutcome SendOnly(byte[] data)
        {
            var outcome = Transmit(data, PrinterStatusMethod.None);
            LastError = outcome.IsFailure ? outcome.Detail : null;
            return outcome;
        }

        // Writes the data, then reads the printer status by the configured method on the same
        // open port. Never throws; every way it can go wrong is a Failed outcome.
        public PrintOutcome SendAndConfirm(byte[] data)
        {
            var outcome = Transmit(data, _statusMethod);
            LastError = outcome.IsFailure ? outcome.Detail : null;
            return outcome;
        }

        // Runs method 1 and method 2 once each on one open port, sending no print data. A
        // failure of one method never throws away the reading of the other.
        public StatusProbeResult Probe()
        {
            LastError = null;
            if (string.IsNullOrEmpty(_port))
                return new StatusProbeResult(PrintOutcome.Failed(PrintFailure.NotConfigured, "Port serial kosong"), null, null);

            try
            {
                using (var link = _links.Create(_port, _baud, _stopBits, true))
                {
                    link.Open();
                    var dleEot = EscPosStatus.ReadDleEot(link, StatusReplyTimeoutMs);
                    var dsr = EscPosStatus.ReadDsr(link, DsrWaitMs);
                    return new StatusProbeResult(null, dleEot, dsr);
                }
            }
            catch (Exception ex)
            {
                var problem = Classify(ex);
                LastError = problem.Detail;
                return new StatusProbeResult(problem, null, null);
            }
        }

        private PrintOutcome Transmit(byte[] data, PrinterStatusMethod method)
        {
            if (string.IsNullOrEmpty(_port))
                return PrintOutcome.Failed(PrintFailure.NotConfigured, "Port serial kosong");
            if (data == null || data.Length == 0)
                return PrintOutcome.Failed(PrintFailure.Other, "Data kosong");

            int writeTimeoutMs = PrintTiming.WriteTimeoutMs(data.Length, _baud);

            // started: the first write was about to begin, so from here a failure no longer
            // proves that nothing reached the printer. drained: every byte left the port, so
            // the receipt is delivered whatever happens to the port afterwards.
            bool started = false;
            bool drained = false;
            PrintOutcome outcome = null;

            // Written synchronously and drained before closing: ESCPOS_NET's SerialPrinter
            // queued bytes on a background task that Dispose could cut off mid-receipt.
            try
            {
                using (var link = _links.Create(_port, _baud, _stopBits, method != PrinterStatusMethod.None))
                {
                    link.Open();
                    started = true;
                    link.Write(data, writeTimeoutMs);
                    if (!link.WaitForDrain(writeTimeoutMs))
                    {
                        // Kept, and returned only after the port is closed: an error while
                        // closing must not replace the reason the data did not all go out.
                        outcome = PrintOutcome.Failed(PrintFailure.WriteTimeout,
                            $"Timeout: data belum terkirim semua (port='{_port}', baud={_baud}, stop bit={_stopBits})",
                            bytesMayHaveLeft: true);
                    }
                    else
                    {
                        drained = true;
                        switch (method)
                        {
                            case PrinterStatusMethod.DleEot:
                                outcome = ToOutcome(EscPosStatus.ReadDleEot(link,
                                    PrintTiming.StatusReplyTimeoutMs(data.Length, _baud)));
                                break;
                            case PrinterStatusMethod.Dsr:
                                outcome = ToOutcome(EscPosStatus.ReadDsr(link, DsrWaitMs));
                                break;
                        }
                    }
                }
                // No status method: all that is known is that the data went out.
                return outcome ?? PrintOutcome.SentUnconfirmed();
            }
            catch (Exception ex)
            {
                // An error only while the port was being closed, after the answer was read, does
                // not undo it; after the drain, whatever else goes wrong cannot turn a
                // delivered receipt into a failure: at worst it is "sent, not confirmed".
                if (outcome != null) return outcome;
                if (drained)
                    return PrintOutcome.SentUnconfirmed("Data terkirim, tetapi port bermasalah sesudahnya: "
                        + PrintOutcome.DescribeException(ex));

                var failed = Classify(ex);
                return started ? failed with { BytesMayHaveLeft = true } : failed;
            }
        }

        // A status the printer gave after the data was sent. Only a full, valid "ready" confirms.
        // A printer that reports a problem after the data went out keeps the data, so that is
        // "sent with a problem", not a failure to print. A low DSR line is never a problem on
        // its own: a printer that is busy taking in a long receipt holds it low.
        private static PrintOutcome ToOutcome(PrinterStatusReading reading)
        {
            switch (reading.Kind)
            {
                case PrinterReadingKind.Ready:
                    return PrintOutcome.Confirmed(reading.Text, reading.PaperNearEnd);
                case PrinterReadingKind.NotReady when reading.Method != PrinterStatusMethod.Dsr:
                    return PrintOutcome.SentWithProblem(reading.Problem, reading.Text);
                default:
                    return PrintOutcome.SentUnconfirmed(reading.Text);
            }
        }

        private PrintOutcome Classify(Exception ex)
        {
            string detail = $"{ex.GetType().Name}: {ex.Message} (port='{_port}', baud={_baud}, stop bit={_stopBits})";
            // Windows says "access denied" only for a port another program holds, and reports a
            // missing port another way. macOS and Linux say "access denied" for a name that does
            // not exist, so there a port the system does not list is missing.
            if (ex is UnauthorizedAccessException)
                return PrintOutcome.Failed(_isWindows || _links.PortExists(_port) ? PrintFailure.PortBusy : PrintFailure.PortMissing, detail);
            if (ex is TimeoutException)
                return PrintOutcome.Failed(PrintFailure.WriteTimeout, detail);
            if (ex is ArgumentException || ex is FileNotFoundException || ex is DirectoryNotFoundException
                || (ex is IOException && !_links.PortExists(_port)))
                return PrintOutcome.Failed(PrintFailure.PortMissing, detail);
            return PrintOutcome.Failed(PrintFailure.Other, detail);
        }
    }
}
