using System;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace Kasir.Hardware
{
    public class ReceiptPrinter : IReceiptPrinter
    {
        private readonly IRawPrinter _raw;

        public ReceiptPrinter(IRawPrinter raw)
        {
            _raw = raw;
        }

        public ReceiptPrinter(string printerName)
            : this(RawPrinterFactory.Create("", printerName))
        {
        }

        public ReceiptPrinter(ConfigRepository config)
            : this(RawPrinterFactory.Create(PrinterSettings.Load(config)))
        {
        }

        public string LastError => _raw.LastError;

        public bool Print(byte[] escPosData)
        {
            return _raw.Send(escPosData);
        }

        // Prints a receipt and says how it ended. A printer that can read its own status back
        // (serial, with a status method set) can confirm; every other printer can only report
        // "sent" or "failed". Never throws.
        public PrintOutcome PrintWithOutcome(byte[] escPosData)
        {
            try
            {
                if (_raw is IConfirmingPrinter confirming) return confirming.SendAndConfirm(escPosData);
                if (_raw is NullRawPrinter) return PrintOutcome.Failed(PrintFailure.NotConfigured, _raw.LastError);
                return _raw.Send(escPosData)
                    ? PrintOutcome.SentUnconfirmed()
                    : PrintOutcome.Failed(PrintFailure.Other, _raw.LastError, DeliveryTracking.MayHaveLeft(_raw));
            }
            catch (Exception ex)
            {
                // An exception says nothing about how far the send got.
                return PrintOutcome.FailedBy(ex, bytesMayHaveLeft: true);
            }
        }

        // Runs both status read-back methods once, sending no print data. Null when this
        // printer cannot read a status back at all (not a serial printer).
        public StatusProbeResult ProbeStatus()
        {
            return (_raw as IConfirmingPrinter)?.Probe();
        }

        // Polled every 30 s by the footer status; must not send anything to the printer.
        public bool IsAvailable()
        {
            return _raw.IsReachable();
        }

        /// <summary>
        /// Builds a printer from config read through a connection this method opens and
        /// disposes. For background callers (status poller) that must not keep connections.
        /// </summary>
        public static ReceiptPrinter FromConfig(Func<SqliteConnection> openConnection)
        {
            using (var conn = openConnection())
            {
                return new ReceiptPrinter(new ConfigRepository(conn));
            }
        }
    }
}
