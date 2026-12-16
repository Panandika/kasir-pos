namespace Kasir.Models
{
    public class SaleItem
    {
        // 64-bit: a till restored from a cloud snapshot carries the cloud's sale_items ids,
        // which come from a sequence starting above 1,000,000,000,000 (dashboard 0093).
        public long Id { get; set; }
        public string JournalNo { get; set; }
        public string ProductCode { get; set; }
        public string Remark { get; set; }
        public int Quantity { get; set; }
        public long Value { get; set; }
        public long Cogs { get; set; }
        public int DiscPct { get; set; }
        public long UnitPrice { get; set; }
        public long PointValue { get; set; }
        public long DiscValue { get; set; }

        // Transient (not persisted, used during sale entry)
        public string ProductName { get; set; }
        public bool IsPriceOverridden { get; set; }
    }
}
