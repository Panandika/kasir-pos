namespace Kasir.Hardware
{
    public interface IRawPrinter
    {
        bool Send(byte[] data);

        /// <summary>
        /// Non-intrusive presence check for status polling: never sends print data
        /// (no spool job, no bytes on the port). Sets LastError when false.
        /// </summary>
        bool IsReachable();
        string LastError { get; }
    }

    /// <summary>
    /// A printer that knows how far its last Send got. BytesMayHaveLeft is true when the
    /// first byte was handed to the device before the Send ended, so a failed Send may still
    /// have printed something or kicked the drawer. A printer that does not implement this
    /// is treated as "may have": a failure is only called definite when it is certain.
    /// </summary>
    public interface IDeliveryTracking
    {
        bool BytesMayHaveLeft { get; }
    }

    public static class DeliveryTracking
    {
        public static bool MayHaveLeft(IRawPrinter raw) => !(raw is IDeliveryTracking t) || t.BytesMayHaveLeft;
    }
}
