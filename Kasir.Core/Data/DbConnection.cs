using System;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;

namespace Kasir.Data
{
    /// <summary>
    /// Result returned by a first-run handler: the user's chosen schema path
    /// (either "seed" for embedded schema, or an absolute path to an import DB),
    /// or null to cancel startup.
    /// </summary>
    public class FirstRunResult
    {
        /// <summary>"seed" to create from embedded schema, "import" to copy ImportPath, or null to cancel.</summary>
        public string Choice { get; set; }
        public string ImportPath { get; set; }
    }

    public static class DbConnection
    {
        /// <summary>
        /// UI-agnostic handler invoked on first run. Host (WinForms/Avalonia) must
        /// set this before calling InitializeDatabase() on a fresh install.
        /// Return null to abort startup.
        /// </summary>
        public static Func<FirstRunResult> FirstRunHandler { get; set; }

        private static int _uiThreadId;
        private static readonly string DbDirectory = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "data");

        private static readonly string DbPath = Path.Combine(DbDirectory, "kasir.db");

        private static readonly string ConnectionString =
            string.Format("Data Source={0}", DbPath);

        // Where kasir.db lives, for code that opens it on its own connection (the in-process
        // cloud uploader). Only valid to open once IsInitialized.
        public static string DatabasePath => DbPath;

        private static SqliteConnection _connection;

        // True once InitializeDatabase() has finished (first-run choice handled, schema
        // validated, migrations run). Until then GetConnection() must not be called: on a
        // fresh install data\ does not exist yet, and opening the path either throws or
        // creates an empty kasir.db that breaks first-run detection on the next start.
        public static bool IsInitialized { get; private set; }

        private static readonly object ConnectionLock = new object();

        /// <summary>
        /// Makes the calling thread (the UI thread) the owner of the shared connection.
        /// Call once at startup so a background caller can never become the owner by
        /// reaching GetConnection() first. Without it the first caller becomes the owner.
        /// </summary>
        public static void BindToCurrentThread()
        {
            Interlocked.Exchange(ref _uiThreadId, Environment.CurrentManagedThreadId);
        }

        /// <summary>
        /// The shared UI-thread connection. Background code (timers, Task.Run) must use
        /// CreateConnection() and dispose it: SqliteConnection is not thread-safe, and a
        /// background query on this connection can run inside the UI's open transaction.
        /// Off-thread calls throw in every build, not just Debug.
        /// </summary>
        public static SqliteConnection GetConnection()
        {
            int current = Environment.CurrentManagedThreadId;
            int owner = Interlocked.CompareExchange(ref _uiThreadId, current, 0);
            if (owner != 0 && owner != current)
            {
                throw new InvalidOperationException(
                    "DbConnection.GetConnection() called from a background thread — use CreateConnection() instead.");
            }
            EnsureInitialized();

            lock (ConnectionLock)
            {
                if (_connection == null)
                {
                    _connection = new SqliteConnection(ConnectionString);
                }

                if (_connection.State != System.Data.ConnectionState.Open)
                {
                    _connection.Open();
                    ConfigurePragmas(_connection);
                    TryLoadFts5(_connection);
                }

                return _connection;
            }
        }

        public static SqliteConnection CreateConnection()
        {
            EnsureInitialized();
            var conn = new SqliteConnection(ConnectionString);
            conn.Open();
            ConfigurePragmas(conn);
            TryLoadFts5(conn);
            return conn;
        }

        // Opening kasir.db before InitializeDatabase() creates an empty file, which then
        // hides a fresh install from first-run detection (the cloud-import staging copy was
        // never moved into place). Fail loudly instead; background pollers check
        // IsInitialized first.
        private static void EnsureInitialized()
        {
            if (!IsInitialized)
            {
                throw new InvalidOperationException(
                    "Database not initialized yet — call InitializeDatabase() first.");
            }
        }

        public static bool IsFreshInstall()
        {
            if (!Directory.Exists(DbDirectory)) return true;
            return IsFreshDatabaseFile(DbPath);
        }

        /// <summary>
        /// True when the file is missing, empty, or a SQLite file with no tables (e.g. an
        /// empty kasir.db created by an early connection in v2.9.1 and older).
        /// </summary>
        public static bool IsFreshDatabaseFile(string path)
        {
            if (!File.Exists(path) || new FileInfo(path).Length == 0) return true;
            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                };
                using (var conn = new SqliteConnection(csb.ToString()))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table'";
                        return Convert.ToInt64(cmd.ExecuteScalar()) == 0;
                    }
                }
            }
            catch (SqliteException)
            {
                // Not readable as SQLite: let validation report it as corrupt.
                return false;
            }
        }

        // Removes a table-less kasir.db and its -wal/-shm so first-run can put the real
        // database in place without stale WAL files next to it.
        private static void DeleteEmptyDatabaseFiles()
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { DbPath, DbPath + "-wal", DbPath + "-shm", DbPath + "-journal" })
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        public static void InitializeDatabase()
        {
            if (!Directory.Exists(DbDirectory))
            {
                Directory.CreateDirectory(DbDirectory);
            }

            bool isFresh = IsFreshDatabaseFile(DbPath);

            if (isFresh)
            {
                DeleteEmptyDatabaseFiles();
                HandleFirstRun();
            }
            else
            {
                var validation = Kasir.Data.DatabaseValidator.Validate(DbPath);
                if (!validation.IsValid)
                {
                    throw new DatabaseCorruptException(validation.Errors);
                }
            }

            using (var conn = new SqliteConnection(ConnectionString))
            {
                conn.Open();
                ConfigurePragmas(conn);
                TryLoadFts5(conn);

                // Run pending schema migrations (for existing and imported databases)
                MigrationRunner.Run(conn);

                // WP-05: an emergency purchasing unlock lasts only until the app
                // restarts. Never blocks startup: the screens read a missing or bad
                // value as locked anyway.
                try
                {
                    new Kasir.Services.PurchasingLockService(conn).ReengageOnStartup();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Purchasing lock re-engage failed: " + ex.Message);
                }
            }

            IsInitialized = true;
        }

        private static void HandleFirstRun()
        {
            if (FirstRunHandler == null)
            {
                throw new InvalidOperationException(
                    "DbConnection.FirstRunHandler must be set before InitializeDatabase() on a fresh install.");
            }

            FirstRunResult result = FirstRunHandler();
            if (result == null || string.IsNullOrEmpty(result.Choice))
            {
                Environment.Exit(0);
                return;
            }

            if (string.Equals(result.Choice, "seed", StringComparison.OrdinalIgnoreCase))
            {
                CreateFromEmbeddedSchema();
            }
            else if (string.Equals(result.Choice, "import", StringComparison.OrdinalIgnoreCase))
            {
                var validation = Kasir.Data.DatabaseValidator.Validate(
                    result.ImportPath, runIntegrityCheck: true);
                if (!validation.IsValid)
                {
                    throw new DatabaseCorruptException(validation.Errors);
                }
                File.Copy(result.ImportPath, DbPath, overwrite: true);
            }
            else
            {
                Environment.Exit(0);
            }
        }

        private static void CreateFromEmbeddedSchema()
        {
            using (var conn = new SqliteConnection(ConnectionString))
            {
                conn.Open();
                ConfigurePragmas(conn);
                TryLoadFts5(conn);

                string schema = ReadEmbeddedSchema();
                ExecuteSchema(conn, schema);
                SeedDefaultData(conn);
            }
        }

        private static void ConfigurePragmas(SqliteConnection conn)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode=WAL;";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "PRAGMA busy_timeout=5000;";
                cmd.ExecuteNonQuery();

                // FULL, not NORMAL: under WAL, NORMAL skips the WAL fsync on commit, so a
                // sale committed just before a power cut can vanish and the receipt
                // counter rolls back with it (the next sale reissues the same number).
                cmd.CommandText = "PRAGMA synchronous=FULL;";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "PRAGMA foreign_keys=ON;";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "PRAGMA cache_size=-2000;";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "PRAGMA temp_store=MEMORY;";
                cmd.ExecuteNonQuery();
            }
        }

        private static void TryLoadFts5(SqliteConnection conn)
        {
            // FTS5 is compiled into SQLitePCLRaw.bundle_e_sqlite3 — no extension loading needed
        }

        private static string ReadEmbeddedSchema()
        {
            var assembly = Assembly.GetExecutingAssembly();
            string resourceName = "Kasir.Data.Schema.sql";

            using (var stream = assembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException(
                        "Embedded resource not found: " + resourceName);
                }

                using (var reader = new StreamReader(stream))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        private static void ExecuteSchema(SqliteConnection conn, string schema)
        {
            // Split on semicolons to handle multi-statement schema
            // But we need to be careful with triggers that contain semicolons
            // So execute the entire schema as one command
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = schema;
                cmd.ExecuteNonQuery();
            }
        }

        // Seeds the data a register needs to be usable: roles, the default SM login,
        // base config, the misc "Barang Tanpa Kode" product and counter prefixes.
        // Idempotent (UPSERT roles, INSERT OR IGNORE the rest). Used for fresh installs
        // and for cloud snapshots, which carry no users/roles/config/counters.
        public static void SeedDefaultData(SqliteConnection conn)
        {
            using (var txn = conn.BeginTransaction())
            {
                using (var cmd = conn.CreateCommand())
                {
                    // Seed roles — UPSERT to update permissions on existing DBs
                    cmd.CommandText = @"
                        INSERT INTO roles (id, name, permissions) VALUES
                        (1, 'admin', '[""*""]'),
                        (2, 'supervisor', '[""pos"",""master"",""master.department"",""master.supplier"",""master.product"",""master.credit_card"",""master.price_change"",""master.stock_opname"",""transaction"",""transaction.purchase"",""transaction.sales"",""transaction.return"",""transaction.transfer"",""transaction.stock_out"",""reports"",""reports.sales"",""reports.purchase"",""reports.stock"",""reports.master"",""inventory"",""accounting"",""bank"",""utility.backup"",""utility.printer""]'),
                        (3, 'cashier', '[""pos"",""transaction.sales"",""reports.sales""]')
                        ON CONFLICT(id) DO UPDATE SET permissions = excluded.permissions;";
                    cmd.ExecuteNonQuery();

                    // Seed default user (username SM, password 74121, BCrypt cost 10)
                    // Pre-computed hash so we don't need BCrypt dependency at init time.
                    // NOTE: This is a development/first-run seed credential. Change immediately
                    // in production by editing the user's password via Admin > User Management.
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO users (id, username, password_hash, password_salt, display_name, alias, role_id, is_active)
                        VALUES (1, 'SM', '$2a$10$NY6KtUrBIR4TrEXaYB/do.3q4.2hQPBZmoFDYqRcf2hxdpnsdvlY.', '', 'Sinar Makmur', 'SM', 1, 1);";
                    cmd.ExecuteNonQuery();

                    // Generate cryptographically random HMAC key for this installation
                    byte[] hmacKeyBytes = new byte[32];
                    RandomNumberGenerator.Fill(hmacKeyBytes);
                    string hmacKey = Convert.ToBase64String(hmacKeyBytes);

                    // Seed config
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO config (key, value, description) VALUES
                        ('register_id', '01', 'This register machine ID'),
                        ('schema_version', '1', 'Database schema version'),
                        ('store_name', 'TOKO SINAR MAKMUR', 'Store name for receipts'),
                        ('store_address', 'JL PULAU BATAM NO. 26', 'Store address for receipts'),
                        ('store_tagline', 'ALAT LISTRIK & KEBUTUHAN SEHARI-HARI', 'Store tagline for receipts'),
                        ('store_brand', 'Semoga Berbahagia', 'Brand name for receipts'),
                        ('store_footer', 'Sadhu Sadhu Sadhu', 'Footer text for receipts'),
                        ('printer_name', 'EPSON TM-U220 Receipt', 'Receipt printer name'),
                        ('sync_enabled', 'false', 'Enable multi-register sync'),
                        ('sync_role', 'hub', 'Sync role: hub or slave'),
                        ('sync_hub_share', '\\\\KASIR01\\kasir\\sync', 'UNC path to sync share'),
                        ('sync_hmac_key', @hmacKey, 'HMAC-SHA256 key for sync and update signing'),
                        ('update_auto_check', 'false', 'Auto-check for updates after login'),
                        ('last_update_check', '', 'Timestamp of last update check'),
                        ('purchasing_locked', 'true', 'When true, POS purchasing is disabled; use dashboard instead');";
                    cmd.Parameters.AddWithValue("@hmacKey", hmacKey);
                    cmd.ExecuteNonQuery();

                    // Seed "Barang Tanpa Kode" reserved product for misc-item sales flow.
                    // Users trigger this row by entering product code "1" in the POS.
                    // dept_code 100 = DLL so GL posting routes miscellaneous revenue correctly.
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO products
                          (product_code, dept_code, name, status, unit, price, buying_price, cost_price)
                        VALUES
                          ('1', '100', 'Barang Tanpa Kode', 'A', 'PCS', 0, 0, 0);";
                    cmd.ExecuteNonQuery();

                    // Seed counter prefixes to avoid race on first use
                    cmd.CommandText = @"
                        INSERT OR IGNORE INTO counters (prefix, register_id, current_value, format) VALUES
                        ('KLR', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('OMS', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('BPB', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('MSK', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('RMS', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('TRM', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('OPN', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('OTM', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('UMH', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('KMS', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('KKL', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('BMS', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}'),
                        ('BKL', '01', 0, '{prefix}-{REG}-{YYMM}-{SEQ:04d}');";
                    cmd.ExecuteNonQuery();
                }

                txn.Commit();
            }
        }

        // Seeds defaults when the database has no active login or no roles (e.g. a cloud
        // snapshot). Returns true when seeding ran, i.e. the default SM login now exists.
        public static bool SeedDefaultsIfNoLogin(SqliteConnection conn)
        {
            long activeUsers, roles;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM users WHERE is_active = 1";
                activeUsers = (long)cmd.ExecuteScalar();
                cmd.CommandText = "SELECT COUNT(*) FROM roles";
                roles = (long)cmd.ExecuteScalar();
            }
            if (activeUsers > 0 && roles > 0) return false;
            SeedDefaultData(conn);
            return true;
        }

        // Writes config register_id (the "01" part of document numbers like
        // KLR-01-2601-0001). Overwrites the NULL placeholder Schema.sql seeds.
        public static void SetRegisterId(SqliteConnection conn, string registerId)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"INSERT INTO config (key, value, description)
                                    VALUES ('register_id', @reg, 'This register machine ID')
                                    ON CONFLICT(key) DO UPDATE SET value = excluded.value";
                cmd.Parameters.AddWithValue("@reg", registerId);
                cmd.ExecuteNonQuery();
            }
        }

        // Pairing returns the dashboard slot ("KLR-01"); config register_id stores only
        // the number ("01"). Accepts either form; returns null when no digits are found.
        public static string NormalizeRegisterId(string pairedRegisterId)
        {
            if (string.IsNullOrWhiteSpace(pairedRegisterId)) return null;
            string s = pairedRegisterId.Trim();
            int end = s.Length;
            int start = end;
            while (start > 0 && char.IsDigit(s[start - 1])) start--;
            if (start == end) return null;
            string digits = s.Substring(start, end - start);
            return digits.Length == 1 ? "0" + digits : digits;
        }

        public static void CloseConnection()
        {
            lock (ConnectionLock)
            {
                if (_connection != null)
                {
                    if (_connection.State != System.Data.ConnectionState.Closed)
                    {
                        _connection.Close();
                    }
                    _connection.Dispose();
                    _connection = null;
                }
            }
        }
    }
}
