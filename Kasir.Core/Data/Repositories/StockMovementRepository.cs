using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Kasir.Models;

namespace Kasir.Data.Repositories
{
    public class StockMovementRepository
    {
        private readonly SqliteConnection _db;

        public StockMovementRepository(SqliteConnection db)
        {
            _db = db;
        }

        // OB-13: stock_movements ids >= this are dashboard-originated (Kasir.CloudSync
        // PullService, WP-04). POS-written rows stay below it.
        public const long DashboardIdFloor = 5_000_000_000L;

        // POS ids start above the legacy 32-bit row-hash ids that the cloud mirror holds
        // (up to 2^32-1): a POS id at or below that range could collide with a legacy cloud
        // row, which the cloud push refuses to overwrite. POS ids therefore live in
        // [PosIdBase + 1, DashboardIdFloor), and inside it every register owns its own
        // sub-range (PosIdRange), so two registers never issue the same id.
        public const long PosIdBase = PosIdRange.Base;

        // config key: highest stock_movements id the cloud already holds INSIDE THIS
        // REGISTER'S SUB-RANGE (CloudCounterReconciler). A till restored from a snapshot,
        // or re-commissioned, never issues an id at or below it. Only ever raised; a value
        // outside the current register's sub-range (the till was re-paired) is ignored.
        public const string PosIdFloorKey = "pos_movement_id_floor";

        // The id is assigned explicitly as max(highest local id inside this register's
        // sub-range, the sub-range base, cloud floor) + 1, where the sub-range comes from
        // config register_id (PosIdRange). Ids below the base (legacy hash ids, snapshot
        // rows) and rows of other registers' sub-ranges never move it.
        // stock_movements.id is a plain INTEGER PRIMARY KEY, so SQLite's own choice
        // would be MAX(rowid) + 1 over the whole table: after the first pulled row
        // (id 5,000,000,000) every POS sale would land in the reserved range, collide
        // with the next pulled id, and be skipped by the cloud push (id < floor).
        // The ORDER BY id DESC LIMIT 1 form is a single rowid b-tree seek.
        // One INSERT ... SELECT, so allocation stays atomic; when the next id would pass the
        // top of the sub-range nothing is written and InvalidOperationException is thrown
        // (a register never spills into another register's range). A register id that is
        // present but not a number 0..99 allocates from PosIdRange's unregistered band instead, so
        // selling keeps working; the cloud worker reports that state loudly and holds back
        // every upload until the register id is fixed (CloudCounterReconciler).
        // Returns the new id as long: legacy hash ids and POS ids exceed int.MaxValue.
        public long Insert(StockMovement m)
        {
            return InsertCore(m, null, null);
        }

        // Insert at a caller-chosen id (the dashboard range) with created_at and
        // changed_at set to `movedAt` ('yyyy-MM-dd HH:mm:ss' local) instead of now, so
        // GetMovementsSince places the movement at the time it happened. Returns the id.
        public long InsertWithId(StockMovement m, long id, string movedAt)
        {
            if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
            return InsertCore(m, id, movedAt);
        }

        private long InsertCore(StockMovement m, long? explicitId, string movedAt)
        {
            PosIdRange.ForRegisterOrUnregistered(new ConfigRepository(_db).Get("register_id") ?? PosIdRange.DefaultRegisterId, out long lo, out long hi);
            int inserted = SqlHelper.ExecuteNonQuery(_db,
                @"INSERT INTO stock_movements (id, product_code, vendor_code, dept_code, location_code,
                  account_code, sub_code, journal_no, movement_type, doc_date, period_code,
                  qty_in, qty_out, val_in, val_out, cost_price, is_posted, changed_by, changed_at, created_at)
                  SELECT n.id,
                  @product, @vendor, @dept, @loc, @acc, @sub, @jnl, @type, @date, @period,
                  @qtyIn, @qtyOut, @valIn, @valOut, @cost, 0, @changedBy,
                  COALESCE(@movedAt, datetime('now','localtime')),
                  COALESCE(@movedAt, datetime('now','localtime'))
                  FROM (SELECT COALESCE(@id,
                            MAX(COALESCE((SELECT id FROM stock_movements WHERE id > @lo AND id <= @hi ORDER BY id DESC LIMIT 1), 0),
                                @lo,
                                COALESCE((SELECT CAST(value AS INTEGER) FROM config
                                           WHERE key = @floorKey
                                             AND CAST(value AS INTEGER) > @lo AND CAST(value AS INTEGER) <= @hi), 0)) + 1) AS id) AS n
                  WHERE @id IS NOT NULL OR n.id <= @hi",
                SqlHelper.Param("@id", explicitId.HasValue ? (object)explicitId.Value : null),
                SqlHelper.Param("@lo", lo),
                SqlHelper.Param("@hi", hi),
                SqlHelper.Param("@floorKey", PosIdFloorKey),
                SqlHelper.Param("@movedAt", movedAt),
                SqlHelper.Param("@product", m.ProductCode),
                SqlHelper.Param("@vendor", m.VendorCode ?? ""),
                SqlHelper.Param("@dept", m.DeptCode ?? ""),
                SqlHelper.Param("@loc", m.LocationCode ?? ""),
                SqlHelper.Param("@acc", m.AccountCode ?? ""),
                SqlHelper.Param("@sub", m.SubCode ?? ""),
                SqlHelper.Param("@jnl", m.JournalNo),
                SqlHelper.Param("@type", m.MovementType),
                SqlHelper.Param("@date", m.DocDate),
                SqlHelper.Param("@period", m.PeriodCode),
                SqlHelper.Param("@qtyIn", m.QtyIn),
                SqlHelper.Param("@qtyOut", m.QtyOut),
                SqlHelper.Param("@valIn", m.ValIn),
                SqlHelper.Param("@valOut", m.ValOut),
                SqlHelper.Param("@cost", m.CostPrice),
                SqlHelper.Param("@changedBy", m.ChangedBy));

            if (inserted == 0)
            {
                throw new InvalidOperationException(
                    "POS stock movement id range exhausted: the next id would pass "
                    + hi.ToString(CultureInfo.InvariantCulture)
                    + ", the top of this register's range (above it: other registers and, from "
                    + DashboardIdFloor.ToString(CultureInfo.InvariantCulture)
                    + ", dashboard-originated movements). Nothing was written.");
            }

            return SqlHelper.LastInsertRowId(_db);
        }

        public int GetStockOnHand(string productCode)
        {
            return SqlHelper.ExecuteScalar<int>(_db,
                "SELECT COALESCE(SUM(qty_in) - SUM(qty_out), 0) FROM stock_movements WHERE product_code = @code",
                SqlHelper.Param("@code", productCode));
        }

        public int GetStockOnHandByLocation(string productCode, string locationCode)
        {
            return SqlHelper.ExecuteScalar<int>(_db,
                @"SELECT COALESCE(SUM(qty_in) - SUM(qty_out), 0) FROM stock_movements
                  WHERE product_code = @code AND location_code = @loc",
                SqlHelper.Param("@code", productCode),
                SqlHelper.Param("@loc", locationCode));
        }

        // Stock moved after a point in time (PR-K6 opname): compares changed_at, the local
        // 'yyyy-MM-dd HH:mm:ss' the row was written. A movement in the same second as
        // `since` counts as before it.
        public (int QtyOut, int QtyIn) GetMovementsSince(string productCode, DateTime since)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText =
                    @"SELECT COALESCE(SUM(qty_out), 0), COALESCE(SUM(qty_in), 0)
                      FROM stock_movements
                      WHERE product_code = @code AND changed_at > @since";
                cmd.Parameters.Add(SqlHelper.Param("@code", productCode));
                cmd.Parameters.Add(SqlHelper.Param("@since", since.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
                using (var reader = cmd.ExecuteReader())
                {
                    reader.Read();
                    return (reader.GetInt32(0), reader.GetInt32(1));
                }
            }
        }

        public List<StockMovement> GetPurchaseMovements(string productCode)
        {
            return SqlHelper.Query(_db,
                @"SELECT * FROM stock_movements
                  WHERE product_code = @code AND movement_type = 'PURCHASE' AND qty_in > 0
                  ORDER BY doc_date ASC, id ASC",
                MapMovement,
                SqlHelper.Param("@code", productCode));
        }

        public List<StockMovement> GetByProduct(string productCode, string dateFrom, string dateTo)
        {
            return SqlHelper.Query(_db,
                @"SELECT * FROM stock_movements
                  WHERE product_code = @code AND doc_date >= @from AND doc_date <= @to
                  ORDER BY doc_date ASC, id ASC",
                MapMovement,
                SqlHelper.Param("@code", productCode),
                SqlHelper.Param("@from", dateFrom),
                SqlHelper.Param("@to", dateTo));
        }

        public List<StockMovement> GetByJournal(string journalNo)
        {
            return SqlHelper.Query(_db,
                "SELECT * FROM stock_movements WHERE journal_no = @jnl ORDER BY id",
                MapMovement,
                SqlHelper.Param("@jnl", journalNo));
        }

        private static StockMovement MapMovement(SqliteDataReader reader)
        {
            return new StockMovement
            {
                Id = SqlHelper.GetLong(reader, "id"),
                ProductCode = SqlHelper.GetString(reader, "product_code"),
                VendorCode = SqlHelper.GetString(reader, "vendor_code"),
                DeptCode = SqlHelper.GetString(reader, "dept_code"),
                LocationCode = SqlHelper.GetString(reader, "location_code"),
                AccountCode = SqlHelper.GetString(reader, "account_code"),
                SubCode = SqlHelper.GetString(reader, "sub_code"),
                JournalNo = SqlHelper.GetString(reader, "journal_no"),
                MovementType = SqlHelper.GetString(reader, "movement_type"),
                DocDate = SqlHelper.GetString(reader, "doc_date"),
                PeriodCode = SqlHelper.GetString(reader, "period_code"),
                QtyIn = SqlHelper.GetInt(reader, "qty_in"),
                QtyOut = SqlHelper.GetInt(reader, "qty_out"),
                ValIn = SqlHelper.GetLong(reader, "val_in"),
                ValOut = SqlHelper.GetLong(reader, "val_out"),
                CostPrice = SqlHelper.GetLong(reader, "cost_price"),
                IsPosted = SqlHelper.GetInt(reader, "is_posted"),
                ChangedBy = SqlHelper.GetInt(reader, "changed_by"),
                ChangedAt = SqlHelper.GetString(reader, "changed_at")
            };
        }
    }

    // Where each register's POS stock_movements ids live (step 0 safety).
    //   Base = 4,294,967,295 = top of the legacy 32-bit hash-id space held in the cloud.
    //   Register r (0..99) owns (Base + r*7,000,000, Base + (r+1)*7,000,000]  (7,000,000 ids).
    //   Register 99 therefore tops out at 4,994,967,295, below DashboardIdFloor (5e9).
    //   (4,994,967,295, 5e9) = 5,032,704 ids are the "unregistered" band, used only while
    //   config register_id is present but not a number 0..99, so no valid register's range
    //   is ever reused. (A missing register_id is register 01, DefaultRegisterId.)
    // The ranges are disjoint, so register 01 and the test register 99 can sell in the same
    // period without issuing the same id (cloud PK is the id alone).
    public static class PosIdRange
    {
        public const long Base = 4_294_967_295L;
        public const long PerRegister = 7_000_000L;
        public const int MaxRegister = 99;

        // What the rest of the app assumes when config has no register_id
        // (`Get("register_id") ?? "01"`). A MISSING id is register 01; the unregistered band
        // is only for a value that is present but not a number 0..99.
        public const string DefaultRegisterId = "01";

        // Lowest id (exclusive) and highest id (inclusive) of the unregistered band.
        public const long UnregisteredLo = Base + (MaxRegister + 1) * PerRegister;
        public const long UnregisteredHi = StockMovementRepository.DashboardIdFloor - 1;

        // lo exclusive, hi inclusive. False when registerId is not digits only or above 99.
        public static bool TryForRegister(string registerId, out long lo, out long hi)
        {
            lo = hi = 0;
            if (string.IsNullOrEmpty(registerId) || registerId.Length > 3) return false;
            int n = 0;
            foreach (char c in registerId)
            {
                if (c < '0' || c > '9') return false;
                n = n * 10 + (c - '0');
            }
            if (n > MaxRegister) return false;
            lo = Base + n * PerRegister;
            hi = lo + PerRegister;
            return true;
        }

        // The register's range, or the unregistered band when the id is not 0..99.
        public static bool ForRegisterOrUnregistered(string registerId, out long lo, out long hi)
        {
            if (TryForRegister(registerId, out lo, out hi)) return true;
            lo = UnregisteredLo;
            hi = UnregisteredHi;
            return false;
        }
    }
}
