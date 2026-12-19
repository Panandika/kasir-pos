using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Kasir.Hardware;
using Kasir.Models;
using Kasir.Utils;

namespace Kasir.Services
{
    // The one sale-receipt layout. Every printed line is at most `width` characters:
    // names are cut, header text is word-wrapped on purpose, so the printer never wraps.
    public class ReceiptBuilder
    {
        public const string WidthConfigKey = "receipt_width";
        public const string FontConfigKey = "receipt_font";
        public const int DefaultWidth = 40;
        public const int MinWidth = 32;
        public const int MaxWidth = 48;
        public const ReceiptFont DefaultFont = ReceiptFont.Small;
        private const string ReprintLabel = "CETAK ULANG";

        private const string ThankYou = "TERIMA KASIH ATAS KUNJUNGAN ANDA";
        private const int MaxCashierLength = 12;

        // Config value -> width. Missing, non-numeric or non-positive -> DefaultWidth;
        // anything else is clamped to [MinWidth, MaxWidth].
        public static int ResolveWidth(string configValue)
        {
            if (!int.TryParse(configValue?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int width)
                || width <= 0)
            {
                return DefaultWidth;
            }
            return Math.Clamp(width, MinWidth, MaxWidth);
        }

        // Config value -> font. Missing or unknown -> DefaultFont (small).
        public static ReceiptFont ResolveFont(string configValue)
        {
            return string.Equals(configValue?.Trim(), "normal", StringComparison.OrdinalIgnoreCase)
                ? ReceiptFont.Normal
                : DefaultFont;
        }

        // saleTime: the time of sale printed in the id block. Sale has no in-memory time
        // field (sales.changed_at is filled by SQLite on insert), so the caller supplies it.
        public byte[] BuildSaleReceipt(Sale sale, List<SaleItem> items, string storeName, string cashierAlias,
            DateTime saleTime, int width = DefaultWidth, string storeAddress = null, string storeTagline = null,
            ReceiptFont font = DefaultFont)
        {
            return Build(sale, items, storeName, cashierAlias, saleTime, width, storeAddress, storeTagline, font, false);
        }

        // A reprint is rebuilt from the stored sale: the date is the sale's doc_date and the
        // time the sale's stored creation time (never the current clock), plus a "CETAK ULANG"
        // line in the header block. Nothing else differs from the receipt printed at the sale.
        public byte[] BuildReprintReceipt(Sale sale, List<SaleItem> items, string storeName, string cashierAlias,
            int width = DefaultWidth, string storeAddress = null, string storeTagline = null,
            ReceiptFont font = DefaultFont)
        {
            return Build(sale, items, storeName, cashierAlias, OriginalSaleTime(sale), width, storeAddress,
                storeTagline, font, true);
        }

        // The time the sale was made, from sales.changed_at ("yyyy-MM-dd HH:mm:ss", written
        // when the row is created). Null when it is missing or unreadable.
        public static DateTime? OriginalSaleTime(Sale sale)
        {
            return DateTime.TryParseExact(sale?.ChangedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime time) ? time : (DateTime?)null;
        }

        private byte[] Build(Sale sale, List<SaleItem> items, string storeName, string cashierAlias,
            DateTime? saleTime, int width, string storeAddress, string storeTagline, ReceiptFont font, bool isReprint)
        {
            int w = Math.Clamp(width, MinWidth, MaxWidth);
            items ??= new List<SaleItem>();
            var r = new List<byte[]>();

            // Header. The font is selected once, right after the reset: ESC ! also clears bold,
            // so it must not be sent again once the receipt has started.
            r.Add(EscPosCommands.Init);
            if (font == ReceiptFont.Small) r.Add(EscPosCommands.SmallFont);
            r.Add(EscPosCommands.CenterAlign);
            r.Add(EscPosCommands.BoldOn);
            foreach (string line in Wrap(storeName, w)) r.Add(Line(line));
            r.Add(EscPosCommands.BoldOff);
            foreach (string line in Wrap(storeAddress, w)) r.Add(Line(line));
            foreach (string line in Wrap(storeTagline, w)) r.Add(Line(line));
            if (isReprint) r.Add(Line(ReprintLabel));
            r.Add(EscPosCommands.LeftAlign);

            string doubleRule = new string('=', w);
            string singleRule = new string('-', w);
            r.Add(Line(doubleRule));

            // Items: name + gross line amount, then code (+ qty x price), then discount.
            long totalQty = 0;
            foreach (var item in items)
            {
                string code = Clean(item.ProductCode);
                string name = Clean(item.ProductName);
                if (name.Length == 0) name = code;

                r.Add(Line(Columns(name, Money(item.Value + item.DiscValue), w)));

                string qtyDetail = item.Quantity != 1
                    ? item.Quantity.ToString(CultureInfo.InvariantCulture) + " x " + Money(item.UnitPrice)
                    : "";
                if (code.Length > 0 || qtyDetail.Length > 0)
                    r.Add(Line(Columns("  " + code, qtyDetail, w)));

                if (item.DiscValue > 0)
                    r.Add(Line(Columns("  Disc:", "-" + Money(item.DiscValue), w)));

                totalQty += item.Quantity;
            }

            r.Add(Line(doubleRule));

            // Totals
            if (sale.TotalDisc > 0)
            {
                r.Add(Line(Columns("SUBTOTAL", Money(sale.GrossAmount), w)));
                r.Add(Line(Columns("DISC", "-" + Money(sale.TotalDisc), w)));
            }
            r.Add(EscPosCommands.BoldOn);
            r.Add(Line(Columns("TOTAL", Money(sale.TotalValue), w)));
            r.Add(EscPosCommands.BoldOff);
            if (sale.CashAmount > 0) r.Add(Line(Columns("TUNAI", Money(sale.CashAmount), w)));
            if (sale.NonCash > 0) r.Add(Line(Columns(NonCashLabel(sale), Money(sale.NonCash), w)));
            // Without this line a voucher-paid receipt did not add up to TOTAL (#19).
            if (sale.VoucherAmount > 0) r.Add(Line(Columns("VOUCHER", Money(sale.VoucherAmount), w)));
            if (sale.ChangeAmount > 0) r.Add(Line(Columns("KEMBALI", Money(sale.ChangeAmount), w)));
            r.Add(Line(singleRule));

            // Loyalty
            if (sale.PointValue > 0 && !string.IsNullOrEmpty(sale.MemberCode))
            {
                r.Add(Line(Truncate(string.Format(CultureInfo.InvariantCulture, "Stiker: {0}   Member: {1}",
                    sale.PointValue, Clean(sale.MemberCode)), w)));
                r.Add(Line(singleRule));
            }

            // Counts
            r.Add(Line(Columns("TTL.ITEM#" + items.Count.ToString(CultureInfo.InvariantCulture),
                "TTL.QTY#" + totalQty.ToString(CultureInfo.InvariantCulture), w)));

            // Id block: one line when it fits, otherwise number/cashier + date/time.
            string journalNo = Clean(sale.JournalNo);
            string date = FormatReceiptDate(sale.DocDate, saleTime);
            string time = saleTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
            string cashier = Truncate(Clean(string.IsNullOrEmpty(cashierAlias) ? sale.Cashier : cashierAlias),
                MaxCashierLength);
            string dateTimeCashier = string.Join(" ", new[] { date, time, cashier }.Where(part => part.Length > 0));
            if (journalNo.Length + 1 + dateTimeCashier.Length <= w)
            {
                r.Add(Line(Columns(journalNo, dateTimeCashier, w)));
            }
            else
            {
                r.Add(Line(Columns(journalNo, cashier, w)));
                r.Add(Line(Columns(date, time, w)));
            }

            // Footer
            r.Add(EscPosCommands.CenterAlign);
            r.Add(Line(Truncate(ThankYou, w)));
            r.Add(EscPosCommands.LeftAlign);
            r.Add(EscPosCommands.Text("\n\n\n"));
            r.Add(EscPosCommands.PartialCut);

            return r.SelectMany(b => b).ToArray();
        }

        private static byte[] Line(string text) => EscPosCommands.Text(text + "\n");

        private static string Money(long amountCents) => Formatting.FormatCurrencyShort(amountCents);

        // QRIS when the sale was paid with a QRIS card-list entry (sales.card_type = 'Q',
        // stamped by the payment screen); every other non-cash payment is a card.
        private static string NonCashLabel(Sale sale)
        {
            return string.Equals(sale.CardType?.Trim(), "Q", StringComparison.OrdinalIgnoreCase) ? "QRIS" : "KARTU";
        }

        // Sale date from the stored doc_date (yyyy-MM-dd); falls back to the supplied time,
        // and to an empty date when neither is known.
        private static string FormatReceiptDate(string docDate, DateTime? saleTime)
        {
            DateTime d;
            if (!DateTime.TryParseExact(docDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
            {
                if (saleTime == null) return "";
                d = saleTime.Value;
            }
            return d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        }

        // Left text, right text right-aligned at the width, at least one space between.
        // The left side is cut to make room; the right side only if it alone overflows.
        private static string Columns(string left, string right, int width)
        {
            if (right.Length == 0) return Truncate(left, width);
            if (right.Length >= width) return Truncate(right, width);
            left = Truncate(left, width - right.Length - 1);
            return left + new string(' ', width - left.Length - right.Length) + right;
        }

        private static string Truncate(string text, int max)
        {
            if (max <= 0) return "";
            return text.Length > max ? text.Substring(0, max) : text;
        }

        // Control characters (newline, tab, ...) would break the line layout on paper, and
        // characters the printer cannot print are reduced to the single '?' it will print,
        // so every length measured afterwards is the length on paper.
        private static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            foreach (char c in text) sb.Append(char.IsControl(c) ? ' ' : c);
            return EscPosCommands.ToPrintable(sb.ToString()).Trim();
        }

        // Greedy word wrap for centered header lines; a word longer than the width is cut.
        private static List<string> Wrap(string text, int width)
        {
            var lines = new List<string>();
            string current = "";
            foreach (string raw in Clean(text).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string word = raw;
                while (word.Length > width)
                {
                    if (current.Length > 0) { lines.Add(current); current = ""; }
                    lines.Add(word.Substring(0, width));
                    word = word.Substring(width);
                }
                if (current.Length == 0) current = word;
                else if (current.Length + 1 + word.Length <= width) current += " " + word;
                else { lines.Add(current); current = word; }
            }
            if (current.Length > 0) lines.Add(current);
            return lines;
        }
    }
}
