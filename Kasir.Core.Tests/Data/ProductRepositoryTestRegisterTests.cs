using System;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Tests.TestHelpers;

namespace Kasir.Tests.Data
{
    // Step 0 safety: the practice till (register 99) must not change stored prices. The one
    // place every product save passes is ProductRepository.Update (ProductView save, the
    // wholesale dialog, PriceChangeService): on register 99 it refuses a change to any
    // selling / tier / buying price of an existing product. New products and edits of
    // non-price fields stay allowed.
    [TestFixture]
    public class ProductRepositoryTestRegisterTests
    {
        private const string Message = "Kasir latihan (KLR-99): ubah harga dimatikan.";
        private SqliteConnection _db;
        private ProductRepository _repo;
        private ConfigRepository _config;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _repo = new ProductRepository(_db);
            _config = new ConfigRepository(_db);
            _repo.InsertFromSystem(Product("P001"));
        }

        [TearDown]
        public void TearDown() { _db.Close(); _db.Dispose(); }

        private static Product Product(string code) => new Product
        {
            ProductCode = code, Name = "LAMPU 10W", DeptCode = "100", Status = "A",
            Price = 2500000, Price1 = 2400000, Price2 = 2300000, Price3 = 2200000, Price4 = 2100000,
            BuyingPrice = 1900000, CostPrice = 1800000, QtyBreak2 = 6, QtyBreak3 = 12,
            OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
        };

        private Product Load() => _repo.GetByCode("P001");

        [TestCase("99", true)]
        [TestCase("099", true)]
        [TestCase("99 ", true)]
        [TestCase(" 99", true)]
        [TestCase("KLR-99", true)]
        [TestCase("01", false)]
        [TestCase("9", false)]
        [TestCase("19", false)]
        [TestCase("199", false)]
        [TestCase("990", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void IsTestRegister_ReadsTheRegisterNumber_NotTheExactString(string registerId, bool expected)
        {
            ProductRepository.IsTestRegister(registerId).Should().Be(expected);
        }

        [TestCase("099")]
        [TestCase("99 ")]
        public void OnRegister99UnderAnotherSpelling_TheStoredPricesAreStillLocked(string registerId)
        {
            _config.Set("register_id", registerId);
            var p = Load();
            p.Price = 123456L;

            Action act = () => _repo.Update(p);

            act.Should().Throw<PriceChangeBlockedException>().WithMessage(Message);
            _repo.PriceChangeBlockedReason.Should().Be(Message);
        }

        [TestCase(nameof(Kasir.Models.Product.Price))]
        [TestCase(nameof(Kasir.Models.Product.Price1))]
        [TestCase(nameof(Kasir.Models.Product.Price2))]
        [TestCase(nameof(Kasir.Models.Product.Price3))]
        [TestCase(nameof(Kasir.Models.Product.Price4))]
        [TestCase(nameof(Kasir.Models.Product.BuyingPrice))]
        public void OnRegister99_ChangingAnyStoredPrice_IsRefused_WithTheMessage_AndNothingIsWritten(string column)
        {
            _config.Set("register_id", "99");
            var p = Load();
            typeof(Product).GetProperty(column)!.SetValue(p, 123456L);
            p.Name = "NAMA BARU";

            Action act = () => _repo.Update(p);

            act.Should().Throw<PriceChangeBlockedException>().WithMessage(Message);
            var after = Load();
            after.Name.Should().Be("LAMPU 10W", "the refusal is all-or-nothing");
            typeof(Product).GetProperty(column)!.GetValue(after).Should().NotBe(123456L);
        }

        [Test]
        public void OnRegister99_EditingOnlyNonPriceFields_IsAllowed()
        {
            _config.Set("register_id", "99");
            var p = Load();
            p.Name = "NAMA BARU";
            p.QtyMin = 5;
            p.QtyBreak2 = 10;
            p.VendorCode = "V1";

            _repo.Update(p);

            var after = Load();
            after.Name.Should().Be("NAMA BARU");
            after.QtyMin.Should().Be(5);
            after.Price.Should().Be(2500000);
        }

        [Test]
        public void OnRegister99_SavingAnUnchangedProduct_IsAllowed()
        {
            _config.Set("register_id", "99");

            Action act = () => _repo.Update(Load());

            act.Should().NotThrow();
        }

        [Test]
        public void OnRegister99_ANewProduct_CanBeCreated_WithPrices()
        {
            _config.Set("register_id", "99");

            Action act = () => _repo.InsertFromSystem(Product("P002"));

            act.Should().NotThrow();
            _repo.GetByCode("P002").Price.Should().Be(2500000);
        }

        [Test]
        public void OnRegister99_CostPriceUpdatesFromStockIn_AreNotPriceChanges()
        {
            _config.Set("register_id", "99");

            Action act = () => _repo.UpdateCostPrice("P001", 1850000);

            act.Should().NotThrow();
        }

        [TestCase("01")]
        [TestCase("02")]
        [TestCase("09")]
        [TestCase("")]
        public void OnAnyOtherRegister_PriceChangesWork(string register)
        {
            _config.Set("register_id", register);
            var p = Load();
            p.Price = 2600000;
            p.Price3 = 2250000;
            p.BuyingPrice = 1950000;

            _repo.Update(p);

            var after = Load();
            after.Price.Should().Be(2600000);
            after.Price3.Should().Be(2250000);
            after.BuyingPrice.Should().Be(1950000);
        }

        [Test]
        public void ThePriceChangeServiceMessageAndTheRepositoryMessageAreTheSameText()
        {
            Kasir.Services.PriceChangeService.TestRegisterMessage.Should().Be(Message);
            ProductRepository.TestRegisterMessage.Should().Be(Message);
        }

        [Test]
        public void ReadsTheRegisterEveryCall_SoARePairedTillIsPickedUp()
        {
            var p = Load();
            p.Price = 2600000;
            _config.Set("register_id", "99");
            Action blocked = () => _repo.Update(p);
            blocked.Should().Throw<PriceChangeBlockedException>();

            _config.Set("register_id", "01");

            _repo.Update(p);
            Load().Price.Should().Be(2600000);
        }
    }
}
