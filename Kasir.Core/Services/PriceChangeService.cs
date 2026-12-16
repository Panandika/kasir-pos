using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Utils;

namespace Kasir.Services
{
    public class PriceChangeService
    {
        private readonly SqliteConnection _db;
        private readonly ProductRepository _productRepo;
        private readonly PriceHistoryRepository _historyRepo;

        // Practice ("shadow day") sales run on a till paired as test register 99, which is
        // wiped from the cloud afterwards. Its stored prices must not change.
        // The rule itself lives in ProductRepository.Update (every save path passes it).
        public const string TestRegisterId = ProductRepository.TestRegisterId;
        public const string TestRegisterMessage = ProductRepository.TestRegisterMessage;

        public PriceChangeService(SqliteConnection db)
        {
            _db = db;
            _productRepo = new ProductRepository(db);
            _historyRepo = new PriceHistoryRepository(db);
        }

        // Why stored prices may not be changed on this till right now, or null when they may.
        // Read from config every call, so the screen can ask before the user edits anything.
        public string BlockedReason => _productRepo.PriceChangeBlockedReason;

        public int ApplyBatchPriceChange(List<PriceChangeEntry> changes, int userId)
        {
            string blocked = BlockedReason;
            if (blocked != null)
            {
                throw new PriceChangeBlockedException(blocked);
            }

            int count = 0;
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            string period = DateTime.Now.ToString("yyyyMM");

            using (var txn = _db.BeginTransaction())
            {
                try
                {
                    foreach (var change in changes)
                    {
                        var product = _productRepo.GetByCode(change.ProductCode);
                        if (product == null) continue;

                        long oldPrice = product.Price;
                        long newPrice = change.NewPrice;

                        if (oldPrice == newPrice) continue;

                        // Record history
                        _historyRepo.Insert(new PriceHistory
                        {
                            ProductCode = change.ProductCode,
                            DocDate = today,
                            Value = newPrice,
                            OldValue = oldPrice,
                            PeriodCode = period
                        });

                        // Update product price
                        product.Price = newPrice;
                        if (change.NewBuyingPrice > 0)
                        {
                            product.BuyingPrice = change.NewBuyingPrice;
                        }
                        product.ChangedBy = userId;
                        _productRepo.Update(product);

                        count++;
                    }

                    txn.Commit();
                }
                catch
                {
                    txn.Rollback();
                    throw;
                }
            }

            return count;
        }
    }

    public class PriceChangeEntry
    {
        public string ProductCode { get; set; }
        public long NewPrice { get; set; }
        public long NewBuyingPrice { get; set; }
    }
}
