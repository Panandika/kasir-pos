using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Kasir.Models;

namespace Kasir.Data.Repositories
{
    public class ProductRepository
    {
        private readonly SqliteConnection _db;

        public ProductRepository(SqliteConnection db)
        {
            _db = db;
        }

        public Product GetByCode(string productCode)
        {
            return SqlHelper.QuerySingle(_db,
                "SELECT * FROM products WHERE product_code = @code",
                MapProduct,
                SqlHelper.Param("@code", productCode));
        }

        public Product GetById(int id)
        {
            return SqlHelper.QuerySingle(_db,
                "SELECT * FROM products WHERE id = @id",
                MapProduct,
                SqlHelper.Param("@id", id));
        }

        public List<Product> GetAll(int limit, int offset)
        {
            return SqlHelper.Query(_db,
                "SELECT * FROM products WHERE status = 'A' ORDER BY name LIMIT @limit OFFSET @offset",
                MapProduct,
                SqlHelper.Param("@limit", limit),
                SqlHelper.Param("@offset", offset));
        }

        public List<Product> GetAllActive()
        {
            return SqlHelper.Query(_db,
                "SELECT * FROM products WHERE status = 'A' ORDER BY name",
                MapProduct);
        }

        public List<Product> SearchByCodePrefix(string prefix, int limit)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return new List<Product>();
            }

            // Exact code match first
            var exact = GetByCode(prefix);
            if (exact != null)
            {
                return new List<Product> { exact };
            }

            // Prefix search on product_code only
            string likePrefix = prefix + "%";
            return SqlHelper.Query(_db,
                @"SELECT * FROM products
                  WHERE product_code LIKE @q
                  AND status = 'A'
                  ORDER BY product_code
                  LIMIT @limit",
                MapProduct,
                SqlHelper.Param("@q", likePrefix),
                SqlHelper.Param("@limit", limit));
        }

        public List<Product> SearchByName(string query, int limit)
        {
            if (string.IsNullOrWhiteSpace(query) || query.Length < 2)
            {
                return new List<Product>();
            }

            // Try FTS5 on name
            try
            {
                string ftsQuery = query.Replace("'", "''").Replace("\"", "\"\"") + "*";
                var ftsResults = SqlHelper.Query(_db,
                    @"SELECT p.* FROM products_fts f
                      JOIN products p ON p.id = f.rowid
                      WHERE products_fts MATCH @q AND p.status = 'A'
                      LIMIT @limit",
                    MapProduct,
                    SqlHelper.Param("@q", ftsQuery),
                    SqlHelper.Param("@limit", limit));

                if (ftsResults.Count > 0)
                {
                    return ftsResults;
                }
            }
            catch
            {
                // FTS5 not available — fall through to LIKE
            }

            // LIKE fallback on name only
            string likeQuery = "%" + query + "%";
            return SqlHelper.Query(_db,
                @"SELECT * FROM products
                  WHERE name LIKE @q AND status = 'A'
                  ORDER BY name
                  LIMIT @limit",
                MapProduct,
                SqlHelper.Param("@q", likeQuery),
                SqlHelper.Param("@limit", limit));
        }

        // includeInactive: Master > Barang passes true so the owner can still find an
        // inactive product by name to fix or re-activate it; POS searches keep the default.
        public List<Product> SearchByText(string query, int limit, bool includeInactive = false)
        {
            if (string.IsNullOrWhiteSpace(query) || query.Length < 2)
            {
                return new List<Product>();
            }

            // Strategy 1: exact code match
            var exact = GetByCode(query);
            if (exact != null)
            {
                return new List<Product> { exact };
            }

            // Strategy 2: FTS5 search (if available)
            try
            {
                string ftsQuery = query.Replace("'", "''").Replace("\"", "\"\"") + "*";
                var ftsResults = SqlHelper.Query(_db,
                    @"SELECT p.* FROM products_fts f
                      JOIN products p ON p.id = f.rowid
                      WHERE products_fts MATCH @q AND (@all = 1 OR p.status = 'A')
                      LIMIT @limit",
                    MapProduct,
                    SqlHelper.Param("@q", ftsQuery),
                    SqlHelper.Param("@all", includeInactive ? 1 : 0),
                    SqlHelper.Param("@limit", limit));

                if (ftsResults.Count > 0)
                {
                    return ftsResults;
                }
            }
            catch
            {
                // FTS5 not available — fall through to LIKE
            }

            // Strategy 3: LIKE fallback
            string likeQuery = "%" + query + "%";
            return SqlHelper.Query(_db,
                @"SELECT * FROM products
                  WHERE (product_code LIKE @q OR name LIKE @q)
                  AND (@all = 1 OR status = 'A')
                  ORDER BY name
                  LIMIT @limit",
                MapProduct,
                SqlHelper.Param("@q", likeQuery),
                SqlHelper.Param("@all", includeInactive ? 1 : 0),
                SqlHelper.Param("@limit", limit));
        }

        // Why a product may not be created at this till right now, or null when it may.
        // Read from config every call.
        public string CreateBlockedReason =>
            ProductCreationPolicy.IsAllowed(new ConfigRepository(_db)) ? null : ProductCreationPolicy.BlockedMessage;

        // Creates a product at the till (product screen, quick intake): refused while creation
        // is switched off, whatever screen asks. The gate is here so that no caller can forget
        // it; products that come from elsewhere use InsertFromSystem.
        public int Insert(Product product)
        {
            if (CreateBlockedReason != null) throw new ProductCreationBlockedException();
            return InsertFromSystem(product);
        }

        // Writes a product that was not created at the till: a website request, a restored or
        // pulled snapshot, seed data, test fixtures. Not subject to the till's creation gate.
        public int InsertFromSystem(Product product)
        {
            SqlHelper.ExecuteNonQuery(_db,
                @"INSERT INTO products (product_code, account_code, dept_code, name, status,
                  unit, unit1, price, price1, price2, price3, price4, buying_price, vendor_code,
                  qty_break2, qty_break3, qty_min, qty_max, qty_order, open_price,
                  disc_pct, margin_pct, cost_price, vat_flag,
                  luxury_tax_flag, is_consignment, product_type, changed_by, changed_at)
                  VALUES (@code, @acc, @dept, @name, @status,
                  @unit, @unit1, @price, @price1, @price2, @price3, @price4, @buying, @vendor,
                  @break2, @break3, @qmin, @qmax, @qorder, @open,
                  @disc, @margin, @cost, @vat,
                  @luxury, @consign, @type, @changedBy, datetime('now','localtime'))",
                SqlHelper.Param("@code", product.ProductCode),
                SqlHelper.Param("@acc", product.AccountCode),
                SqlHelper.Param("@dept", product.DeptCode),
                SqlHelper.Param("@name", product.Name),
                SqlHelper.Param("@status", product.Status ?? "A"),
                SqlHelper.Param("@unit", product.Unit),
                SqlHelper.Param("@unit1", product.Unit1),
                SqlHelper.Param("@price", product.Price),
                SqlHelper.Param("@price1", product.Price1),
                SqlHelper.Param("@price2", product.Price2),
                SqlHelper.Param("@price3", product.Price3),
                SqlHelper.Param("@price4", product.Price4),
                SqlHelper.Param("@buying", product.BuyingPrice),
                SqlHelper.Param("@vendor", product.VendorCode),
                SqlHelper.Param("@break2", product.QtyBreak2),
                SqlHelper.Param("@break3", product.QtyBreak3),
                SqlHelper.Param("@qmin", product.QtyMin),
                SqlHelper.Param("@qmax", product.QtyMax),
                SqlHelper.Param("@qorder", product.QtyOrder),
                SqlHelper.Param("@open", product.OpenPrice ?? "N"),
                SqlHelper.Param("@disc", product.DiscPct),
                SqlHelper.Param("@margin", product.MarginPct),
                SqlHelper.Param("@cost", product.CostPrice),
                SqlHelper.Param("@vat", product.VatFlag ?? "N"),
                SqlHelper.Param("@luxury", product.LuxuryTaxFlag ?? "N"),
                SqlHelper.Param("@consign", product.IsConsignment ?? "N"),
                SqlHelper.Param("@type", product.ProductType),
                SqlHelper.Param("@changedBy", product.ChangedBy));

            return (int)SqlHelper.LastInsertRowId(_db);
        }

        // writeCostPrice: false keeps the stored cost_price (the perpetual average may have
        // moved since the caller loaded the product - e.g. a form held open across a purchase).
        public void Update(Product product, bool writeCostPrice = true)
        {
            EnsurePriceChangeAllowed(product);
            SqlHelper.ExecuteNonQuery(_db,
                @"UPDATE products SET name = @name, dept_code = @dept,
                  price = @price, price1 = @price1, price2 = @price2, price3 = @price3, price4 = @price4,
                  buying_price = @buying, vendor_code = @vendor, qty_break2 = @break2, qty_break3 = @break3,
                  qty_min = @qmin, qty_max = @qmax, qty_order = @qorder,
                  open_price = @open, disc_pct = @disc, margin_pct = @margin,
                  cost_price = CASE WHEN @writeCost = 1 THEN @cost ELSE cost_price END, status = @status,
                  changed_by = @changedBy, changed_at = datetime('now','localtime')
                  WHERE id = @id",
                SqlHelper.Param("@name", product.Name),
                SqlHelper.Param("@dept", product.DeptCode),
                SqlHelper.Param("@price", product.Price),
                SqlHelper.Param("@price1", product.Price1),
                SqlHelper.Param("@price2", product.Price2),
                SqlHelper.Param("@price3", product.Price3),
                SqlHelper.Param("@price4", product.Price4),
                SqlHelper.Param("@buying", product.BuyingPrice),
                SqlHelper.Param("@vendor", product.VendorCode),
                SqlHelper.Param("@break2", product.QtyBreak2),
                SqlHelper.Param("@break3", product.QtyBreak3),
                SqlHelper.Param("@qmin", product.QtyMin),
                SqlHelper.Param("@qmax", product.QtyMax),
                SqlHelper.Param("@qorder", product.QtyOrder),
                SqlHelper.Param("@open", product.OpenPrice),
                SqlHelper.Param("@disc", product.DiscPct),
                SqlHelper.Param("@margin", product.MarginPct),
                SqlHelper.Param("@cost", product.CostPrice),
                SqlHelper.Param("@writeCost", writeCostPrice ? 1 : 0),
                SqlHelper.Param("@status", product.Status),
                SqlHelper.Param("@changedBy", product.ChangedBy),
                SqlHelper.Param("@id", product.Id));
        }

        // Practice ("shadow day") sales run on a till paired as test register 99, which is
        // wiped from the cloud afterwards. Its stored prices must not change, whichever
        // screen asks: every product save passes Update, so the rule lives here. A
        // creation (Insert), non-price edits, cost_price (the stock-in average) and
        // changes that arrive from elsewhere (cloud pull, LAN pull, snapshot restore, which
        // do not go through this class) are not covered, on purpose.
        public const string TestRegisterId = "99";
        public const string TestRegisterMessage = "Kasir latihan (KLR-99): ubah harga dimatikan.";

        // Why stored prices may not be changed on this till right now, or null when they may.
        // Read from config every call.
        public string PriceChangeBlockedReason =>
            IsTestRegister(new ConfigRepository(_db).Get("register_id"))
                ? TestRegisterMessage
                : null;

        // True when config register_id names the test register 99 under any spelling the rest
        // of the code accepts as register 99: "99", "099" (PosIdRange reads it as 99), " 99 ",
        // or the slot form "KLR-99" (DbConnection.NormalizeRegisterId). Anything that is not
        // a register number, or is another one, is not the test register.
        public static bool IsTestRegister(string registerId)
        {
            string digits = DbConnection.NormalizeRegisterId(registerId);
            return digits != null
                && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                && number == int.Parse(TestRegisterId, CultureInfo.InvariantCulture);
        }

        private void EnsurePriceChangeAllowed(Product product)
        {
            if (PriceChangeBlockedReason == null) return;
            var stored = SqlHelper.QuerySingle(_db,
                "SELECT price, price1, price2, price3, price4, buying_price FROM products WHERE id = @id",
                r => new long[]
                {
                    SqlHelper.GetLong(r, "price"), SqlHelper.GetLong(r, "price1"), SqlHelper.GetLong(r, "price2"),
                    SqlHelper.GetLong(r, "price3"), SqlHelper.GetLong(r, "price4"), SqlHelper.GetLong(r, "buying_price")
                },
                SqlHelper.Param("@id", product.Id));
            if (stored == null) return; // no such product: the UPDATE writes nothing
            long[] wanted =
            {
                product.Price, product.Price1, product.Price2, product.Price3, product.Price4, product.BuyingPrice
            };
            for (int i = 0; i < wanted.Length; i++)
                if (stored[i] != wanted[i]) throw new PriceChangeBlockedException(TestRegisterMessage);
        }

        // The selling price only (products.price), stamped with the given store wall-clock time
        // (website time when the price comes from the dashboard). Goes through the same register 99
        // block as Update, so a practice till never changes a stored price whoever asks.
        public void UpdateSellingPrice(string productCode, long price, int changedBy, string changedAt)
        {
            string blocked = PriceChangeBlockedReason;
            if (blocked != null) throw new PriceChangeBlockedException(blocked);
            SqlHelper.ExecuteNonQuery(_db,
                @"UPDATE products SET price = @price, changed_by = @changedBy, changed_at = @changedAt
                  WHERE product_code = @code",
                SqlHelper.Param("@price", price),
                SqlHelper.Param("@changedBy", changedBy),
                SqlHelper.Param("@changedAt", changedAt),
                SqlHelper.Param("@code", productCode));
        }

        public void UpdateCostPrice(string productCode, long costPrice)
        {
            SqlHelper.ExecuteNonQuery(_db,
                @"UPDATE products SET cost_price = @cost, changed_at = datetime('now','localtime')
                  WHERE product_code = @code",
                SqlHelper.Param("@cost", costPrice),
                SqlHelper.Param("@code", productCode));
        }

        public void Deactivate(int id, int changedBy)
        {
            SqlHelper.ExecuteNonQuery(_db,
                @"UPDATE products SET status = 'I', changed_by = @changedBy,
                  changed_at = datetime('now','localtime')
                  WHERE id = @id",
                SqlHelper.Param("@changedBy", changedBy),
                SqlHelper.Param("@id", id));
        }

        private static Product MapProduct(SqliteDataReader reader)
        {
            return new Product
            {
                Id = SqlHelper.GetInt(reader, "id"),
                ProductCode = SqlHelper.GetString(reader, "product_code"),
                AccountCode = SqlHelper.GetString(reader, "account_code"),
                DeptCode = SqlHelper.GetString(reader, "dept_code"),
                Name = SqlHelper.GetString(reader, "name"),
                Status = SqlHelper.GetString(reader, "status"),
                Unit = SqlHelper.GetString(reader, "unit"),
                Unit1 = SqlHelper.GetString(reader, "unit1"),
                Price = SqlHelper.GetLong(reader, "price"),
                Price1 = SqlHelper.GetLong(reader, "price1"),
                Price2 = SqlHelper.GetLong(reader, "price2"),
                Price3 = SqlHelper.GetLong(reader, "price3"),
                Price4 = SqlHelper.GetLong(reader, "price4"),
                BuyingPrice = SqlHelper.GetLong(reader, "buying_price"),
                VendorCode = SqlHelper.GetString(reader, "vendor_code"),
                QtyBreak2 = SqlHelper.GetInt(reader, "qty_break2"),
                QtyBreak3 = SqlHelper.GetInt(reader, "qty_break3"),
                QtyMin = SqlHelper.GetInt(reader, "qty_min"),
                QtyMax = SqlHelper.GetInt(reader, "qty_max"),
                QtyOrder = SqlHelper.GetInt(reader, "qty_order"),
                OpenPrice = SqlHelper.GetString(reader, "open_price"),
                DiscPct = SqlHelper.GetInt(reader, "disc_pct"),
                MarginPct = SqlHelper.GetInt(reader, "margin_pct"),
                CostPrice = SqlHelper.GetLong(reader, "cost_price"),
                VatFlag = SqlHelper.GetString(reader, "vat_flag"),
                LuxuryTaxFlag = SqlHelper.GetString(reader, "luxury_tax_flag"),
                IsConsignment = SqlHelper.GetString(reader, "is_consignment"),
                ProductType = SqlHelper.GetString(reader, "product_type"),
                ChangedBy = SqlHelper.GetInt(reader, "changed_by"),
                ChangedAt = SqlHelper.GetString(reader, "changed_at")
            };
        }
    }

    // Thrown when a stored-price change is refused on the practice till (register 99).
    public sealed class PriceChangeBlockedException : InvalidOperationException
    {
        public PriceChangeBlockedException(string message) : base(message) { }
    }
}
