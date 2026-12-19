using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Kasir.Hardware;

namespace Kasir.Tests.TestHelpers.Fakes
{
    // A printer port with no printer behind it. Every way the real one fails or stays silent
    // is a property: no answer, garbage answer, off-line bit, paper-out bit, write timeout,
    // port missing, port busy.
    public sealed class FakeSerialPortLink : ISerialPortLink
    {
        // Reply byte per DLE EOT request (n = 1, 2, 4). A request with no entry gets no answer.
        public Dictionary<int, int> Replies { get; } = new Dictionary<int, int>();
        public bool DsrHigh { get; set; }
        public Exception OpenException { get; set; }
        public Exception WriteException { get; set; }
        public bool DrainTimesOut { get; set; }

        // Thrown when the port is closed (a driver that fails on Close).
        public Exception DisposeException { get; set; }

        // Thrown by any status read (an error the status code does not expect).
        public Exception ReadException { get; set; }

        public int OpenCalls { get; private set; }
        public bool Disposed { get; private set; }
        public List<byte[]> Written { get; } = new List<byte[]>();
        public List<int> ReadTimeouts { get; } = new List<int>();
        public List<int> DsrWaits { get; } = new List<int>();
        public List<int> WriteTimeouts { get; } = new List<int>();
        public List<int> Pauses { get; } = new List<int>();

        // What happened, in order: "write", "write-status", "pause", "discard", "read", "drain".
        public List<string> Events { get; } = new List<string>();

        // Bytes that arrive on the line while the till waits (an echo of the data just sent).
        public List<int> EchoOnPause { get; } = new List<int>();

        // When set, DsrHigh reads throw this (a port that cannot report the line).
        public Exception DsrException { get; set; }

        private readonly Queue<int> _incoming = new Queue<int>();

        // Status byte patterns (see EscPosStatus): fixed bits 0x12 + the flag bits.
        public const int Online = 0x12;
        public const int Offline = 0x1A;                 // bit 3
        public const int CauseClear = 0x12;              // cover closed, no paper-end stop
        public const int CauseCoverOpen = 0x16;          // bit 2
        public const int CausePaperEnd = 0x32;           // bit 5
        public const int CauseError = 0x52;              // bit 6 (an error occurred)
        public const int PaperPresent = 0x12;
        public const int PaperNearEnd = 0x1E;            // bits 2-3
        public const int PaperEnd = 0x72;                // bits 5-6

        public static FakeSerialPortLink HealthyPrinter() => new FakeSerialPortLink
        {
            DsrHigh = true,
            Replies = { { 1, Online }, { 2, CauseClear }, { 4, PaperPresent } }
        };

        public void Open()
        {
            OpenCalls++;
            if (OpenException != null) throw OpenException;
        }

        public void Write(byte[] data, int timeoutMs)
        {
            bool status = data.Length == 3 && data[0] == 0x10 && data[1] == 0x04;
            Events.Add(status ? "write-status" : "write");
            WriteTimeouts.Add(timeoutMs);
            if (WriteException != null) throw WriteException;
            Written.Add(data);
            if (status && Replies.TryGetValue(data[2], out int reply))
                _incoming.Enqueue(reply);
        }

        public void Pause(int ms)
        {
            Events.Add("pause");
            Pauses.Add(ms);
            foreach (int b in EchoOnPause) _incoming.Enqueue(b);
        }

        public bool WaitForDrain(int timeoutMs)
        {
            Events.Add("drain");
            return !DrainTimesOut;
        }

        public void DiscardInBuffer()
        {
            Events.Add("discard");
            _incoming.Clear();
        }

        public int ReadByte(int timeoutMs)
        {
            Events.Add("read");
            ReadTimeouts.Add(timeoutMs);
            if (ReadException != null) throw ReadException;
            return _incoming.Count > 0 ? _incoming.Dequeue() : -1;
        }

        public bool WaitForDsr(int timeoutMs)
        {
            DsrWaits.Add(timeoutMs);
            if (DsrException != null) throw DsrException;
            return DsrHigh;
        }

        public void Dispose()
        {
            Disposed = true;
            if (DisposeException != null) throw DisposeException;
        }

        // Everything written that is not a status request: the print data.
        public byte[] PrintData => Written.Where(w => !(w.Length == 3 && w[0] == 0x10 && w[1] == 0x04))
            .SelectMany(w => w).ToArray();

        // Status request numbers in the order they were sent.
        public List<int> StatusRequests => Written.Where(w => w.Length == 3 && w[0] == 0x10 && w[1] == 0x04)
            .Select(w => (int)w[2]).ToList();
    }

    public sealed class FakeSerialPortLinkFactory : ISerialPortLinkFactory
    {
        public FakeSerialPortLink Link { get; set; } = FakeSerialPortLink.HealthyPrinter();
        public bool PortIsListed { get; set; } = true;

        public int Created { get; private set; }
        public string Port { get; private set; }
        public int Baud { get; private set; }
        public int StopBits { get; private set; }
        public bool AssertDtr { get; private set; }

        public bool PortExists(string port) => PortIsListed;

        public ISerialPortLink Create(string port, int baud, int stopBits, bool assertDtr)
        {
            Created++;
            Port = port;
            Baud = baud;
            StopBits = stopBits;
            AssertDtr = assertDtr;
            return Link;
        }

        public static Exception PortMissingException() => new FileNotFoundException("The port 'COM9' does not exist.");
        public static Exception PortBusyException() => new UnauthorizedAccessException("Access to the port 'COM1' is denied.");
    }
}
