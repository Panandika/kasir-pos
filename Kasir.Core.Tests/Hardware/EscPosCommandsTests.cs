using System.Linq;
using System.Text;
using FluentAssertions;
using NUnit.Framework;
using Kasir.Hardware;

namespace Kasir.Tests.Hardware
{
    [TestFixture]
    public class EscPosCommandsTests
    {
        [Test]
        public void NormalFont_IsEscExclamationZero_AndSmallFontIsEscExclamationOne()
        {
            EscPosCommands.NormalFont.Should().Equal(0x1B, 0x21, 0x00);
            EscPosCommands.SmallFont.Should().Equal(0x1B, 0x21, 0x01);
        }

        [Test]
        public void ToPrintable_KeepsPlainTextAndLettersTheCodePageHas()
        {
            EscPosCommands.ToPrintable("TOKO 123 Caf\u00e9 \u00d1").Should().Be("TOKO 123 Caf\u00e9 \u00d1");
            EscPosCommands.ToPrintable("").Should().Be("");
            EscPosCommands.ToPrintable(null).Should().Be("");
        }

        [Test]
        public void ToPrintable_CharactersTheCodePageLacks_BecomeOneQuestionMarkEach()
        {
            EscPosCommands.ToPrintable("\u65e5\u672c").Should().Be("??");
            EscPosCommands.ToPrintable("a\u20acb").Should().Be("a?b");
        }

        [Test]
        public void ToPrintable_SurrogatePairIsOneQuestionMark_LoneSurrogateToo()
        {
            EscPosCommands.ToPrintable("A\uD83D\uDE00B").Should().Be("A?B");
            EscPosCommands.ToPrintable("A\uD83DB").Should().Be("A?B");
            EscPosCommands.ToPrintable("A\uDE00B").Should().Be("A?B");
        }

        [Test]
        public void ToPrintable_LengthEqualsTheNumberOfBytesSent()
        {
            string text = "Teh \uD83C\uDF75 \u65e5\u672c Caf\u00e9 \u2122 \u00d1 \uD83D";

            string printable = EscPosCommands.ToPrintable(text);

            EscPosCommands.Text(printable).Length.Should().Be(printable.Length);
        }

        // The code page encoder maps some symbols onto control codes ("best fit"): the arrow
        // left becomes ESC, the left-right arrow GS, and so on. Sent as text, they would be
        // taken by the printer as commands. Whatever the text is, no control byte may result.
        [TestCase("\u2190", "ESC")]
        [TestCase("\u2194", "GS")]
        [TestCase("\u25BA", "DLE")]
        [TestCase("\u25D9", "LF")]
        [TestCase("\u266A", "CR")]
        [TestCase("\u25CB", "TAB")]
        [TestCase("\u263A", "SOH")]
        public void ToPrintable_SymbolsTheEncoderMapsOntoControlCodes_BecomeAQuestionMark(string symbol, string code)
        {
            EscPosCommands.Text(symbol).Should().HaveCount(1).And.Subject.Single().Should().BeLessThan(0x20,
                code + " is what the encoder really sends for this symbol");

            EscPosCommands.ToPrintable("A" + symbol + "B").Should().Be("A?B");
        }

        [Test]
        public void ToPrintable_RealControlCharacters_TabsAndNewlines_BecomeAQuestionMark()
        {
            EscPosCommands.ToPrintable("A\nB\tC\u001BD\u001DE\u0000F\u007FG").Should().Be("A?B?C?D?E?F?G");
        }

        // The encoder turns a combining acute into a plain apostrophe byte: still one byte per
        // character, and not a control code.
        [Test]
        public void ToPrintable_ACombiningMark_IsOnePrintableByte_NeverAControlCode()
        {
            string printable = EscPosCommands.ToPrintable("e\u0301x");

            printable.Length.Should().Be(3);
            EscPosCommands.Text(printable).Should().HaveCount(3).And.OnlyContain(b => b >= 0x20 && b != 0x7F);
            printable[0].Should().Be('e');
            printable[2].Should().Be('x');
        }

        [Test]
        public void ToPrintable_NoCharacterAtAll_CanReachThePrinterAsAControlByte()
        {
            for (int code = 0; code <= 0xFFFF; code++)
            {
                string printable = EscPosCommands.ToPrintable(((char)code).ToString());
                byte[] sent = EscPosCommands.Text(printable);

                sent.Length.Should().Be(printable.Length, "one byte per character (U+" + code.ToString("X4") + ")");
                sent.Should().OnlyContain(b => b >= 0x20 && b != 0x7F, "U+" + code.ToString("X4") + " must not become a control byte");
            }
        }

        [Test]
        public void ToPrintable_QuestionMarkStaysAQuestionMark()
        {
            EscPosCommands.ToPrintable("Apa?").Should().Be("Apa?");
        }
    }
}
