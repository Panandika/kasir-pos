using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Hardware;
using Kasir.Models;
using Kasir.Services;

namespace Kasir.Tests.Services
{
    [TestFixture]
    public class ReceiptBuilderTests
    {
        private static readonly DateTime SaleTime = new DateTime(2026, 12, 13, 14, 5, 0);

        private ReceiptBuilder _builder;

        [SetUp]
        public void SetUp()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _builder = new ReceiptBuilder();
        }

        // ── Layout: whole receipts, line for line ──────────────────────

        [Test]
        public void PlainSale_Width32_MatchesLayout()
        {
            var lines = Print(CreateTestSale(), CreateTestItems(), "TOKO YONICO", "ADM", width: 32);

            lines.Should().Equal(
                "TOKO YONICO",
                "================================",
                "MINYAK GORENG 2L          32.000",
                "  P001",
                "SABUN CUCI 800G           15.500",
                "  P002",
                "================================",
                "TOTAL                     47.500",
                "TUNAI                     50.000",
                "KEMBALI                    2.500",
                "--------------------------------",
                "TTL.ITEM#2             TTL.QTY#2",
                "KLR-01-2604-0001             ADM",
                "04/04/2026                 14:05",
                "TERIMA KASIH ATAS KUNJUNGAN ANDA");
        }

        [Test]
        public void FullSample_Width40_MatchesMock()
        {
            var lines = Print(CreateSampleSale(), CreateSampleItems(), "TOKO SINAR MAKMUR", null, width: 40,
                address: "JL PULAU BATAM NO.26", tagline: "ALAT LISTRIK & KEBUTUHAN SEHARI-HARI");

            TestContext.Out.WriteLine("---- width 40 ----");
            foreach (var l in lines) TestContext.Out.WriteLine("|" + l + "|");

            lines.Should().Equal(
                "TOKO SINAR MAKMUR",
                "JL PULAU BATAM NO.26",
                "ALAT LISTRIK & KEBUTUHAN SEHARI-HARI",
                "========================================",
                "PORSTEX 500 BL BIRU               17.000",
                "  8886030322907",
                "BAYGON AE FLOWER 600ML            29.800",
                "  8998899000169               2 x 14.900",
                "AQUA GALON                        22.000",
                "  44",
                "  Disc:                           -2.000",
                "========================================",
                "SUBTOTAL                          68.800",
                "DISC                              -2.000",
                "TOTAL                             66.800",
                "TUNAI                            100.000",
                "KEMBALI                           33.200",
                "----------------------------------------",
                "Stiker: 6   Member: M0012",
                "----------------------------------------",
                "TTL.ITEM#3                     TTL.QTY#4",
                "KLR-01-2612-0001     13/12/2026 14:05 ZZ",
                "TERIMA KASIH ATAS KUNJUNGAN ANDA");
        }

        [Test]
        public void FullSample_Width32_MatchesLayout()
        {
            var lines = Print(CreateSampleSale(), CreateSampleItems(), "TOKO SINAR MAKMUR", null, width: 32,
                address: "JL PULAU BATAM NO.26", tagline: "ALAT LISTRIK & KEBUTUHAN SEHARI-HARI");

            TestContext.Out.WriteLine("---- width 32 ----");
            foreach (var l in lines) TestContext.Out.WriteLine("|" + l + "|");

            lines.Should().Equal(
                "TOKO SINAR MAKMUR",
                "JL PULAU BATAM NO.26",
                "ALAT LISTRIK & KEBUTUHAN",
                "SEHARI-HARI",
                "================================",
                "PORSTEX 500 BL BIRU       17.000",
                "  8886030322907",
                "BAYGON AE FLOWER 600ML    29.800",
                "  8998899000169       2 x 14.900",
                "AQUA GALON                22.000",
                "  44",
                "  Disc:                   -2.000",
                "================================",
                "SUBTOTAL                  68.800",
                "DISC                      -2.000",
                "TOTAL                     66.800",
                "TUNAI                    100.000",
                "KEMBALI                   33.200",
                "--------------------------------",
                "Stiker: 6   Member: M0012",
                "--------------------------------",
                "TTL.ITEM#3             TTL.QTY#4",
                "KLR-01-2612-0001              ZZ",
                "13/12/2026                 14:05",
                "TERIMA KASIH ATAS KUNJUNGAN ANDA");
        }

        // ── Width safety ──────────────────────────────────────────────

        [TestCase(32)]
        [TestCase(40)]
        [TestCase(48)]
        public void NoLineLongerThanWidth_ForLongAndLargeInput(int width)
        {
            var sale = CreateSampleSale();
            sale.JournalNo = "KLR-01-2612-000000000000000000001234567890";
            sale.Cashier = "A-VERY-LONG-CASHIER-NAME-THAT-NEVER-ENDS";
            sale.MemberCode = "MEMBER-CODE-THAT-IS-FAR-TOO-LONG-FOR-PAPER";
            sale.PointValue = 999999999;
            sale.GrossAmount = long.MaxValue;
            sale.TotalDisc = long.MaxValue;
            sale.TotalValue = long.MaxValue;
            sale.CashAmount = long.MaxValue;
            sale.NonCash = long.MaxValue;
            sale.VoucherAmount = long.MaxValue;
            sale.ChangeAmount = long.MaxValue;
            var items = new List<SaleItem>
            {
                new SaleItem
                {
                    ProductCode = "CODE-1234567890123456789012345678901234567890",
                    ProductName = "A PRODUCT NAME THAT IS MUCH LONGER THAN ANY RECEIPT LINE COULD EVER HOLD",
                    Quantity = int.MaxValue,
                    UnitPrice = long.MaxValue,
                    Value = long.MaxValue / 2,
                    DiscValue = long.MaxValue / 2
                },
                new SaleItem
                {
                    ProductCode = "X",
                    ProductName = "NAME\nWITH\tCONTROL\rCHARS",
                    Quantity = -3,
                    UnitPrice = 999999999999,
                    Value = -2999999999997
                }
            };

            var lines = Print(sale, items, "A STORE NAME THAT IS LONGER THAN FORTY EIGHT CHARACTERS IN TOTAL",
                "ADMIN-ALIAS-THAT-IS-LONG", width,
                address: "JALAN PANJANG SEKALI NOMOR SERATUS DUA PULUH TIGA KELURAHAN",
                tagline: "SUPERCALIFRAGILISTICEXPIALIDOCIOUSWORDWITHOUTSPACESATALL");

            lines.Should().OnlyContain(l => l.Length <= width);
            // Names are cut to make room for the amount (22 digits here), never wrapped;
            // control characters become spaces instead of breaking the line.
            lines.Should().Contain(l => l.StartsWith("A PRODUCT"));
            lines.Should().Contain(l => l.StartsWith("NAME WITH"));
            lines.Should().NotContain(l => l == "WITH" || l.StartsWith("CONTROL") || l.StartsWith("CHARS"));
        }

        [Test]
        public void Width_IsClampedByBuilder()
        {
            var narrow = Print(CreateTestSale(), CreateTestItems(), "TOKO", "ADM", width: 10);
            narrow.Should().Contain(new string('=', 32));

            var wide = Print(CreateTestSale(), CreateTestItems(), "TOKO", "ADM", width: 200);
            wide.Should().Contain(new string('=', 48));
            wide.Should().OnlyContain(l => l.Length <= 48);
        }

        [TestCase(null, 40)]
        [TestCase("", 40)]
        [TestCase("abc", 40)]
        [TestCase("40.5", 40)]
        [TestCase("0", 40)]
        [TestCase("-40", 40)]
        [TestCase("40", 40)]
        [TestCase(" 40 ", 40)]
        [TestCase("32", 32)]
        [TestCase("48", 48)]
        [TestCase("20", 32)]
        [TestCase("100", 48)]
        public void ResolveWidth_FallsBackAndClamps(string configValue, int expected)
        {
            ReceiptBuilder.ResolveWidth(configValue).Should().Be(expected);
        }

        // ── Item block ────────────────────────────────────────────────

        [Test]
        public void QtyOneItem_HasNoQtyTimesPricePart()
        {
            var lines = Print(CreateTestSale(), CreateTestItems(), "TOKO", "ADM", width: 32);

            lines.Should().NotContain(l => l.Contains(" x "));
            lines.Should().Contain("  P001");
        }

        [Test]
        public void QtyAboveOne_ShowsQtyTimesUnitPriceOnCodeLine()
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P001", ProductName = "MINYAK GORENG", Quantity = 3, UnitPrice = 3200000, Value = 9600000 }
            };

            var lines = Print(CreateTestSale(), items, "TOKO", "ADM", width: 32);

            lines.Should().Contain("MINYAK GORENG             96.000");
            lines.Should().Contain("  P001                3 x 32.000");
            lines.Should().Contain("TTL.ITEM#1             TTL.QTY#3");
        }

        [Test]
        public void MissingName_FallsBackToCode()
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "8886030322907", ProductName = null, Quantity = 1, UnitPrice = 1700000, Value = 1700000 }
            };

            var lines = Print(CreateTestSale(), items, "TOKO", "ADM", width: 32);

            lines.Should().Contain("8886030322907             17.000");
        }

        [Test]
        public void NegativeQuantityLine_PrintsWithoutCrash()
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "44", ProductName = "AQUA GALON", Quantity = 1, UnitPrice = 2200000, Value = 2200000 },
                new SaleItem { ProductCode = "44", ProductName = "AQUA GALON", Quantity = -1, UnitPrice = 2200000, Value = -2200000 }
            };

            var lines = Print(CreateTestSale(), items, "TOKO", "ADM", width: 32);

            lines.Should().Contain("AQUA GALON               -22.000");
            lines.Should().Contain("  44                 -1 x 22.000");
            lines.Should().Contain("TTL.ITEM#2             TTL.QTY#0");
            lines.Should().OnlyContain(l => l.Length <= 32);
        }

        // ── Totals / payment / loyalty ────────────────────────────────

        [Test]
        public void VoucherAndCard_LinesPresent()
        {
            var sale = CreateTestSale();
            sale.CashAmount = 0;
            sale.ChangeAmount = 0;
            sale.NonCash = 2750000;
            sale.VoucherAmount = 2000000;

            var lines = Print(sale, CreateTestItems(), "TOKO", "ADM", width: 32);

            lines.Should().Contain("KARTU                     27.500");
            lines.Should().Contain("VOUCHER                   20.000");
            lines.Should().NotContain(l => l.StartsWith("TUNAI") || l.StartsWith("KEMBALI"));
        }

        [Test]
        public void NoDiscount_OmitsSubtotalAndDisc()
        {
            var lines = Print(CreateTestSale(), CreateTestItems(), "TOKO", "ADM", width: 32);

            lines.Should().NotContain(l => l.StartsWith("SUBTOTAL") || l.StartsWith("DISC") || l.Contains("Disc:"));
        }

        [Test]
        public void Total_IsPrintedInBold()
        {
            byte[] receipt = _builder.BuildSaleReceipt(CreateTestSale(), CreateTestItems(), "TOKO", "ADM", SaleTime, 32);

            byte[] boldTotal = EscPosCommands.BoldOn.Concat(EscPosCommands.Text("TOTAL ")).ToArray();
            IndexOf(receipt, boldTotal).Should().BeGreaterThan(0);
        }

        [Test]
        public void Loyalty_PrintedOnlyForMemberWithStickers()
        {
            var sale = CreateTestSale();
            Print(sale, CreateTestItems(), "TOKO", "ADM", 32).Should().NotContain(l => l.StartsWith("Stiker"));

            sale.MemberCode = "MBR001";
            sale.PointValue = 0;
            Print(sale, CreateTestItems(), "TOKO", "ADM", 32).Should().NotContain(l => l.StartsWith("Stiker"));

            sale.PointValue = 5;
            var lines = Print(sale, CreateTestItems(), "TOKO", "ADM", 32);
            lines.Should().Contain("Stiker: 5   Member: MBR001");
            lines.Count(l => l == new string('-', 32)).Should().Be(2);
        }

        // ── Header / id / footer ──────────────────────────────────────

        [Test]
        public void MissingAddressAndTagline_HeaderIsStoreNameOnly()
        {
            var lines = Print(CreateTestSale(), CreateTestItems(), "TOKO YONICO", "ADM", width: 32, address: "", tagline: null);

            lines.Take(2).Should().Equal("TOKO YONICO", new string('=', 32));
        }

        [Test]
        public void Header_IsCenteredAndStoreNameBold()
        {
            byte[] receipt = _builder.BuildSaleReceipt(CreateTestSale(), CreateTestItems(), "TOKO", "ADM", SaleTime, 32,
                font: ReceiptFont.Normal);

            byte[] start = EscPosCommands.Init
                .Concat(EscPosCommands.CenterAlign)
                .Concat(EscPosCommands.BoldOn)
                .Concat(EscPosCommands.Text("TOKO\n"))
                .Concat(EscPosCommands.BoldOff)
                .ToArray();
            receipt.Take(start.Length).Should().Equal(start);
        }

        [Test]
        public void IdBlock_UsesCashierAliasWhenGiven_ElseSaleCashier()
        {
            Print(CreateTestSale(), CreateTestItems(), "TOKO", "BUDI", 32)
                .Should().Contain("KLR-01-2604-0001            BUDI");
            Print(CreateTestSale(), CreateTestItems(), "TOKO", null, 32)
                .Should().Contain("KLR-01-2604-0001             ADM");
        }

        [Test]
        public void EndsWithFeedAndPartialCut()
        {
            byte[] receipt = _builder.BuildSaleReceipt(CreateTestSale(), CreateTestItems(), "TOKO", "ADM", SaleTime, 32);

            byte[] tail = EscPosCommands.Text("TERIMA KASIH ATAS KUNJUNGAN ANDA\n")
                .Concat(EscPosCommands.LeftAlign)
                .Concat(EscPosCommands.Text("\n\n\n"))
                .Concat(EscPosCommands.PartialCut)
                .ToArray();
            receipt.Skip(receipt.Length - tail.Length).Should().Equal(tail);
        }

        [Test]
        public void NormalFont_UsesNoFontOrCharacterSizeCommands()
        {
            byte[] receipt = _builder.BuildSaleReceipt(CreateSampleSale(), CreateSampleItems(), "TOKO", "ADM", SaleTime, 40,
                font: ReceiptFont.Normal);

            // ESC ! (print mode), ESC M (font), GS ! (character size) are not sent in the normal font.
            IndexOf(receipt, new byte[] { 0x1B, 0x21 }).Should().Be(-1);
            IndexOf(receipt, new byte[] { 0x1B, 0x4D }).Should().Be(-1);
            IndexOf(receipt, new byte[] { 0x1D, 0x21 }).Should().Be(-1);
        }

        // ── Helpers ───────────────────────────────────────────────────

        // ── Text the printer cannot print ──────────────────────────────

        private static readonly string[] AwkwardNames =
        {
            "Kopi Susu \u00e9 \u00f1 \u00fc",
            "Teh \uD83C\uDF75 Hijau \uD83C\uDF75\uD83C\uDF75",
            "\u65e5\u672c\u8a9e\u306e\u5546\u54c1\u540d BESAR",
            "Roti \u2122 \u20ac \u2013 \u201cmanis\u201d",
            "\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00"
        };

        // The line is measured the way it is sent: one printed position per character the
        // printer receives, so the amount lands exactly on the right edge.
        [Test]
        public void NamesWithUnprintableCharacters_StillFillTheLineExactly_AtEveryWidth(
            [Values(32, 40, 48)] int width, [ValueSource(nameof(AwkwardNames))] string name)
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", ProductName = name, Quantity = 1, UnitPrice = 1500000, Value = 1500000 }
            };

            var lines = Print(CreateTestSale(), items, "TOKO", "ADM", width);

            lines.Should().OnlyContain(l => l.Length <= width);
            int firstRule = lines.FindIndex(l => l.StartsWith("===="));
            string itemLine = lines[firstRule + 1];
            itemLine.Length.Should().Be(width, "name + spaces + amount must reach the right edge");
            itemLine.TrimEnd().Should().Be(itemLine, "the amount, not a space, is at the edge");
        }

        [Test]
        public void SurrogatePair_IsOneCharacterSent_SoNeighboursStayInPlace()
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", ProductName = "AB\uD83D\uDE00CD", Quantity = 1, UnitPrice = 100000, Value = 100000 }
            };

            var lines = Print(CreateTestSale(), items, "TOKO", "ADM", 40);

            lines.Should().Contain(l => l.StartsWith("AB?CD "));
        }

        [Test]
        public void LoneSurrogate_BecomesAQuestionMark_AndDoesNotThrow()
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", ProductName = "A\uD83DB", Quantity = 1, UnitPrice = 100000, Value = 100000 }
            };

            List<string> lines = null;
            Action act = () => lines = Print(CreateTestSale(), items, "TOKO", "ADM", 40);

            act.Should().NotThrow();
            lines.Should().Contain(l => l.StartsWith("A?B "));
        }

        // Symbols the code page encoder turns into control codes (ESC, GS, DLE, LF, CR ...), real
        // control characters and a combining mark, in every text field of the receipt.
        private const string HostileText =
            "A\u2190B\u2194C\u25BAD\u25D9E\u266AF\u25CBG\u263AH\n\tI\u001BJ\u001DK e\u0301 L";

        private static int[] ControlByteCounts(byte[] bytes)
        {
            var counts = new int[0x21];
            foreach (byte b in bytes)
            {
                if (b < 0x20) counts[b]++;
                else if (b == 0x7F) counts[0x20]++;
            }
            return counts;
        }

        // Same layout, harmless letters: the receipt must contain exactly the same control
        // bytes (the builder's own commands and line feeds), no more.
        [TestCase(32)]
        [TestCase(40)]
        [TestCase(48)]
        public void HostileText_AddsNoControlByteToTheReceipt_AtEveryWidth(int width)
        {
            string harmless = new string('X', HostileText.Length);
            var hostileItems = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", ProductName = HostileText, Quantity = 1, UnitPrice = 100000, Value = 100000 }
            };
            var harmlessItems = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", ProductName = harmless, Quantity = 1, UnitPrice = 100000, Value = 100000 }
            };
            var hostileSale = CreateTestSale();
            hostileSale.MemberCode = HostileText;
            var harmlessSale = CreateTestSale();
            harmlessSale.MemberCode = harmless;

            byte[] hostile = _builder.BuildSaleReceipt(hostileSale, hostileItems, HostileText, HostileText, SaleTime, width,
                HostileText, HostileText);
            byte[] plain = _builder.BuildSaleReceipt(harmlessSale, harmlessItems, harmless, harmless, SaleTime, width,
                harmless, harmless);

            ControlByteCounts(hostile).Should().Equal(ControlByteCounts(plain),
                "text can never add an ESC, GS, DLE, CR, TAB or extra line feed to what the printer receives");
        }

        [TestCase(32)]
        [TestCase(40)]
        [TestCase(48)]
        public void HostileProductName_PrintsAsQuestionMarks_AndKeepsTheLineExact(int width)
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", ProductName = "A\u2190B\u2194C\u25BAD\u25D9E\u266AF", Quantity = 1, UnitPrice = 100000, Value = 100000 }
            };

            var lines = Print(CreateTestSale(), items, "TOKO", "ADM", width);

            int firstRule = lines.FindIndex(l => l.StartsWith("===="));
            lines[firstRule + 1].Should().StartWith("A?B?C?D?E?F ");
            lines[firstRule + 1].Length.Should().Be(width);
        }

        [Test]
        public void LettersThePrinterHas_AreKept()
        {
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", ProductName = "Caf\u00e9 \u00d1and\u00fa", Quantity = 1, UnitPrice = 100000, Value = 100000 }
            };

            Print(CreateTestSale(), items, "TOKO", "ADM", 40)
                .Should().Contain(l => l.StartsWith("Caf\u00e9 \u00d1and\u00fa "));
        }

        [TestCase(32)]
        [TestCase(40)]
        [TestCase(48)]
        public void HeaderAndMemberText_WithEmojiAndForeignLetters_NeverExceedsTheWidth(int width)
        {
            var sale = CreateSampleSale();
            sale.MemberCode = "\uD83D\uDE00\uD83D\uDE00\u65e5\u672c\u8a9e-MEMBER-CODE-LONG";
            sale.PointValue = 12;

            var lines = Print(sale, CreateSampleItems(), "TOKO \uD83C\uDF75 BERKAH \u65e5\u672c\u8a9e SENTOSA JAYA ABADI",
                "\uD83D\uDE00ADM", width,
                address: "JL. \uD83C\uDF75\uD83C\uDF75\uD83C\uDF75 MERDEKA NO. 1 \u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9\u00e9",
                tagline: "\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e\u65e5\u672c\u8a9e");

            lines.Should().OnlyContain(l => l.Length <= width);
        }

        [Test]
        public void ASaleWithNoItems_PrintsWithoutThrowing()
        {
            Action empty = () => _builder.BuildSaleReceipt(CreateTestSale(), new List<SaleItem>(), "TOKO", "ADM", SaleTime, 40, null, null);
            Action missing = () => _builder.BuildSaleReceipt(CreateTestSale(), null, "TOKO", "ADM", SaleTime, 40, null, null);
            Action reprint = () => _builder.BuildReprintReceipt(CreateTestSale(), new List<SaleItem>(), "TOKO", "ADM", 40, null, null);

            empty.Should().NotThrow();
            missing.Should().NotThrow();
            reprint.Should().NotThrow();
            _builder.BuildSaleReceipt(CreateTestSale(), new List<SaleItem>(), "TOKO", "ADM", SaleTime, 40, null, null)
                .Length.Should().BeGreaterThan(20);
        }

        private List<string> Print(Sale sale, List<SaleItem> items, string storeName, string alias, int width,
            string address = null, string tagline = null)
        {
            byte[] data = _builder.BuildSaleReceipt(sale, items, storeName, alias, SaleTime, width, address, tagline);
            return Decode(data);
        }

        // Strips the ESC/POS commands the builder uses (ESC @, ESC a n, ESC E n, GS V n),
        // decodes the rest as code page 437 and splits into printed lines. Trailing feed
        // lines are dropped.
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

        private static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length && match; j++) match = haystack[i + j] == needle[j];
                if (match) return i;
            }
            return -1;
        }

        private static Sale CreateTestSale()
        {
            return new Sale
            {
                JournalNo = "KLR-01-2604-0001",
                DocDate = "2026-04-04",
                Cashier = "ADM",
                TotalValue = 4750000,
                GrossAmount = 4750000,
                CashAmount = 5000000,
                ChangeAmount = 250000,
                TotalDisc = 0
            };
        }

        private static List<SaleItem> CreateTestItems()
        {
            return new List<SaleItem>
            {
                new SaleItem
                {
                    ProductCode = "P001",
                    ProductName = "MINYAK GORENG 2L",
                    Quantity = 1,
                    UnitPrice = 3200000,
                    Value = 3200000
                },
                new SaleItem
                {
                    ProductCode = "P002",
                    ProductName = "SABUN CUCI 800G",
                    Quantity = 1,
                    UnitPrice = 1550000,
                    Value = 1550000
                }
            };
        }

        // The sample sale from the layout spec: 3 lines, one with qty 2, one with a
        // discount, a loyalty member, cash above total. Values are what SalesService
        // writes: Value is the net line amount (gross - DiscValue).
        private static Sale CreateSampleSale()
        {
            return new Sale
            {
                JournalNo = "KLR-01-2612-0001",
                DocDate = "2026-12-13",
                Cashier = "ZZ",
                GrossAmount = 6880000,
                TotalDisc = 200000,
                TotalValue = 6680000,
                CashAmount = 10000000,
                ChangeAmount = 3320000,
                MemberCode = "M0012",
                PointValue = 6
            };
        }

        private static List<SaleItem> CreateSampleItems()
        {
            return new List<SaleItem>
            {
                new SaleItem { ProductCode = "8886030322907", ProductName = "PORSTEX 500 BL BIRU", Quantity = 1, UnitPrice = 1700000, Value = 1700000 },
                new SaleItem { ProductCode = "8998899000169", ProductName = "BAYGON AE FLOWER 600ML", Quantity = 2, UnitPrice = 1490000, Value = 2980000 },
                new SaleItem { ProductCode = "44", ProductName = "AQUA GALON", Quantity = 1, UnitPrice = 2200000, Value = 2000000, DiscValue = 200000 }
            };
        }
    }
}
