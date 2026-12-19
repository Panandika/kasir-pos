using System;
using Kasir.Data.Repositories;

namespace Kasir.Hardware
{
    public class CashDrawer : ICashDrawer
    {
        private readonly IRawPrinter _raw;

        public CashDrawer(IRawPrinter raw)
        {
            _raw = raw;
        }

        public CashDrawer(string printerName)
            : this(RawPrinterFactory.Create("", printerName))
        {
        }

        public CashDrawer(ConfigRepository config)
            : this(RawPrinterFactory.Create(PrinterSettings.Load(config)))
        {
        }

        public string LastError => _raw.LastError;

        // Kicks pin 0. A failed kick on a serial printer is a port problem (missing, busy,
        // timed out), never a pin problem, so only other printers get the pin 1 retry.
        public bool Open() => Open(out _);

        // mayHaveLeft: on a failure, whether any kick may already have gone out.
        private bool Open(out bool mayHaveLeft)
        {
            bool ok = _raw.Send(EscPosCommands.KickDrawerPin0);
            mayHaveLeft = !ok && DeliveryTracking.MayHaveLeft(_raw);
            if (ok)
                return true;

            if (_raw is IConfirmingPrinter)
                return false;

            ok = _raw.Send(EscPosCommands.KickDrawerPin1);
            mayHaveLeft |= !ok && DeliveryTracking.MayHaveLeft(_raw);
            return ok;
        }

        // One kick, with the reason when it did not go out. Never throws.
        public PrintOutcome OpenWithOutcome()
        {
            try
            {
                if (_raw is IConfirmingPrinter serial) return serial.SendOnly(EscPosCommands.KickDrawerPin0);
                if (_raw is NullRawPrinter) return PrintOutcome.Failed(PrintFailure.NotConfigured, _raw.LastError);
                return Open(out bool mayHaveLeft)
                    ? PrintOutcome.SentUnconfirmed()
                    : PrintOutcome.Failed(PrintFailure.Other, _raw.LastError, mayHaveLeft);
            }
            catch (Exception ex)
            {
                return PrintOutcome.FailedBy(ex, bytesMayHaveLeft: true);
            }
        }
    }
}
