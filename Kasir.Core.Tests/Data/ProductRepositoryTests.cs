using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Tests.TestHelpers;

namespace Kasir.Tests.Data
{
    [TestFixture]
    public class ProductRepositoryTests
    {
        private SqliteConnection _db;
        private ProductRepository _repo;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _repo = new ProductRepository(_db);
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        private Product CreateTestProduct(string code, string name, int price)
        {
            return new Product
            {
                ProductCode = code,
                Name = name,
                Price = price,
                Status = "A",
                Unit = "PCS",
                OpenPrice = "N",
                VatFlag = "N",
                LuxuryTaxFlag = "N",
                IsConsignment = "N"
            };
        }

        // Review LOW-8: a form opened before a stock-in and saved after it must not write
        // its stale cost_price over the newer perpetual average.
        [Test]
        public void Update_WithoutCostPrice_KeepsStoredCostPrice()
        {
            var product = CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000);
            product.CostPrice = 1000;
            product.Id = _repo.InsertFromSystem(product);
            var loaded = _repo.GetByCode("P001");

            _repo.UpdateCostPrice("P001", 1500); // e.g. a purchase while the form was open

            loaded.Name = "MINYAK GORENG 2L BARU";
            _repo.Update(loaded, writeCostPrice: false);

            var after = _repo.GetByCode("P001");
            after.Name.Should().Be("MINYAK GORENG 2L BARU");
            after.CostPrice.Should().Be(1500);
        }

        [Test]
        public void Update_WithCostPrice_WritesCostPrice()
        {
            var product = CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000);
            product.CostPrice = 1000;
            product.Id = _repo.InsertFromSystem(product);
            var loaded = _repo.GetByCode("P001");

            loaded.CostPrice = 2500;
            _repo.Update(loaded);

            _repo.GetByCode("P001").CostPrice.Should().Be(2500);
        }

        [Test]
        public void Insert_ValidProduct_ReturnsId()
        {
            var product = CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000);
            int id = _repo.InsertFromSystem(product);
            id.Should().BeGreaterThan(0);
        }

        [Test]
        public void GetByCode_ExistingProduct_ReturnsProduct()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000));

            var product = _repo.GetByCode("P001");

            product.Should().NotBeNull();
            product.ProductCode.Should().Be("P001");
            product.Name.Should().Be("MINYAK GORENG 2L");
            product.Price.Should().Be(3200000);
        }

        [Test]
        public void GetByCode_NonExistent_ReturnsNull()
        {
            _repo.GetByCode("XXXX").Should().BeNull();
        }

        [Test]
        public void Update_ChangesPrice()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000));
            var product = _repo.GetByCode("P001");

            product.Price = 3500000;
            _repo.Update(product);

            var updated = _repo.GetByCode("P001");
            updated.Price.Should().Be(3500000);
        }

        [Test]
        public void Deactivate_SetsStatusToI()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000));
            var product = _repo.GetByCode("P001");

            _repo.Deactivate(product.Id, 1);

            var deactivated = _repo.GetByCode("P001");
            deactivated.Status.Should().Be("I");
        }

        [Test]
        public void GetAll_ReturnsActiveProducts()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG", 3200000));
            _repo.InsertFromSystem(CreateTestProduct("P002", "SABUN CUCI", 1550000));
            _repo.InsertFromSystem(CreateTestProduct("P003", "GULA PASIR", 1800000));

            var products = _repo.GetAll(10, 0);
            products.Count.Should().Be(3);
        }

        [Test]
        public void GetAll_ExcludesInactiveProducts()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG", 3200000));
            _repo.InsertFromSystem(CreateTestProduct("P002", "SABUN CUCI", 1550000));
            var p2 = _repo.GetByCode("P002");
            _repo.Deactivate(p2.Id, 1);

            var products = _repo.GetAll(10, 0);
            products.Count.Should().Be(1);
        }

        [Test]
        public void SearchByText_ByName_ReturnsMatches()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000));
            _repo.InsertFromSystem(CreateTestProduct("P002", "SABUN CUCI 800G", 1550000));
            _repo.InsertFromSystem(CreateTestProduct("P003", "MINYAK TAWON FF", 2500000));

            var results = _repo.SearchByText("MINYAK", 20);

            results.Count.Should().Be(2);
        }

        [Test]
        public void SearchByText_ByCode_ReturnsExactMatch()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000));
            _repo.InsertFromSystem(CreateTestProduct("P002", "SABUN CUCI 800G", 1550000));

            var results = _repo.SearchByText("P001", 20);

            results.Count.Should().Be(1);
            results[0].ProductCode.Should().Be("P001");
        }

        [Test]
        public void SearchByText_ShortQuery_ReturnsEmpty()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG 2L", 3200000));

            var results = _repo.SearchByText("M", 20);

            results.Count.Should().Be(0);
        }

        [Test]
        public void SearchByText_EmptyQuery_ReturnsEmpty()
        {
            _repo.SearchByText("", 20).Count.Should().Be(0);
            _repo.SearchByText(null, 20).Count.Should().Be(0);
        }

        [Test]
        public void Insert_DuplicateCode_Throws()
        {
            _repo.InsertFromSystem(CreateTestProduct("P001", "MINYAK GORENG", 3200000));

            System.Action act = () =>
                _repo.InsertFromSystem(CreateTestProduct("P001", "DUPLICATE", 1000000));

            act.Should().Throw<SqliteException>();
        }

    }
}
