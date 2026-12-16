using System;
using System.Collections.Generic;
using Kasir.Data.Repositories;

namespace Kasir.Sync
{
    public static class SyncConfig
    {
        public const int MaxBatchSize = 100;
        public const int MaxFileSizeBytes = 1024 * 1024; // 1MB
        public const int MaxInboxFiles = 50;
        public const int SchemaVersion = 2;

        // Max transport retries before a queue row is parked as terminal 'dead'.
        // Below the cap, failed rows are retried by the next Push (F05/F14).
        public const int MaxRetries = 5;

        public static readonly HashSet<string> SyncedTables = new HashSet<string>
        {
            "products",
            "departments",
            "subsidiaries",
            "members",
            "discounts",
            "discount_partners",
            "accounts",
            "locations",
            "credit_cards",
            "sales",
            "purchases",
            "cash_transactions",
            "memorial_journals",
            "orders",
            "stock_transfers",
            "stock_adjustments"
        };

        // Parent transaction table -> its child detail table (linked by journal_no). The
        // child rows are bundled into the parent's sync event so they replicate together
        // (F25). The child table names double as the pull-side whitelist.
        public static readonly Dictionary<string, string> ChildTables = new Dictionary<string, string>
        {
            { "sales", "sale_items" },
            { "purchases", "purchase_items" },
            { "orders", "order_items" },
            { "stock_adjustments", "stock_adjustment_items" },
            { "memorial_journals", "memorial_journal_lines" }
        };

        public const string SyncEnabledKey = "sync_enabled";
        public const string HubShareKey = "sync_hub_share";

        // The one switch for everything the cloud uploader does beyond the original header-only
        // push of sales, stock lines and shifts: sales with their lines, single-till queue
        // reading, re-keying of refused stock lines and shifts, the register-change clamp, and
        // the in-app uploader. config value "true" or "1"; absent or anything else = off.
        public const string CloudUploadEnabledKey = "cloud_upload_enabled";

        // Second switch, only meaningful with the first: pushing the stock movements the till
        // wrote for website requests (ids >= 5,000,000,000). Off until the website's stock
        // formula is changed to expect those rows.
        public const string CloudPushDashboardMovementsKey = "cloud_push_dashboard_movements";

        public static bool IsOn(string value)
        {
            var v = (value ?? "").Trim();
            return v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1";
        }

        public static bool IsCloudUploadEnabled(ConfigRepository config) =>
            IsOn(config.Get(CloudUploadEnabledKey));

        public static bool IsDashboardMovementPushEnabled(ConfigRepository config) =>
            IsCloudUploadEnabled(config) && IsOn(config.Get(CloudPushDashboardMovementsKey));

        // True when this register takes part in multi-register LAN sync: config
        // sync_enabled is "true" (or "1") AND sync_hub_share is not empty. Fresh and
        // restored databases are seeded sync_enabled = 'false' and a PLACEHOLDER hub share
        // (\\KASIR01\kasir\sync), so the share alone cannot tell a single till from a LAN
        // register; nothing else reads sync_enabled. With the cloud upload switched on, this
        // decides whether a queue row must first have been marked status='synced' by the LAN
        // push (SyncQueueRepository): a single till has no LAN push, so it never would.
        public static bool IsLanSyncConfigured(ConfigRepository config)
        {
            return IsOn(config.Get(SyncEnabledKey)) && !string.IsNullOrWhiteSpace(config.Get(HubShareKey));
        }

        public static string GetOutboxPath(string hubSharePath)
        {
            return System.IO.Path.Combine(hubSharePath, "outbox");
        }

        public static string GetArchivePath(string hubSharePath)
        {
            return System.IO.Path.Combine(hubSharePath, "archive");
        }

        public static string GetAckPath(string hubSharePath)
        {
            return System.IO.Path.Combine(hubSharePath, "ack");
        }
    }
}
