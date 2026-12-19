using System;
using System.Diagnostics;
using System.IO.Ports;
using System.Threading;

namespace Kasir.Hardware
{
    // One open serial connection to the printer. The seam that lets the status read-back be
    // tested with a fake port: SerialRawPrinter only talks to this.
    public interface ISerialPortLink : IDisposable
    {
        // Throws UnauthorizedAccessException when the port is in use or access is denied;
        // ArgumentException, FileNotFoundException, DirectoryNotFoundException or IOException
        // when it does not exist.
        void Open();

        // Throws TimeoutException when the port does not take the bytes within timeoutMs.
        void Write(byte[] data, int timeoutMs);

        // Waits without touching the port (lets the cable settle before the status is asked).
        void Pause(int ms);

        // True once every written byte has left the port's output buffer.
        bool WaitForDrain(int timeoutMs);

        void DiscardInBuffer();

        // The next byte the printer sent, or -1 when none arrives within timeoutMs.
        int ReadByte(int timeoutMs);

        // True as soon as the DSR line is high; false when it stays low for timeoutMs.
        bool WaitForDsr(int timeoutMs);
    }

    public interface ISerialPortLinkFactory
    {
        bool PortExists(string port);

        // assertDtr: raise the till's DTR output, which some printers want before they answer.
        ISerialPortLink Create(string port, int baud, int stopBits, bool assertDtr);
    }

    public sealed class SystemSerialPortLinkFactory : ISerialPortLinkFactory
    {
        public static readonly SystemSerialPortLinkFactory Instance = new SystemSerialPortLinkFactory();

        // "\\.\COM12" and "COM12" are the same port: Windows lists the short form only.
        public static string NormalizePortName(string port)
        {
            string name = (port ?? "").Trim();
            if (name.StartsWith(@"\\.\", StringComparison.Ordinal)) name = name.Substring(4);
            return name;
        }

        public bool PortExists(string port)
        {
            string wanted = NormalizePortName(port);
            foreach (var p in PrinterDiscovery.EnumerateSerialPorts())
            {
                if (string.Equals(NormalizePortName(p), wanted, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public ISerialPortLink Create(string port, int baud, int stopBits, bool assertDtr)
        {
            return new SystemSerialPortLink(port, baud, stopBits, assertDtr);
        }
    }

    // 9600 8 N <stopBits>, no flow control (the handshake lines are only read, never obeyed).
    internal sealed class SystemSerialPortLink : ISerialPortLink
    {
        private const int PollMs = 50;

        private readonly SerialPort _port;

        public SystemSerialPortLink(string port, int baud, int stopBits, bool assertDtr)
        {
            _port = new SerialPort(port, baud, Parity.None, 8, stopBits == 1 ? StopBits.One : StopBits.Two)
            {
                DtrEnable = assertDtr
            };
        }

        public void Open() => _port.Open();

        public void Write(byte[] data, int timeoutMs)
        {
            _port.WriteTimeout = timeoutMs;
            _port.Write(data, 0, data.Length);
        }

        public void Pause(int ms) => Thread.Sleep(ms);

        public bool WaitForDrain(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (_port.BytesToWrite > 0)
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                Thread.Sleep(10);
            }
            return true;
        }

        public void DiscardInBuffer() => _port.DiscardInBuffer();

        public int ReadByte(int timeoutMs)
        {
            _port.ReadTimeout = timeoutMs;
            try { return _port.ReadByte(); }
            catch (TimeoutException) { return -1; }
        }

        public bool WaitForDsr(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (!_port.DsrHolding)
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                Thread.Sleep(PollMs);
            }
            return true;
        }

        public void Dispose() => _port.Dispose();
    }
}
