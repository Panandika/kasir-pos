using System;

namespace Kasir.Hardware
{
    // Time limits that grow with the size of the print job and the serial speed, so a long
    // receipt is not cut off and a short test is not slow. All results are bounded.
    public static class PrintTiming
    {
        // Start + 8 data + 2 stop bits.
        private const int BitsPerByte = 11;

        public const int MinWriteTimeoutMs = 5000;
        public const int MaxWriteTimeoutMs = 60000;
        public const int BaseStatusReplyMs = 500;
        public const int MaxStatusReplyMs = 15000;
        public const int MinJobBoundMs = 15000;
        public const int MaxJobBoundMs = 180000;
        public const int StatusRequestWriteTimeoutMs = 1000;
        public const int DsrWaitMs = 1500;

        // How long the bytes need on the wire.
        public static int TransmitMs(int bytes, int baud)
        {
            if (bytes <= 0 || baud <= 0) return 0;
            long ms = (long)bytes * BitsPerByte * 1000 / baud;
            return (int)Math.Min(ms, int.MaxValue / 4);
        }

        // Write and drain limit for the print data: wire time plus half again plus 2 s.
        public static int WriteTimeoutMs(int bytes, int baud)
        {
            long ms = TransmitMs(bytes, baud) * 3L / 2 + 2000;
            return (int)Math.Clamp(ms, MinWriteTimeoutMs, MaxWriteTimeoutMs);
        }

        // How long to wait for one status byte after the data: the printer may still be
        // taking the tail of the data out of the cable's buffer, and answers after that.
        public static int StatusReplyTimeoutMs(int bytes, int baud)
        {
            long ms = BaseStatusReplyMs + TransmitMs(bytes, baud);
            return (int)Math.Clamp(ms, BaseStatusReplyMs, MaxStatusReplyMs);
        }

        // The most one print job may take in total before the queue gives up on it.
        public static int JobBoundMs(int bytes, int baud)
        {
            long ms = 2L * WriteTimeoutMs(bytes, baud) + 3L * StatusReplyTimeoutMs(bytes, baud) + DsrWaitMs + 5000;
            return (int)Math.Clamp(ms, MinJobBoundMs, MaxJobBoundMs);
        }

        public static TimeSpan JobBound(int bytes, int baud) => TimeSpan.FromMilliseconds(JobBoundMs(bytes, baud));
    }
}
