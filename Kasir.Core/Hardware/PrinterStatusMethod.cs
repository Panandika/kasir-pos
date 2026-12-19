namespace Kasir.Hardware
{
    // How the till asks the printer whether it is really working, after the receipt is sent.
    //   None   - never asks. A print can then only end as "sent, check the paper".
    //   DleEot - method 1: ESC/POS real-time status request (DLE EOT n), the printer answers
    //            with a status byte on the receive wire.
    //   Dsr    - method 2: reads the DSR handshake line the printer drives (no data sent).
    // Which one works depends on the printer cable; the owner picks it on site.
    public enum PrinterStatusMethod
    {
        None,
        DleEot,
        Dsr
    }
}
