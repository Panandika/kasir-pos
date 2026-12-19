using System.Linq;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Tests.TestHelpers;

namespace Kasir.Tests.Data
{
    // Cloud sale_items ids come from a Postgres sequence that starts above 1,000,000,000,000
    // (website migration 0093). A till restored from a snapshot carries those ids in its own
    // sale_items, so SaleItem.Id and its reader must be 64-bit.
    [TestFixture]
    public class SaleItemIdTests
    {
        private SqliteConnection _db;
        private SaleRepository _repo;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _repo = new SaleRepository(_db);
            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = "P1", Name = "Item", Price = 1000000, CostPrice = 800000, Status = "A"
            });
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        private void InsertSale(string journalNo)
        {
            _repo.Insert(new Sale
            {
                DocType = "SALE", JournalNo = journalNo, DocDate = "2026-12-16", Cashier = "ADM",
                Shift = "1", TotalValue = 1000000, PeriodCode = "202612", RegisterId = "01", ChangedBy = 1
            }, new System.Collections.Generic.List<SaleItem>());
        }

        [Test]
        public void SaleItemId_IsLong()
        {
            typeof(SaleItem).GetProperty(nameof(SaleItem.Id))!.PropertyType.Should().Be(typeof(long));
        }

        [Test]
        public void LinesRestoredWithCloudIds_AboveInt32_AreReadBack()
        {
            const long cloudId = 1_000_000_000_042L;
            InsertSale("KLR-01-2612-0001");
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText =
                    @"INSERT INTO sale_items (id, journal_no, product_code, quantity, value, cogs, unit_price)
                      VALUES (@id, 'KLR-01-2612-0001', 'P1', 2, 2000000, 1600000, 1000000)";
                cmd.Parameters.AddWithValue("@id", cloudId);
                cmd.ExecuteNonQuery();
            }

            var items = _repo.GetItemsByJournalNo("KLR-01-2612-0001");

            items.Should().ContainSingle().Which.Id.Should().Be(cloudId);
            items.Single().Quantity.Should().Be(2);
        }

        [Test]
        public void ANewLocalLine_AfterARestoredCloudLine_GetsTheNextId_AndStaysReadable()
        {
            InsertSale("KLR-01-2612-0001");
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText =
                    @"INSERT INTO sale_items (id, journal_no, product_code, quantity, value)
                      VALUES (1000000000042, 'KLR-01-2612-0001', 'P1', 1, 1000000)";
                cmd.ExecuteNonQuery();
            }

            _repo.Insert(new Sale
            {
                DocType = "SALE", JournalNo = "KLR-01-2612-0002", DocDate = "2026-12-16", Cashier = "ADM",
                Shift = "1", TotalValue = 1000000, PeriodCode = "202612", RegisterId = "01", ChangedBy = 1
            }, new System.Collections.Generic.List<SaleItem>
            {
                new SaleItem { ProductCode = "P1", Quantity = 1, Value = 1000000, UnitPrice = 1000000 }
            });

            _repo.GetItemsByJournalNo("KLR-01-2612-0002").Single().Id.Should().Be(1_000_000_000_043L);
        }
    }
}
