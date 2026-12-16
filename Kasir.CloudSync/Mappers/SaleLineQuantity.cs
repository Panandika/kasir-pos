using System;
using System.Globalization;

namespace Kasir.CloudSync.Mappers
{
    // A cloud quantity that cannot be a whole number of units on the till.
    public sealed class QuantityScaleException : InvalidOperationException
    {
        public QuantityScaleException(string message) : base(message)
        {
        }
    }

    // What the snapshot restore rounded: legacy lines whose quantity is not a whole number of
    // units. Counted so the caller can report ONE summary instead of a line per row.
    public sealed class LegacyRoundingTally
    {
        public int Rows { get; private set; }
        public string FirstJournal { get; private set; }
        public long FirstLineId { get; private set; }
        public long FirstCloudQuantity { get; private set; }
        public long FirstUnits { get; private set; }

        internal void Add(string journalNo, long lineId, long cloudQuantity, long units)
        {
            if (Rows++ > 0) return;
            FirstJournal = journalNo;
            FirstLineId = lineId;
            FirstCloudQuantity = cloudQuantity;
            FirstUnits = units;
        }
    }

    // sale_items.quantity scale. The website stores it x100 everywhere (its views divide by
    // 100, sale_items.quantity is bigint); the till stores plain units for every line it
    // writes (SaleRepository.InsertItem). So:
    //   till -> cloud (the sales uploader):                 ToCloud = units * 100
    //   cloud -> till (ReverseRowMapper, snapshot restore):  ToTill  = cloud / 100.
    // A cloud value that is not a multiple of 100 cannot be a whole number of units:
    //   - on a journal a till wrote (KLR-<register>-...): an error. The upload only ever sends
    //     multiples of 100, so such a row is corruption and must not be rounded away silently;
    //   - on any other journal (legacy FoxPro sales, GHIST-...): legacy quantities are N(13,2)
    //     (weights such as 6.5 kg are 650), so they exist. The till cannot hold a fraction, so
    //     the value is rounded to the nearest whole unit (half away from zero), at least 1 when
    //     the original was positive, and counted in the tally. One such row must not stop the
    //     snapshot every register is restored from.
    // The other sale_items numeric columns need no change: money columns (value, cogs,
    // unit_price, disc_value, point_value) and disc_pct are x100 on both sides.
    // The stock ledger (stock_movements.qty_in / qty_out) is x100 on both sides already.
    public static class SaleLineQuantity
    {
        public const int Scale = 100;
        public const string TableName = "sale_items";
        public const string ColumnName = "quantity";

        public static bool Applies(string tableName, string columnName) =>
            string.Equals(tableName, TableName, StringComparison.Ordinal)
            && string.Equals(columnName, ColumnName, StringComparison.Ordinal);

        // Checked: an overflow is a bug, not a silent wrap into a negative quantity.
        public static long ToCloud(long units) => checked(units * Scale);

        public static long ToTill(long cloudQuantity, string journalNo, long lineId, LegacyRoundingTally tally = null)
        {
            if (cloudQuantity % Scale == 0) return cloudQuantity / Scale;

            if (Kasir.Utils.Numbering.IsReceiptNumber(journalNo))
                throw new QuantityScaleException(
                    "sale_items.quantity " + cloudQuantity.ToString(CultureInfo.InvariantCulture)
                    + " (journal_no " + (journalNo ?? "?") + ", line id " + lineId.ToString(CultureInfo.InvariantCulture)
                    + ") is not a multiple of " + Scale.ToString(CultureInfo.InvariantCulture)
                    + ": the till stores whole units, so this row of a till-written sale cannot be restored without changing the sale.");

            long magnitude = (Math.Abs(cloudQuantity) + Scale / 2) / Scale;
            if (cloudQuantity > 0 && magnitude < 1) magnitude = 1;
            long units = cloudQuantity < 0 ? -magnitude : magnitude;
            tally?.Add(journalNo, lineId, cloudQuantity, units);
            return units;
        }
    }
}
