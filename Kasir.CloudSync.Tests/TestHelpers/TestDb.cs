using System.IO;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Kasir.CloudSync.Tests.TestHelpers
{
    // Re-creates an in-memory SQLite with the current kasir schema (embedded in
    // Kasir.Core). Mirrors Kasir.Core.Tests.TestHelpers.TestDb so the CloudSync
    // tests stay independent of that assembly.
    public static class TestDb
    {
        public static SqliteConnection Create()
        {
            var conn = new SqliteConnection("Data Source=:memory:");
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA foreign_keys=ON;";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = ReadSchema();
                cmd.ExecuteNonQuery();
            }
            return conn;
        }

        // The same schema in a real file (WAL), for tests that open the database by path, like the
        // in-process uploader host. Pooling is off so the file can be deleted afterwards.
        public static SqliteConnection CreateFile(string path)
        {
            var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA foreign_keys=ON;";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = ReadSchema();
                cmd.ExecuteNonQuery();
            }
            return conn;
        }

        private static string ReadSchema()
        {
            var asm = Assembly.Load("Kasir.Core");
            const string name = "Kasir.Data.Schema.sql";
            using var stream = asm.GetManifestResourceStream(name)
                ?? throw new FileNotFoundException($"Embedded {name} missing");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
