using System;
using System.Collections.Generic;
using System.Globalization;
using Kasir.CloudSync.Push;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Utils;
using Microsoft.Data.Sqlite;

namespace Kasir.CloudSync.Restore
{
    // Step 0 safety. A cloud snapshot carries this register's documents and stock movements as
    // of the snapshot, but no counters and no push watermarks (Schema.sql seeds them at 0).
    // Left alone, the restored till would:
    //   - issue document numbers it already used (KLR receipts: the cloud sales upsert is
    //     keyed on journal_no; OPN / BPB / MSK / TRM / BMC and the rest: their stock lines
    //     are pushed under that journal_no, so a reissued number puts two different
    //     documents' lines under one journal in the cloud), and
    //   - re-push its whole stock_movements history.
    // Everything here only ever moves a value UP. It sees only what the SNAPSHOT holds; the
    // cloud may know more (pushes after the snapshot was built): the worker's first
    // reconcile (CloudCounterReconciler) raises the same counters from the cloud.
    internal static class RestoreSelfHeal
    {
        // Every document table whose journal_no carries a per-register number. stock_movements
        // is included for the documents that only exist as movements (BMC quick intake).
        private static readonly string[] DocumentTables =
        {
            "sales", "purchases", "orders", "stock_transfers", "stock_adjustments",
            "cash_transactions", "memorial_journals", "invoices", "fixed_asset_transactions",
            "stock_movements"
        };

        internal static void Apply(SqliteConnection conn)
        {
            var config = new ConfigRepository(conn);

            string registerId = config.Get("register_id") ?? PosIdRange.DefaultRegisterId;
            if (Numbering.IsRegisterNumber(registerId))
                RaiseDocumentCounters(conn, registerId);

            // The restored rows are already in the cloud. Only ids this till could push count,
            // per pass (WatermarkPusher): legacy ids and its own sub-range seed the main
            // watermark; the unregistered band seeds its own. Rows of other registers'
            // sub-ranges are skipped (never pushed from here, and they must not push this
            // register's watermark above its own next ids); ids >= the dashboard floor are
            // dashboard-originated and never pushed.
            PosIdRange.TryForRegister(registerId, out long lo, out long hi);
            RaiseWatermark(config, WatermarkPusher.StockMovementsWatermarkKey,
                SqlHelper.ExecuteScalar<long>(conn,
                    @"SELECT COALESCE(MAX(id), 0) FROM stock_movements
                      WHERE id < @floor AND (id <= @posBase OR (id > @lo AND id <= @hi))",
                    SqlHelper.Param("@floor", StockMovementRepository.DashboardIdFloor),
                    SqlHelper.Param("@posBase", PosIdRange.Base),
                    SqlHelper.Param("@lo", lo),
                    SqlHelper.Param("@hi", hi)));
            RaiseWatermark(config, WatermarkPusher.StockMovementsUnregisteredWatermarkKey,
                SqlHelper.ExecuteScalar<long>(conn,
                    "SELECT COALESCE(MAX(id), 0) FROM stock_movements WHERE id > @unregLo AND id < @floor",
                    SqlHelper.Param("@floor", StockMovementRepository.DashboardIdFloor),
                    SqlHelper.Param("@unregLo", PosIdRange.UnregisteredLo)));
            // Shifts are mirror-only and not restored, so this is a no-op on a snapshot; the
            // reconciler later raises only the shift id floor from the cloud, never this
            // watermark (raising it would hide a locally opened shift from the push).
            RaiseWatermark(config, WatermarkPusher.ShiftsWatermarkKey,
                SqlHelper.ExecuteScalar<long>(conn, "SELECT COALESCE(MAX(id), 0) FROM shifts"));
        }

        // Raises counters (PRE, register) for every prefix that has a number of this
        // register in any document table, from the highest SEQ found. Never lowers.
        private static void RaiseDocumentCounters(SqliteConnection conn, string registerId)
        {
            var highest = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string table in DocumentTables)
            {
                // A snapshot built from an older schema may lack a table: nothing to scan.
                if (!TableExists(conn, table)) continue;
                using var cmd = conn.CreateCommand();
                // Table names come from the fixed list above; the pattern is bound.
                cmd.CommandText = "SELECT journal_no FROM " + table + " WHERE journal_no GLOB @glob";
                cmd.Parameters.AddWithValue("@glob", "???-" + registerId + "-*");
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!Numbering.TryParseDocumentNumber(reader.GetString(0), registerId, out string prefix, out int seq))
                        continue;
                    if (!highest.TryGetValue(prefix, out int current) || seq > current)
                        highest[prefix] = seq;
                }
            }
            var counters = new CounterRepository(conn);
            foreach (var kv in highest)
                if (kv.Value > 0) counters.RaiseTo(kv.Key, registerId, kv.Value);
        }

        private static bool TableExists(SqliteConnection conn, string table)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name";
            cmd.Parameters.AddWithValue("@name", table);
            return cmd.ExecuteScalar() != null;
        }

        private static void RaiseWatermark(ConfigRepository config, string key, long localMax)
        {
            if (localMax <= 0) return;
            long current = long.TryParse(config.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
            if (localMax > current)
                config.Set(key, localMax.ToString(CultureInfo.InvariantCulture));
        }
    }
}
