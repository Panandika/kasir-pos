using System;
using FluentAssertions;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Tests.TestHelpers;
using Kasir.Tests.TestHelpers.Fakes;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Tests.Data
{
    // Owner decision 2026-12-18: the till does not create products for now; they are added
    // on the website. The gate is closed by default and sits on ProductRepository.Insert, so a
    // screen that calls it cannot forget the gate. Products that come from elsewhere
    // (website requests, seed data, migrations, test fixtures) use InsertFromSystem or raw
    // SQL and keep working.
    [TestFixture]
    public class ProductCreationGateTests
    {
        private SqliteConnection _db;
        private ConfigRepository _config;
        private ProductRepository _products;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _config = new ConfigRepository(_db);
            _config.Set("register_id", "01");
            _products = new ProductRepository(_db);
        }

        [TearDown]
        public void TearDown() => _db.Dispose();

        private static Product New(string code = "TILL1") => new Product
        {
            ProductCode = code, Name = "BARANG BARU", Price = 100, Status = "A", OpenPrice = "N",
            VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
        };

        private long ProductCount() => Convert.ToInt64(Scalar("SELECT COUNT(*) FROM products"));

        private object Scalar(string sql)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        // ── Default and setting ───────────────────────────────────────

        [Test]
        public void ByDefault_CreationIsOff()
        {
            ProductCreationPolicy.IsAllowed(_config).Should().BeFalse();
            _products.CreateBlockedReason.Should().Be("Barang baru ditambahkan lewat website, bukan di kasir.");
        }

        [TestCase("true", true)]
        [TestCase("1", true)]
        [TestCase("TRUE", true)]
        [TestCase("false", false)]
        [TestCase("0", false)]
        [TestCase("", false)]
        [TestCase("yes", false)]
        public void Setting_OnlyTrueOrOneSwitchesCreationOn(string value, bool expected)
        {
            _config.Set(ProductCreationPolicy.ConfigKey, value);

            ProductCreationPolicy.IsAllowed(_config).Should().Be(expected);
        }

        // ── Repository ────────────────────────────────────────────────

        [Test]
        public void Insert_ByDefault_RefusesAndWritesNothing()
        {
            long before = ProductCount();

            var act = () => _products.Insert(New());

            act.Should().Throw<ProductCreationBlockedException>().WithMessage("Barang baru ditambahkan lewat website*");
            ProductCount().Should().Be(before);
            _products.GetByCode("TILL1").Should().BeNull();
        }

        [Test]
        public void Insert_WhenSwitchedOn_Creates()
        {
            _config.Set(ProductCreationPolicy.ConfigKey, "true");

            _products.Insert(New());

            _products.GetByCode("TILL1").Should().NotBeNull();
        }

        [Test]
        public void Insert_ReadsTheSettingEveryCall()
        {
            _config.Set(ProductCreationPolicy.ConfigKey, "true");
            _products.Insert(New("A1"));

            _config.Set(ProductCreationPolicy.ConfigKey, "false");
            var act = () => _products.Insert(New("A2"));

            act.Should().Throw<ProductCreationBlockedException>();
            _products.GetByCode("A2").Should().BeNull();
        }

        // ── Flows that are not the till creating a product ────────────

        [Test]
        public void InsertFromSystem_WorksWhileTheGateIsClosed_ForWebsiteRequestsAndFixtures()
        {
            ProductCreationPolicy.IsAllowed(_config).Should().BeFalse();

            _products.InsertFromSystem(New("FROMWEB"));

            _products.GetByCode("FROMWEB").Should().NotBeNull();
        }

        // Products the system itself puts in (the seeded "Barang Tanpa Kode", the category
        // quick-key products) are raw SQL in migrations and seed data, never the till's gate.
        [Test]
        public void MigrationProducts_AreStillCreated_WithTheGateClosed()
        {
            ProductCreationPolicy.IsAllowed(_config).Should().BeFalse();

            new Kasir.Data.Migrations.Migration_003().Up(_db);
            new Kasir.Data.Migrations.Migration_013().Up(_db);

            _products.GetByCode("1").Should().NotBeNull();
            _products.GetByCode("LL").Should().NotBeNull();
            _products.GetByCode("AL").Should().NotBeNull();
        }

        [Test]
        public void Editing_AnExistingProduct_IsNotAffectedByTheGate()
        {
            _products.InsertFromSystem(New("EDIT1"));
            var p = _products.GetByCode("EDIT1");
            p.Name = "NAMA BARU";

            _products.Update(p);

            _products.GetByCode("EDIT1").Name.Should().Be("NAMA BARU");
        }

        // ── Service (Barang Masuk Cepat) ──────────────────────────────

        [Test]
        public void QuickIntake_WhenOff_RefusesBeforeTouchingAnything()
        {
            new Kasir.Data.Migrations.Migration_013().Up(_db);
            var service = new ProductService(_db, new FakeClock(new DateTime(2026, 12, 18, 9, 0, 0)));
            long products = ProductCount();
            long counters = Convert.ToInt64(Scalar("SELECT COUNT(*) FROM counters"));
            long movements = Convert.ToInt64(Scalar("SELECT COUNT(*) FROM stock_movements"));

            var act = () => service.CreateQuickProduct("LAMPU", "LL", 1000, 2000, 1, 1);

            act.Should().Throw<ProductCreationBlockedException>();
            ProductCount().Should().Be(products);
            Convert.ToInt64(Scalar("SELECT COUNT(*) FROM counters")).Should().Be(counters);
            Convert.ToInt64(Scalar("SELECT COUNT(*) FROM stock_movements")).Should().Be(movements);
        }

        // The cashier is told products come from the website, not that a field is missing.
        [Test]
        public void QuickIntake_WhenOff_SaysBlocked_EvenForAnIncompleteForm()
        {
            var service = new ProductService(_db, new FakeClock(new DateTime(2026, 12, 18, 9, 0, 0)));

            var act = () => service.CreateQuickProduct("", "LL", 0, 0, 0, 1);

            act.Should().Throw<ProductCreationBlockedException>();
        }

        [Test]
        public void QuickIntake_WhenOn_StillCreatesTheProductAndItsStockIn()
        {
            new Kasir.Data.Migrations.Migration_013().Up(_db);
            _config.Set(ProductCreationPolicy.ConfigKey, "true");
            var service = new ProductService(_db, new FakeClock(new DateTime(2026, 12, 18, 9, 0, 0)));

            var result = service.CreateQuickProduct("LAMPU", "LL", 1000, 2000, 1, 1);

            _products.GetByCode(result.ProductCode).Should().NotBeNull();
        }
    }
}
