using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FluentAssertions;
using Kasir.Hardware;
using Kasir.Services;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    [TestFixture]
    public class PrinterTestPageTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 18, 10, 30, 0);

        [SetUp]
        public void SetUp() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        public static IEnumerable<int> Widths() => Enumerable.Range(ReceiptBuilder.MinWidth, ReceiptBuilder.MaxWidth - ReceiptBuilder.MinWidth + 1);

        [TestCaseSource(nameof(Widths))]
        public void Ruler_IsExactlyWidthCharacters_MarkedAtBothEdges(int width)
        {
            string ruler = PrinterTestPage.Ruler(width);

            ruler.Length.Should().Be(width);
            ruler[0].Should().Be('|');
            ruler[width - 1].Should().Be('|');
        }

        [Test]
        public void Ruler_CountsTensAsDigits()
        {
            PrinterTestPage.Ruler(40)[9].Should().Be('1');
            PrinterTestPage.Ruler(40)[19].Should().Be('2');
            PrinterTestPage.Ruler(40)[29].Should().Be('3');
            PrinterTestPage.Ruler(40)[4].Should().Be('+');
        }

        [TestCaseSource(nameof(Widths))]
        public void TestPage_EveryLineFitsTheWidth_BothFonts(int width)
        {
            foreach (var font in new[] { ReceiptFont.Small, ReceiptFont.Normal })
            {
                var settings = new PrinterSettings { Width = width, Font = font, StatusMethod = PrinterStatusMethod.DleEot };

                var lines = Decode(PrinterTestPage.Build(settings, "TOKO SINAR MAKMUR DENGAN NAMA YANG SANGAT PANJANG SEKALI", Now));

                lines.Should().OnlyContain(l => l.Length <= width);
                lines.Should().Contain(l => l.StartsWith("TOTAL"), "the sample receipt follows the rulers");
            }
        }

        // The owner has to see which font fits the paper, so the same ruler is printed in
        // both fonts, each under its own label, before anything else.
        [TestCaseSource(nameof(Widths))]
        public void TestPage_PrintsTheRulerInBothFonts_EachWithItsLabel(int width)
        {
            var lines = Decode(PrinterTestPage.Build(new PrinterSettings { Width = width }, "TOKO", Now));
            string ruler = PrinterTestPage.Ruler(width);

            int normal = lines.FindIndex(l => l.StartsWith("Font biasa"));
            int small = lines.FindIndex(l => l.StartsWith("Font kecil"));
            normal.Should().BeGreaterOrEqualTo(0);
            small.Should().BeGreaterThan(normal);
            lines[normal + 1].Should().Be(ruler);
            lines[small + 1].Should().Be(ruler);
            lines.Take(small + 2).Count(l => l == ruler).Should().Be(2);
        }

        // ESC ! n commands in the order they are sent: normal for the first ruler, small for
        // the second, then the font the owner chose for the rest of the page and the sample.
        private static List<byte> FontCommands(byte[] data)
        {
            var fonts = new List<byte>();
            for (int i = 0; i + 2 < data.Length; i++)
                if (data[i] == 0x1B && data[i + 1] == 0x21) fonts.Add(data[i + 2]);
            return fonts;
        }

        [Test]
        public void TestPage_SmallFontChosen_SelectsItForTheRestOfThePageAndTheSampleReceipt()
        {
            var data = PrinterTestPage.Build(new PrinterSettings { Width = 40, Font = ReceiptFont.Small }, "TOKO", Now);

            FontCommands(data).Should().Equal(new byte[] { 0, 1, 1, 1 });
            data.Take(2).Should().Equal(EscPosCommands.Init);
        }

        [Test]
        public void TestPage_NormalFontChosen_ReturnsToNormalAfterTheSmallRuler_AndTheSampleSendsNoFontCommand()
        {
            var data = PrinterTestPage.Build(new PrinterSettings { Width = 40, Font = ReceiptFont.Normal }, "TOKO", Now);

            FontCommands(data).Should().Equal(new byte[] { 0, 1, 0 });
        }

        // ── Long print (does a full-length receipt arrive in one piece?) ──

        [TestCaseSource(nameof(Widths))]
        public void LongPrint_IsAboutAHundredAndFiftyNumberedLines_EachExactlyTheWidth(int width)
        {
            var settings = new PrinterSettings { Width = width, Font = ReceiptFont.Small };

            var lines = Decode(PrinterTestPage.BuildLongPrint(settings));

            var numbered = lines.Where(l => l.Length > 3 && char.IsDigit(l[0])).ToList();
            numbered.Count.Should().BeInRange(140, 160);
            numbered.Should().OnlyContain(l => l.Length == width);
            numbered[0].Should().StartWith("001 ");
            numbered[numbered.Count - 1].Should().StartWith(numbered.Count.ToString("000") + " ");
            lines.Should().OnlyContain(l => l.Length <= width);
            lines.Should().Contain(l => l.StartsWith("SELESAI"), "the last line shows the whole print arrived");
        }

        [Test]
        public void LongPrint_SelectsTheChosenFont_AndEndsWithACut()
        {
            var small = PrinterTestPage.BuildLongPrint(new PrinterSettings { Width = 40, Font = ReceiptFont.Small });
            var normal = PrinterTestPage.BuildLongPrint(new PrinterSettings { Width = 40, Font = ReceiptFont.Normal });

            FontCommands(small).Should().Equal(new byte[] { 1 });
            FontCommands(normal).Should().BeEmpty();
            small.Skip(small.Length - 3).Should().Equal(EscPosCommands.PartialCut);
        }

        [Test]
        public void TestPage_NamesTheSettingsInUse()
        {
            var lines = Decode(PrinterTestPage.Build(new PrinterSettings
            {
                Width = 44, Font = ReceiptFont.Small, StopBits = 1, StatusMethod = PrinterStatusMethod.Dsr
            }, "TOKO", Now));

            lines.Should().Contain("Lebar 44 kolom, font kecil");
            lines.Should().Contain("Stop bit 1, status metode 2");
        }

        // ── Status text ───────────────────────────────────────────────

        private static PrinterStatusReading Reading(PrinterStatusMethod m, PrinterReadingKind k, string text = "x") =>
            new PrinterStatusReading(m, k, PrintFailure.None, false, text);

        [Test]
        public void StatusText_NotASerialPrinter_SaysStatusCannotBeRead()
        {
            StatusProbeText.Describe(null).Single().Should().Contain("bukan printer serial");
        }

        [Test]
        public void StatusText_PortProblem_IsNamedInPlainWords()
        {
            var result = new StatusProbeResult(PrintOutcome.Failed(PrintFailure.PortBusy, "denied"), null, null);

            StatusProbeText.Describe(result).Should().Contain(l => l.Contains("port printer sedang dipakai"));
        }

        [Test]
        public void StatusText_SaysWhichMethodAnswered()
        {
            var result = new StatusProbeResult(null,
                Reading(PrinterStatusMethod.DleEot, PrinterReadingKind.NoAnswer),
                Reading(PrinterStatusMethod.Dsr, PrinterReadingKind.Ready));

            var lines = StatusProbeText.Describe(result);

            lines[0].Should().Contain("Metode 1").And.Contain("TIDAK MENJAWAB");
            lines[1].Should().Contain("Metode 2").And.Contain("MENJAWAB, SIAP");
            lines[2].Should().Contain("Hanya metode 2");
        }

        [Test]
        public void StatusText_GarbageAndSilence_AreDistinguished()
        {
            var result = new StatusProbeResult(null,
                Reading(PrinterStatusMethod.DleEot, PrinterReadingKind.Garbage),
                Reading(PrinterStatusMethod.Dsr, PrinterReadingKind.NotReady));

            var lines = StatusProbeText.Describe(result);

            lines[0].Should().Contain("JAWABAN ANEH");
            lines[1].Should().Contain("TIDAK SIAP");
            lines[2].Should().Contain("Tidak ada metode");
        }

        [Test]
        public void StatusText_BothReady_AsksToTurnThePrinterOffAndRetest()
        {
            var result = new StatusProbeResult(null,
                Reading(PrinterStatusMethod.DleEot, PrinterReadingKind.Ready),
                Reading(PrinterStatusMethod.Dsr, PrinterReadingKind.Ready));

            StatusProbeText.Describe(result)[2].Should().Contain("Uji Metode").And.Contain("matikan printer");
        }

        [Test]
        public void StatusText_PartialAnswer_IsNamedAsIncomplete_NotAsReady()
        {
            var result = new StatusProbeResult(null,
                Reading(PrinterStatusMethod.DleEot, PrinterReadingKind.Partial),
                Reading(PrinterStatusMethod.Dsr, PrinterReadingKind.NoAnswer));

            var lines = StatusProbeText.Describe(result);

            lines[0].Should().Contain("MENJAWAB TIDAK LENGKAP");
            lines[2].Should().Contain("Tidak ada metode");
        }

        // ── Guided on/off check of a status method ────────────────────

        private static StatusProbeResult Probe(PrinterReadingKind dle, PrinterReadingKind dsr) =>
            new StatusProbeResult(null, Reading(PrinterStatusMethod.DleEot, dle), Reading(PrinterStatusMethod.Dsr, dsr));

        [TestCase(PrinterStatusMethod.DleEot)]
        [TestCase(PrinterStatusMethod.Dsr)]
        public void MethodCheck_ReadyWhenOn_AndNotReadyWhenOff_IsUsable(PrinterStatusMethod method)
        {
            var on = Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready);
            var off = Probe(PrinterReadingKind.NoAnswer, PrinterReadingKind.NotReady);

            var result = MethodCheck.Evaluate(method, on, off);

            result.Verdict.Should().Be(MethodVerdict.Usable);
            result.Text.Should().Contain("bisa dipilih");
        }

        [TestCase(PrinterStatusMethod.DleEot)]
        [TestCase(PrinterStatusMethod.Dsr)]
        public void MethodCheck_StillReadyWhenOff_MustNotBeSelected(PrinterStatusMethod method)
        {
            var on = Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready);
            var off = Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready);

            var result = MethodCheck.Evaluate(method, on, off);

            result.Verdict.Should().Be(MethodVerdict.StillReadyWhenOff);
            result.Text.Should().Contain("tetap bilang \"siap\" saat printer MATI")
                .And.Contain("tidak bisa memakai metode ini").And.Contain("JANGAN dipilih");
        }

        [Test]
        public void MethodCheck_NotReadyEvenWhenOn_IsNotUsable()
        {
            var on = Probe(PrinterReadingKind.NoAnswer, PrinterReadingKind.Ready);
            var off = Probe(PrinterReadingKind.NoAnswer, PrinterReadingKind.NoAnswer);

            var result = MethodCheck.Evaluate(PrinterStatusMethod.DleEot, on, off);

            result.Verdict.Should().Be(MethodVerdict.SilentWhenOn);
            result.Text.Should().Contain("saat printer NYALA");
        }

        [Test]
        public void MethodCheck_JudgesEachMethodByItsOwnReadings()
        {
            var on = Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready);
            var off = Probe(PrinterReadingKind.NoAnswer, PrinterReadingKind.Ready);

            MethodCheck.Evaluate(PrinterStatusMethod.DleEot, on, off).Verdict.Should().Be(MethodVerdict.Usable);
            MethodCheck.Evaluate(PrinterStatusMethod.Dsr, on, off).Verdict.Should().Be(MethodVerdict.StillReadyWhenOff);
        }

        [Test]
        public void MethodCheck_APortThatCouldNotBeOpened_IsUnclear_NotAVerdict()
        {
            var good = Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready);
            var broken = new StatusProbeResult(PrintOutcome.Failed(PrintFailure.PortMissing), null, null);

            MethodCheck.Evaluate(PrinterStatusMethod.Dsr, broken, good).Verdict.Should().Be(MethodVerdict.Unclear);
            MethodCheck.Evaluate(PrinterStatusMethod.Dsr, good, broken).Verdict.Should().Be(MethodVerdict.Unclear);
            MethodCheck.Evaluate(PrinterStatusMethod.Dsr, null, good).Verdict.Should().Be(MethodVerdict.Unclear);
        }

        [Test]
        public void MethodCheck_NoneIsNotSomethingToCheck()
        {
            var probe = Probe(PrinterReadingKind.Ready, PrinterReadingKind.Ready);

            MethodCheck.Evaluate(PrinterStatusMethod.None, probe, probe).Verdict.Should().Be(MethodVerdict.Unclear);
        }

        private static List<string> Decode(byte[] data)
        {
            var text = new List<byte>();
            for (int i = 0; i < data.Length; i++)
            {
                byte b = data[i];
                if (b == 0x1B) { i += data[i + 1] == 0x40 ? 1 : 2; continue; }
                if (b == 0x1D) { i += 2; continue; }
                text.Add(b);
            }
            var lines = Encoding.GetEncoding(437).GetString(text.ToArray()).Split('\n').ToList();
            while (lines.Count > 0 && lines[lines.Count - 1].Length == 0) lines.RemoveAt(lines.Count - 1);
            return lines;
        }
    }
}
