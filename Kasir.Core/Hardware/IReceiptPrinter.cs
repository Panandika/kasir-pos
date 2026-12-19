namespace Kasir.Hardware
{
    public interface IReceiptPrinter
    {
        bool Print(byte[] escPosData);
        PrintOutcome PrintWithOutcome(byte[] escPosData);
        bool IsAvailable();
        string LastError { get; }
    }
}
