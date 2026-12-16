using System;
using System.Collections.Generic;
using System.Data;
using FluentAssertions;
using Kasir.CloudSync.Generation;
using Kasir.CloudSync.Mappers;
using Kasir.CloudSync.Snapshot;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Snapshot
{
    // Tests the inverse mapper used by SnapshotBuilder. Drives the per-kind
    // conversion via a DataTableReader (works without a real Postgres).
    //
    // PRD story: US-P2-1
    [TestFixture]
    public class ReverseRowMapperTests
    {
        private static TableMapping Mapping(params (string Name, ColumnKind Kind)[] cols)
        {
            var list = new List<ColumnMapping>();
            foreach (var (n, k) in cols)
            {
                list.Add(new ColumnMapping(n, k));
            }
            return new TableMapping("test", list);
        }

        private static DataTableReader MakeReader(
            (string Col, Type Type, object Value)[] rows)
        {
            var dt = new DataTable();
            foreach (var r in rows)
            {
                dt.Columns.Add(r.Col, r.Type);
            }
            var row = dt.NewRow();
            foreach (var r in rows)
            {
                row[r.Col] = r.Value ?? DBNull.Value;
            }
            dt.Rows.Add(row);
            var reader = dt.CreateDataReader();
            reader.Read();
            return reader;
        }

        [Test]
        public void Text_passes_through()
        {
            using var reader = MakeReader(new[]
            {
                ("name", typeof(string), (object)"Indomilk"),
            });
            var mapping = Mapping(("name", ColumnKind.Text));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["name"].Should().Be("Indomilk");
        }

        [Test]
        public void Text_preserves_empty_string()
        {
            using var reader = MakeReader(new[] { ("name", typeof(string), (object)"") });
            var mapping = Mapping(("name", ColumnKind.Text));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["name"].Should().Be(string.Empty);
        }

        [Test]
        public void Text_NULL_becomes_null()
        {
            using var reader = MakeReader(new[] { ("name", typeof(string), (object)null) });
            var mapping = Mapping(("name", ColumnKind.Text));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["name"].Should().BeNull();
        }

        [Test]
        public void BigintMoney_returns_long_no_scaling()
        {
            using var reader = MakeReader(new[] { ("price_cents", typeof(long), (object)1_500_000L) });
            var mapping = Mapping(("price_cents", ColumnKind.BigintMoney));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["price_cents"].Should().Be(1_500_000L);
            result["price_cents"].Should().BeOfType<long>();
        }

        [Test]
        public void BigintQty_returns_long()
        {
            using var reader = MakeReader(new[] { ("qty", typeof(long), (object)42L) });
            var mapping = Mapping(("qty", ColumnKind.BigintQty));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["qty"].Should().Be(42L);
        }

        [Test]
        public void Int_returns_int_when_possible()
        {
            using var reader = MakeReader(new[] { ("dept_id", typeof(int), (object)7) });
            var mapping = Mapping(("dept_id", ColumnKind.Int));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["dept_id"].Should().Be(7);
            result["dept_id"].Should().BeOfType<int>();
        }

        [Test]
        public void Int_falls_back_to_long_when_widened()
        {
            using var reader = MakeReader(new[] { ("widened", typeof(long), (object)3_500_000_000L) });
            var mapping = Mapping(("widened", ColumnKind.Int));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["widened"].Should().Be(3_500_000_000L);
        }

        [Test]
        public void TimestampTz_DateTime_utc_formats_as_iso()
        {
            var ts = new DateTime(2026, 5, 17, 14, 30, 0, DateTimeKind.Utc);
            using var reader = MakeReader(new[] { ("ts", typeof(DateTime), (object)ts) });
            var mapping = Mapping(("ts", ColumnKind.TimestampTz));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["ts"].Should().Be("2026-05-17T14:30:00.000+00:00");
        }

        [Test]
        public void TimestampTz_DateTimeOffset_with_local_offset_normalized_to_utc()
        {
            var ts = new DateTimeOffset(2026, 5, 17, 21, 30, 0, TimeSpan.FromHours(7));
            using var reader = MakeReader(new[] { ("ts", typeof(DateTimeOffset), (object)ts) });
            var mapping = Mapping(("ts", ColumnKind.TimestampTz));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            // 21:30 +07:00 == 14:30 UTC
            result["ts"].Should().Be("2026-05-17T14:30:00.000+00:00");
        }

        [Test]
        public void TimestampTz_Unspecified_kind_treated_as_utc()
        {
            var ts = new DateTime(2026, 5, 17, 14, 30, 0, DateTimeKind.Unspecified);
            using var reader = MakeReader(new[] { ("ts", typeof(DateTime), (object)ts) });
            var mapping = Mapping(("ts", ColumnKind.TimestampTz));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["ts"].Should().Be("2026-05-17T14:30:00.000+00:00");
        }

        [Test]
        public void TimestampTz_NULL_becomes_null()
        {
            using var reader = MakeReader(new[] { ("ts", typeof(DateTime), (object)null) });
            var mapping = Mapping(("ts", ColumnKind.TimestampTz));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["ts"].Should().BeNull();
        }

        [Test]
        public void Missing_column_in_reader_becomes_null()
        {
            using var reader = MakeReader(new[] { ("present", typeof(string), (object)"x") });
            var mapping = Mapping(
                ("present", ColumnKind.Text),
                ("missing", ColumnKind.Text));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["missing"].Should().BeNull();
        }

        [Test]
        public void Multiple_columns_in_one_row()
        {
            using var reader = MakeReader(new[]
            {
                ("kode", typeof(string), (object)"P001"),
                ("price", typeof(long), (object)1500L),
                ("qty", typeof(int), (object)10),
                ("created_at", typeof(DateTime), (object)new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            });
            var mapping = Mapping(
                ("kode", ColumnKind.Text),
                ("price", ColumnKind.BigintMoney),
                ("qty", ColumnKind.Int),
                ("created_at", ColumnKind.TimestampTz));
            var result = ReverseRowMapper.FromReaderCore(mapping, reader);
            result["kode"].Should().Be("P001");
            result["price"].Should().Be(1500L);
            result["qty"].Should().Be(10);
            result["created_at"].Should().Be("2026-01-01T00:00:00.000+00:00");
        }

        [Test]
        public void Null_mapping_throws()
        {
            using var reader = MakeReader(new[] { ("c", typeof(string), (object)"v") });
            Action act = () => ReverseRowMapper.FromReaderCore(null, reader);
            act.Should().Throw<ArgumentNullException>();
        }

        [Test]
        public void Null_reader_throws()
        {
            var mapping = Mapping(("c", ColumnKind.Text));
            Action act = () => ReverseRowMapper.FromReaderCore(mapping, null);
            act.Should().Throw<ArgumentNullException>();
        }
        // ---- quantity scale: the cloud stores sale_items.quantity x100, the till plain units ----

        private static DataTableReader SaleItemRow(long id, string journalNo, long cloudQuantity)
        {
            return MakeReader(new[]
            {
                ("id", typeof(long), (object)id),
                ("journal_no", typeof(string), (object)journalNo),
                ("quantity", typeof(long), (object)cloudQuantity),
                ("value", typeof(long), (object)1500000L),
            });
        }

        private static TableMapping SaleItemsLike() => new TableMapping("sale_items", new[]
        {
            new ColumnMapping("id", ColumnKind.BigintQty, isPrimaryKey: true),
            new ColumnMapping("journal_no", ColumnKind.Text),
            new ColumnMapping("quantity", ColumnKind.BigintQty),
            new ColumnMapping("value", ColumnKind.BigintMoney),
        });

        [TestCase(200L, 2L)]
        [TestCase(100L, 1L)]
        [TestCase(0L, 0L)]
        [TestCase(-300L, -3L)]
        [TestCase(1200000L, 12000L)]
        public void SaleItems_quantity_is_divided_by_100_for_the_till(long cloud, long expectedUnits)
        {
            using var reader = SaleItemRow(1_000_000_000_001L, "KLR-01-2612-0001", cloud);

            var result = ReverseRowMapper.FromReaderCore(SaleItemsLike(), reader);

            result["quantity"].Should().Be(expectedUnits);
            result["value"].Should().Be(1500000L, "money is x100 on both sides, never rescaled");
            result["id"].Should().Be(1_000_000_000_001L, "a 64-bit cloud id survives the trip");
        }

        [TestCase(250L)]
        [TestCase(1L)]
        [TestCase(-50L)]
        [TestCase(199L)]
        public void SaleItems_quantity_that_is_not_a_multiple_of_100_fails_loudly(long cloud)
        {
            using var reader = SaleItemRow(1_000_000_000_007L, "KLR-01-2612-0009", cloud);

            Action act = () => ReverseRowMapper.FromReaderCore(SaleItemsLike(), reader);

            act.Should().Throw<QuantityScaleException>()
                .Which.Message.Should().Contain("KLR-01-2612-0009").And.Contain("1000000000007").And.Contain(cloud.ToString());
        }

        // Legacy (non-till) journals: a quantity that is not a whole number of units is rounded
        // to the nearest unit, half away from zero, at least 1 when it was positive.
        [TestCase("GHIST-20260101", 650L, 7L)]
        [TestCase("GHIST-20260101", 750L, 8L)]
        [TestCase("GHIST-20260101", 450L, 5L)]
        [TestCase("GHIST-20260101", 950L, 10L)]
        [TestCase("GHIST-20260101", 50L, 1L)]
        [TestCase("GHIST-20260101", 40L, 1L)]
        [TestCase("GHIST-20260101", 1L, 1L)]
        [TestCase("GHIST-20260101", 149L, 1L)]
        [TestCase("GHIST-20260101", 150L, 2L)]
        [TestCase("GHIST-20260101", -650L, -7L)]
        [TestCase("GHIST-20260101", -50L, -1L)]
        [TestCase("GHIST-20260101", -40L, 0L)]
        [TestCase("GSMRY-0001", 250L, 3L)]
        [TestCase("", 250L, 3L)]
        public void SaleItems_legacy_journal_quantity_that_is_not_whole_is_rounded(string journal, long cloud, long expectedUnits)
        {
            using var reader = SaleItemRow(42L, journal, cloud);

            var result = ReverseRowMapper.FromReaderCore(SaleItemsLike(), reader);

            result["quantity"].Should().Be(expectedUnits);
        }

        [Test]
        public void SaleItems_legacy_rounding_is_counted_once_per_row_and_the_whole_ones_are_not()
        {
            var tally = new LegacyRoundingTally();
            foreach (var (journal, cloud) in new[] { ("GHIST-1", 650L), ("GHIST-2", 300L), ("GHIST-3", 50L) })
            {
                using var reader = SaleItemRow(7L, journal, cloud);
                ReverseRowMapper.FromReaderCore(SaleItemsLike(), reader, tally);
            }

            tally.Rows.Should().Be(2, "300 is a whole number of units");
            tally.FirstJournal.Should().Be("GHIST-1");
            tally.FirstCloudQuantity.Should().Be(650L);
            tally.FirstUnits.Should().Be(7L);
        }

        [TestCase("KLR-01-2612-0009", 650L)]
        [TestCase("KLR-02-2612-0009", 50L)]
        [TestCase("KLR-99-2612-0001", 1L)]
        public void SaleItems_till_journal_with_a_non_whole_quantity_still_fails_loudly(string journal, long cloud)
        {
            var tally = new LegacyRoundingTally();
            using var reader = SaleItemRow(9L, journal, cloud);

            Action act = () => ReverseRowMapper.FromReaderCore(SaleItemsLike(), reader, tally);

            act.Should().Throw<QuantityScaleException>().Which.Message.Should().Contain(journal);
            tally.Rows.Should().Be(0);
        }

        [Test]
        public void Other_tables_quantity_columns_are_not_rescaled()
        {
            using var reader = MakeReader(new[] { ("quantity", typeof(long), (object)250L) });
            var mapping = new TableMapping("purchase_items", new[] { new ColumnMapping("quantity", ColumnKind.BigintQty) });

            ReverseRowMapper.FromReaderCore(mapping, reader)["quantity"].Should().Be(250L);
        }

        [Test]
        public void SaleItems_NULL_quantity_stays_null()
        {
            using var reader = MakeReader(new[]
            {
                ("id", typeof(long), (object)1L),
                ("journal_no", typeof(string), (object)"J"),
                ("quantity", typeof(long), (object)null),
                ("value", typeof(long), (object)0L),
            });

            ReverseRowMapper.FromReaderCore(SaleItemsLike(), reader)["quantity"].Should().BeNull();
        }

    }
}
