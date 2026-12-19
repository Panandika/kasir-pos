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
    // Receipt width, font, payment label and reprint: the settings the store owner picks
    // on site, so every combination has to produce a receipt that fits the paper.
    [TestFixture]
    public class ReceiptBuilderStep2Tests
    {
        private static readonly DateTime SaleTime = new DateTime(2026, 12, 13, 14, 5, 0);
        private static readonly byte[] SmallFont = { 0x1B, 0x21, 0x01 };

        private ReceiptBuilder _builder;

        [SetUp]
        public void SetUp()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _builder = new ReceiptBuilder();
        }

        // ── Defaults and settings ─────────────────────────────────────

        [Test]
        public void DefaultWidth_Is40()
        {
            ReceiptBuilder.DefaultWidth.Should().Be(40);
            ReceiptBuilder.ResolveWidth(null).Should().Be(40);
        }

        [TestCase(null, ReceiptFont.Small)]
        [TestCase("", ReceiptFont.Small)]
        [TestCase("garbage", ReceiptFont.Small)]
        [TestCase("small", ReceiptFont.Small)]
        [TestCase(" SMALL ", ReceiptFont.Small)]
        [TestCase("normal", ReceiptFont.Normal)]
        [TestCase(" Normal ", ReceiptFont.Normal)]
        public void ResolveFont_DefaultsToSmall(string configValue, ReceiptFont expected)
        {
            ReceiptBuilder.ResolveFont(configValue).Should().Be(expected);
        }

        [Test]
        public void DefaultFont_IsSmall_SoAnUnsetSettingMatchesTheDesign()
        {
            ReceiptBuilder.DefaultFont.Should().Be(ReceiptFont.Small);
        }

        // ── Font select: once, right after Init ───────────────────────

        [Test]
        public void SmallFont_IsSelectedOnceRightAfterInit()
        {
            byte[] receipt = _builder.BuildSaleReceipt(SampleSale(), SampleItems(), "TOKO", "ADM", SaleTime, 40,
                font: ReceiptFont.Small);

            receipt.Take(EscPosCommands.Init.Length + SmallFont.Length)
                .Should().Equal(EscPosCommands.Init.Concat(SmallFont));
            CountOf(receipt, new byte[] { 0x1B, 0x21 }).Should().Be(1, "ESC ! resets bold, so it is sent once only");
        }

        [Test]
        public void OmittedFont_UsesTheDefaultSmallFont()
        {
            byte[] receipt = _builder.BuildSaleReceipt(SampleSale(), SampleItems(), "TOKO", "ADM", SaleTime, 40);

            CountOf(receipt, SmallFont).Should().Be(1);
        }

        [Test]
        public void BoldTotal_StillWorksAfterFontSelect()
        {
            byte[] receipt = _builder.BuildSaleReceipt(SampleSale(), SampleItems(), "TOKO", "ADM", SaleTime, 40,
                font: ReceiptFont.Small);

            byte[] boldTotal = EscPosCommands.BoldOn.Concat(EscPosCommands.Text("TOTAL ")).ToArray();
            IndexOf(receipt, boldTotal).Should().BeGreaterThan(IndexOf(receipt, SmallFont),
                "the font command comes first and is never repeated after bold on");
        }

        [Test]
        public void NoFontOrCharacterSizeCommandsBesidesTheOneFontSelect()
        {
            byte[] receipt = _builder.BuildSaleReceipt(SampleSale(), SampleItems(), "TOKO", "ADM", SaleTime, 40);

            CountOf(receipt, new byte[] { 0x1B, 0x4D }).Should().Be(0, "ESC M is not used");
            CountOf(receipt, new byte[] { 0x1D, 0x21 }).Should().Be(0, "GS ! is not used");
        }

        // ── Every line fits, at every width, in both fonts ────────────

        public static IEnumerable<TestCaseData> WidthAndFont()
        {
            for (int w = ReceiptBuilder.MinWidth; w <= ReceiptBuilder.MaxWidth; w++)
            {
                yield return new TestCaseData(w, ReceiptFont.Small);
                yield return new TestCaseData(w, ReceiptFont.Normal);
            }
        }

        [TestCaseSource(nameof(WidthAndFont))]
        public void LongNamesAndHugeAmounts_NeverExceedWidth(int width, ReceiptFont font)
        {
            var sale = SampleSale();
            sale.JournalNo = "KLR-01-2612-000000000000000000001234567890";
            sale.Cashier = "A-VERY-LONG-CASHIER-NAME-THAT-NEVER-ENDS";
            sale.MemberCode = "MEMBER-CODE-THAT-IS-FAR-TOO-LONG-FOR-PAPER";
            sale.PointValue = 999999999;
            sale.GrossAmount = long.MaxValue;
            sale.TotalDisc = long.MaxValue;
            sale.TotalValue = long.MaxValue;
            sale.CashAmount = long.MaxValue;
            sale.NonCash = long.MaxValue;
            sale.CardType = "Q";
            sale.VoucherAmount = long.MaxValue;
            sale.ChangeAmount = long.MaxValue;
            var items = new List<SaleItem>
            {
                new SaleItem
                {
                    ProductCode = "CODE-1234567890123456789012345678901234567890",
                    ProductName = "A PRODUCT NAME THAT IS MUCH LONGER THAN ANY RECEIPT LINE COULD EVER HOLD",
                    Quantity = int.MaxValue, UnitPrice = long.MaxValue,
                    Value = long.MaxValue / 2, DiscValue = long.MaxValue / 2
                },
                new SaleItem { ProductCode = "X", ProductName = "NAME\nWITH\tCONTROL\rCHARS", Quantity = -3,
                    UnitPrice = 999999999999, Value = -2999999999997 }
            };

            var lines = Decode(_builder.BuildSaleReceipt(sale, items,
                "A STORE NAME THAT IS LONGER THAN FORTY EIGHT CHARACTERS IN TOTAL", "ADMIN-ALIAS-THAT-IS-LONG",
                SaleTime, width,
                "JALAN PANJANG SEKALI NOMOR SERATUS DUA PULUH TIGA KELURAHAN",
                "SUPERCALIFRAGILISTICEXPIALIDOCIOUSWORDWITHOUTSPACESATALL", font));

            lines.Should().OnlyContain(l => l.Length <= width);
        }

        [TestCaseSource(nameof(WidthAndFont))]
        public void NormalSale_RulesAndAmountLinesFillTheWidthExactly(int width, ReceiptFont font)
        {
            var lines = Decode(_builder.BuildSaleReceipt(SampleSale(), SampleItems(), "TOKO SINAR MAKMUR", null,
                SaleTime, width, "JL PULAU BATAM NO.26", "ALAT LISTRIK & KEBUTUHAN SEHARI-HARI", font));

            lines.Should().OnlyContain(l => l.Length <= width);
            lines.Count(l => l == new string('=', width)).Should().Be(2);
            foreach (string label in new[] { "TOTAL", "TUNAI", "KEMBALI", "SUBTOTAL", "DISC", "TTL.ITEM#" })
                lines.Single(l => l.StartsWith(label)).Length.Should().Be(width, label + " line is right-aligned to the edge");
        }

        [TestCaseSource(nameof(WidthAndFont))]
        public void MultiPayment_CashQrisVoucher_NeverExceedsWidth(int width, ReceiptFont font)
        {
            var sale = SampleSale();
            sale.CashAmount = 5000000;
            sale.NonCash = 1680000;
            sale.CardType = "Q";
            sale.VoucherAmount = 500000;
            sale.ChangeAmount = 0;

            var lines = Decode(_builder.BuildSaleReceipt(sale, SampleItems(), "TOKO", "ADM", SaleTime, width, font: font));

            lines.Should().OnlyContain(l => l.Length <= width);
            lines.Should().Contain(l => l.StartsWith("TUNAI") && l.Length == width);
            lines.Should().Contain(l => l.StartsWith("QRIS") && l.Length == width);
            lines.Should().Contain(l => l.StartsWith("VOUCHER") && l.Length == width);
        }

        [TestCaseSource(nameof(WidthAndFont))]
        public void Reprint_NeverExceedsWidth(int width, ReceiptFont font)
        {
            var sale = SampleSale();
            sale.ChangedAt = "2026-12-10 09:07:33";
            sale.DocDate = "2026-12-10";
            sale.JournalNo = "KLR-01-2612-000000000000000000001234567890";

            var lines = Decode(_builder.BuildReprintReceipt(sale, SampleItems(), "A STORE NAME THAT IS LONGER THAN FORTY EIGHT CHARACTERS IN TOTAL",
                "ADMIN-ALIAS-THAT-IS-LONG", width, font: font));

            lines.Should().OnlyContain(l => l.Length <= width);
            lines.Should().Contain(l => l.Trim() == "CETAK ULANG");
        }

        // ── Payment label ─────────────────────────────────────────────

        [Test]
        public void QrisSale_PrintsQrisAsPaymentType()
        {
            var sale = SampleSale();
            sale.CashAmount = 0;
            sale.ChangeAmount = 0;
            sale.NonCash = 6680000;
            sale.CardType = "Q";

            var lines = Decode(_builder.BuildSaleReceipt(sale, SampleItems(), "TOKO", "ADM", SaleTime, 40));

            lines.Should().Contain("QRIS                              66.800");
            lines.Should().NotContain(l => l.StartsWith("KARTU"));
        }

        [TestCase("D")]
        [TestCase("C")]
        [TestCase("")]
        [TestCase(null)]
        public void NonQrisCardSale_PrintsKartu(string cardType)
        {
            var sale = SampleSale();
            sale.CashAmount = 0;
            sale.ChangeAmount = 0;
            sale.NonCash = 6680000;
            sale.CardType = cardType;

            var lines = Decode(_builder.BuildSaleReceipt(sale, SampleItems(), "TOKO", "ADM", SaleTime, 40));

            lines.Should().Contain("KARTU                             66.800");
            lines.Should().NotContain(l => l.StartsWith("QRIS"));
        }

        [Test]
        public void CashOnlySale_HasNeitherQrisNorKartu()
        {
            var lines = Decode(_builder.BuildSaleReceipt(SampleSale(), SampleItems(), "TOKO", "ADM", SaleTime, 40));

            lines.Should().NotContain(l => l.StartsWith("QRIS") || l.StartsWith("KARTU"));
        }

        // ── Reprint ───────────────────────────────────────────────────

        [Test]
        public void Reprint_UsesTheOriginalDateAndTime_NotTheCurrentOnes()
        {
            var sale = SampleSale();
            sale.DocDate = "2026-12-10";
            sale.ChangedAt = "2026-12-10 09:07:33";

            var lines = Decode(_builder.BuildReprintReceipt(sale, SampleItems(), "TOKO", "ZZ", 40));

            lines.Should().Contain("KLR-01-2612-0001     10/12/2026 09:07 ZZ");
            lines.Should().NotContain(l => l.Contains(DateTime.Now.ToString("dd/MM/yyyy")) && DateTime.Now.Date != new DateTime(2026, 12, 10));
        }

        [Test]
        public void Reprint_HasACetakUlangLineAndTheNormalReceiptDoesNot()
        {
            var sale = SampleSale();
            sale.ChangedAt = "2026-12-13 14:05:00";

            Decode(_builder.BuildSaleReceipt(sale, SampleItems(), "TOKO", "ZZ", SaleTime, 40))
                .Should().NotContain(l => l.Contains("CETAK ULANG"));
            Decode(_builder.BuildReprintReceipt(sale, SampleItems(), "TOKO", "ZZ", 40))
                .Should().ContainSingle(l => l.Trim() == "CETAK ULANG");
        }

        [Test]
        public void Reprint_IsTheOriginalReceiptPlusTheCetakUlangLine()
        {
            var sale = SampleSale();
            sale.ChangedAt = "2026-12-13 14:05:00";

            var original = Decode(_builder.BuildSaleReceipt(sale, SampleItems(), "TOKO SINAR MAKMUR", "ZZ", SaleTime, 40,
                "JL PULAU BATAM NO.26", "ALAT LISTRIK"));
            var reprint = Decode(_builder.BuildReprintReceipt(sale, SampleItems(), "TOKO SINAR MAKMUR", "ZZ", 40,
                "JL PULAU BATAM NO.26", "ALAT LISTRIK"));

            reprint.Where(l => l.Trim() != "CETAK ULANG").Should().Equal(original);
        }

        [Test]
        public void Reprint_SitsInTheHeaderBlockAboveTheFirstRule()
        {
            var sale = SampleSale();
            sale.ChangedAt = "2026-12-13 14:05:00";

            var lines = Decode(_builder.BuildReprintReceipt(sale, SampleItems(), "TOKO", "ZZ", 40));

            int reprintAt = lines.FindIndex(l => l.Trim() == "CETAK ULANG");
            reprintAt.Should().BeInRange(0, lines.FindIndex(l => l == new string('=', 40)) - 1);
        }

        [Test]
        public void Reprint_CarriesTheSameFontSelectAsTheOriginal()
        {
            var sale = SampleSale();
            sale.ChangedAt = "2026-12-13 14:05:00";

            byte[] reprint = _builder.BuildReprintReceipt(sale, SampleItems(), "TOKO", "ZZ", 40, font: ReceiptFont.Small);

            CountOf(reprint, SmallFont).Should().Be(1);
            reprint.Take(EscPosCommands.Init.Length + SmallFont.Length).Should().Equal(EscPosCommands.Init.Concat(SmallFont));
        }

        [Test]
        public void OriginalSaleTime_ReadsTheStoredCreationTime()
        {
            var sale = new Sale { DocDate = "2026-12-10", ChangedAt = "2026-12-10 09:07:33" };

            ReceiptBuilder.OriginalSaleTime(sale).Should().Be(new DateTime(2026, 12, 10, 9, 7, 33));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("not a time")]
        public void OriginalSaleTime_UnreadableStoredTime_IsNull(string changedAt)
        {
            var sale = new Sale { DocDate = "2026-12-10", ChangedAt = changedAt };

            ReceiptBuilder.OriginalSaleTime(sale).Should().BeNull();
        }

        [Test]
        public void Reprint_WithoutAStoredTime_PrintsTheDateAndNoInventedTime()
        {
            var sale = SampleSale();
            sale.DocDate = "2026-12-10";
            sale.ChangedAt = null;

            var lines = Decode(_builder.BuildReprintReceipt(sale, SampleItems(), "TOKO", "ZZ", 40));

            lines.Should().Contain("KLR-01-2612-0001           10/12/2026 ZZ");
            lines.Should().OnlyContain(l => !l.Contains("00:00"));
        }

        // ── Helpers ───────────────────────────────────────────────────

        // Strips ESC @, ESC x n, GS x n; decodes the rest as code page 437 and splits into lines.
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

        private static int CountOf(byte[] haystack, byte[] needle)
        {
            int count = 0;
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length && match; j++) match = haystack[i + j] == needle[j];
                if (match) count++;
            }
            return count;
        }

        private static Sale SampleSale() => new Sale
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

        private static List<SaleItem> SampleItems() => new List<SaleItem>
        {
            new SaleItem { ProductCode = "8886030322907", ProductName = "PORSTEX 500 BL BIRU", Quantity = 1, UnitPrice = 1700000, Value = 1700000 },
            new SaleItem { ProductCode = "8998899000169", ProductName = "BAYGON AE FLOWER 600ML", Quantity = 2, UnitPrice = 1490000, Value = 2980000 },
            new SaleItem { ProductCode = "44", ProductName = "AQUA GALON", Quantity = 1, UnitPrice = 2200000, Value = 2000000, DiscValue = 200000 }
        };
    }
}
