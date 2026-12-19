using System;
using Kasir.Sync;

namespace Kasir.Data.Repositories
{
    // The website owns the product list: a product created at the till is never sent up, so
    // the website rejects every sale line of it. Until that is built, the till may not create
    // products. config allow_product_create_at_till "true" or "1" switches it on; absent or
    // anything else = off. ProductRepository.Insert is gated, so every till screen is gated
    // without having to remember it; products that arrive from the website (requests, snapshot
    // restore, cloud import), seed data and migrations use ProductRepository.InsertFromSystem
    // or raw SQL and do not pass through here.
    public static class ProductCreationPolicy
    {
        public const string ConfigKey = "allow_product_create_at_till";

        public const string BlockedMessage = "Barang baru ditambahkan lewat website, bukan di kasir.";

        public static bool IsAllowed(ConfigRepository config) => SyncConfig.IsOn(config.Get(ConfigKey));
    }

    // Thrown when the till is asked to create a product while creation is switched off.
    public sealed class ProductCreationBlockedException : InvalidOperationException
    {
        public ProductCreationBlockedException() : base(ProductCreationPolicy.BlockedMessage) { }
    }
}
