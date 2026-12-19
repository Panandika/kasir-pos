using System;
using System.IO;

namespace Kasir.Hardware
{
    public class FileRawPrinter : IRawPrinter, IDeliveryTracking
    {
        private readonly string _path;

        public FileRawPrinter(string path)
        {
            _path = path;
        }

        public string LastError { get; private set; }

        // Set the moment the write begins; false when the device could not even be opened.
        public bool BytesMayHaveLeft { get; private set; }

        // Device node existence only, nothing written. Windows LPTn/COMn device names are
        // not files and cannot be checked without opening the port, so they count as present.
        public bool IsReachable()
        {
            LastError = null;
            if (string.IsNullOrEmpty(_path)) { LastError = "Path device kosong"; return false; }
            if (File.Exists(_path)) return true;
            if (OperatingSystem.IsWindows() && IsDosDeviceName(_path)) return true;
            LastError = $"Device '{_path}' tidak ditemukan";
            return false;
        }

        // The name of a device without the ways Windows lets it be written: "\\.\COM3", "COM3:"
        // and " COM3 " are all "COM3". Anything else (a spooler queue name, a Unix path) is left
        // as it is, apart from the blanks around it.
        public static string NormalizeDeviceName(string name)
        {
            return SystemSerialPortLinkFactory.NormalizePortName((name ?? "").Trim().TrimEnd(':'));
        }

        private static bool IsDosDeviceName(string path)
        {
            string name = NormalizeDeviceName(path);
            if (string.Equals(name, "PRN", StringComparison.OrdinalIgnoreCase)) return true;
            return name.Length == 4
                && (name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
                && char.IsDigit(name[3]);
        }

        public bool Send(byte[] data)
        {
            LastError = null;
            BytesMayHaveLeft = false;
            if (string.IsNullOrEmpty(_path)) { LastError = "Path device kosong"; return false; }
            if (data == null || data.Length == 0) { LastError = "Data kosong"; return false; }

            // Written synchronously: ESCPOS_NET's FilePrinter queued bytes on a background
            // task and dropped them on Dispose, so a receipt could report success yet never
            // print. FileMode.Open so a wrong path fails instead of creating a plain file.
            bool delivered = false;
            try
            {
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    BytesMayHaveLeft = true;
                    stream.Write(data, 0, data.Length);
                    stream.Flush();
                    delivered = true;
                }
                return true;
            }
            catch (Exception ex)
            {
                // An error only while closing, after everything was written and flushed, does
                // not undo the delivery.
                if (delivered) return true;
                LastError = $"{ex.GetType().Name}: {ex.Message} (path='{_path}')";
                return false;
            }
        }
    }
}
