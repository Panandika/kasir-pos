using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Tests.TestHelpers;

namespace Kasir.Tests.Services
{
    // Step 0 safety: practice ("shadow day") sales run on a till paired as test register 99.
    // Its stored prices must not change: the products table is the shared catalogue and the
    // practice register is wiped from the cloud afterwards, the price edits would not be.
    [TestFixture]
    public class PriceChangeServiceTests
    {
        private SqliteConnection _db;
        private PriceChangeService _service;
        private ConfigRepository _config;

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _config = new ConfigRepository(_db);
            _service = new PriceChangeService(_db);
            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = "P001", Name = "LAMPU 10W", Price = 2500000, CostPrice = 1800000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
        }

        [TearDown]
        public void TearDown() { _db.Close(); _db.Dispose(); }

        private static List<PriceChangeEntry> Change(long newPrice) =>
            new List<PriceChangeEntry> { new PriceChangeEntry { ProductCode = "P001", NewPrice = newPrice } };

        private long PriceOf(string code) => new ProductRepository(_db).GetByCode(code).Price;

        private long HistoryRows() => SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM price_history");

        [Test]
        public void OnTestRegister99_TheChangeIsRefused_WithTheIndonesianMessage_AndNothingIsWritten()
        {
            _config.Set("register_id", "99");

            Action act = () => _service.ApplyBatchPriceChange(Change(3000000), userId: 1);

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("Kasir latihan (KLR-99): ubah harga dimatikan.");
            PriceOf("P001").Should().Be(2500000);
            HistoryRows().Should().Be(0);
        }

        [Test]
        public void OnTestRegister99_BlockedReasonIsTheMessage()
        {
            _config.Set("register_id", "99");

            _service.BlockedReason.Should().Be(PriceChangeService.TestRegisterMessage);
            PriceChangeService.TestRegisterMessage.Should().Be("Kasir latihan (KLR-99): ubah harga dimatikan.");
        }

        [Test]
        public void OnTestRegister99_AnEmptyBatchIsRefusedToo()
        {
            _config.Set("register_id", "99");

            Action act = () => _service.ApplyBatchPriceChange(new List<PriceChangeEntry>(), userId: 1);

            act.Should().Throw<InvalidOperationException>();
        }

        [TestCase("01")]
        [TestCase("02")]
        [TestCase("09")]
        [TestCase("")]
        public void OnAnyOtherRegister_PricesChangeAsBefore(string registerId)
        {
            _config.Set("register_id", registerId);

            int changed = _service.ApplyBatchPriceChange(Change(3000000), userId: 1);

            changed.Should().Be(1);
            PriceOf("P001").Should().Be(3000000);
            HistoryRows().Should().Be(1);
            _service.BlockedReason.Should().BeNull();
        }

        [Test]
        public void WhenNoRegisterIdIsStored_PricesChangeAsBefore()
        {
            _service.BlockedReason.Should().BeNull();

            _service.ApplyBatchPriceChange(Change(3000000), userId: 1).Should().Be(1);
        }

        [Test]
        public void TheCheckReadsTheCurrentRegisterId_NotAValueCachedAtConstruction()
        {
            _config.Set("register_id", "01");
            _service.ApplyBatchPriceChange(Change(2600000), userId: 1).Should().Be(1);

            _config.Set("register_id", "99"); // e.g. the till is re-paired as the practice register

            Action act = () => _service.ApplyBatchPriceChange(Change(2700000), userId: 1);
            act.Should().Throw<InvalidOperationException>();
            PriceOf("P001").Should().Be(2600000);
        }
    }
}
