namespace Kasir.Hardware
{
    // Print font of a receipt. Small = ESC ! 1 sent once after ESC @ (more characters per
    // line on the same paper); Normal = the printer's power-on font, nothing sent.
    public enum ReceiptFont
    {
        Small,
        Normal
    }
}
