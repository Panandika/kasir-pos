using System.IO;
using System.Threading.Tasks;
using Npgsql;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.TestHelpers
{
    // The cloud side of a sale upload, in a throw-away schema of a LOCAL Postgres: sales and
    // sale_items from Kasir.CloudSync/Sql plus what the dashboard adds on top of that DDL
    // (migration 0093: sale_items.id defaults to its own sequence, because the till sends no
    // line id). Optionally the two foreign keys production has on sale_items (the Sql mirror
    // enables them only after the initial load).
    internal static class CloudSaleTables
    {
        public static string SqlDir => Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "Kasir.CloudSync", "Sql");

        public static async Task CreateAsync(NpgsqlConnection pg, string schema, bool withForeignKeys)
        {
            foreach (var t in new[] { "sales", "sale_items" })
                await ExecAsync(pg, $"SET search_path TO {schema}; " + File.ReadAllText(Path.Combine(SqlDir, t + ".sql")) + " RESET search_path;");

            // dashboard 0093_sale_items_id_sequence.sql, on this schema's own sale_items.
            await ExecAsync(pg, $@"
                CREATE SEQUENCE {schema}.sale_items_id_seq AS bigint START WITH 1000000000000 NO CYCLE;
                ALTER SEQUENCE {schema}.sale_items_id_seq OWNED BY {schema}.sale_items.id;
                ALTER TABLE {schema}.sale_items ALTER COLUMN id SET DEFAULT nextval('{schema}.sale_items_id_seq');");

            // products.sql needs the pg_trgm extension (a database-wide object, awkward in a throw-away
            // schema); the foreign key only needs the key column.
            if (withForeignKeys)
                await ExecAsync(pg, $@"
                    CREATE TABLE {schema}.products (product_code TEXT PRIMARY KEY, name TEXT NOT NULL);
                    ALTER TABLE {schema}.sale_items
                      ADD CONSTRAINT fk_sale_items_journal FOREIGN KEY (journal_no) REFERENCES {schema}.sales(journal_no) ON DELETE RESTRICT,
                      ADD CONSTRAINT fk_sale_items_product FOREIGN KEY (product_code) REFERENCES {schema}.products(product_code) ON DELETE RESTRICT;");
        }

        private static async Task ExecAsync(NpgsqlConnection pg, string sql)
        {
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
