using System.Text;

namespace Kasir.Hardware
{
    public static class EscPosCommands
    {
        static EscPosCommands()
        {
            // Register CodePages provider so Encoding.GetEncoding(437) works on .NET Core/.NET 5+
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public static readonly byte[] Init        = { 0x1B, 0x40 };                        // ESC @
        public static readonly byte[] NormalFont  = { 0x1B, 0x21, 0x00 };                  // ESC ! 0 (print mode: normal font, bold off)
        public static readonly byte[] SmallFont   = { 0x1B, 0x21, 0x01 };                  // ESC ! 1 (print mode: small font, bold off)
        public static readonly byte[] CenterAlign = { 0x1B, 0x61, 0x01 };                  // ESC a 1
        public static readonly byte[] LeftAlign   = { 0x1B, 0x61, 0x00 };                  // ESC a 0
        public static readonly byte[] BoldOn      = { 0x1B, 0x45, 0x01 };                  // ESC E 1
        public static readonly byte[] BoldOff     = { 0x1B, 0x45, 0x00 };                  // ESC E 0
        public static readonly byte[] PartialCut  = { 0x1D, 0x56, 0x01 };                  // GS V 1
        public static readonly byte[] FullCut     = { 0x1D, 0x56, 0x00 };                  // GS V 0
        public static readonly byte[] KickDrawerPin0 = { 0x1B, 0x70, 0x00, 0x19, 0xFA };   // ESC p 0 25 250
        public static readonly byte[] KickDrawerPin1 = { 0x1B, 0x70, 0x01, 0x19, 0xFA };   // ESC p 1 25 250
        public static readonly byte[] LineFeed    = { 0x0A };                               // LF

        public static byte[] Text(string text)
        {
            return Encoding.GetEncoding(437).GetBytes(text);
        }

        // The text as the printer will receive it, one character per byte: a character the
        // code page cannot print (including an emoji, which is two chars in .NET) becomes a
        // single '?'. So does anything that would reach the printer as a control byte (below
        // 0x20 or 0x7F): real control characters, tabs and newlines, and the symbols the
        // encoder "best fits" onto control codes (an arrow becomes ESC, another GS). A name
        // from the website can therefore never act as a printer command. Lengths measured on
        // the result are the lengths on paper.
        public static string ToPrintable(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append('?');
                    i++;
                }
                else if (char.IsSurrogate(c))
                {
                    sb.Append('?');
                }
                else
                {
                    // The encoder substitutes '?' for what it cannot encode: only a real '?' may stay one.
                    byte[] sent = Text(c.ToString());
                    bool control = sent.Length == 1 && (sent[0] < 0x20 || sent[0] == 0x7F);
                    sb.Append(sent.Length == 1 && !control && (sent[0] != (byte)'?' || c == '?') ? c : '?');
                }
            }
            return sb.ToString();
        }
    }
}
