namespace Kasir.Hardware
{
    public enum PrinterReadingKind
    {
        NoAnswer,   // nothing came back in time
        Garbage,    // a byte came back but it is not a status byte
        Partial,    // the main status came back but a later question got no valid answer
        Ready,      // the printer answered: on-line, cover closed, paper present
        NotReady    // the printer answered with a problem (see Problem)
    }

    // What one read-back method found. Text is plain Indonesian for the test screen.
    public sealed record PrinterStatusReading(
        PrinterStatusMethod Method, PrinterReadingKind Kind, PrintFailure Problem, bool PaperNearEnd, string Text);

    // The test screen's "test status": each method run once on one open port. PortProblem is
    // set (and both readings are null) when the port could not be opened.
    public sealed record StatusProbeResult(PrintOutcome PortProblem, PrinterStatusReading DleEot, PrinterStatusReading Dsr);

    // Implemented by printers that can send data and then ask the printer how it went.
    public interface IConfirmingPrinter
    {
        PrintOutcome SendAndConfirm(byte[] data);

        // Writes the data and nothing else (no status read), but says how that went.
        PrintOutcome SendOnly(byte[] data);

        StatusProbeResult Probe();
    }
}
