using System;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Hosting;
using Kasir.CloudSync.Outbox;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Reconcile;
using Kasir.CloudSync.Sinks;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kasir.CloudSync
{
    // Kasir.CloudSync entry point. The hosted worker pushes POS data to the
    // Supabase mirror every tick (WP-02): OutboxRouter for sync_queue tables in the
    // push scope (sales), then WatermarkPusher for stock_movements and shifts, then
    // PullService applies dashboard pos_stock_requests to kasir.db (WP-04).
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            // --initial-load runs the Phase C bulk loader and exits.
            // The hosted-service run loop is for steady-state operation.
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--initial-load")
                {
                    return await RunInitialLoadAsync(args).ConfigureAwait(false);
                }
                if (args[i] == "--build-snapshot")
                {
                    return await RunBuildSnapshotAsync(args).ConfigureAwait(false);
                }
            }

            using var host = Host.CreateDefaultBuilder(args)
                .ConfigureAppConfiguration((ctx, cfg) =>
                {
                    cfg.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);
                    cfg.AddEnvironmentVariables(prefix: "KASIR_CLOUDSYNC_");
                    cfg.AddCommandLine(args);

                    // Fallback: read the in-app creds written by
                    // CloudSyncSetupView (LocalAppData/Kasir/cloudsync.dat, encrypted).
                    // Lowest priority — only fills CloudSync:SupabaseConnectionString
                    // if no other source provided one.
                    var credsConn = TryBuildConnFromCredsJson();
                    if (!string.IsNullOrWhiteSpace(credsConn))
                    {
                        var built = cfg.Build();
                        if (string.IsNullOrWhiteSpace(built["CloudSync:SupabaseConnectionString"]))
                        {
                            cfg.AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string>
                            {
                                ["CloudSync:SupabaseConnectionString"] = credsConn,
                            });
                        }
                    }
                })
                .ConfigureServices((ctx, services) =>
                {
                    services.Configure<CloudSyncConfig>(
                        ctx.Configuration.GetSection(CloudSyncConfig.SectionName));
                    AddWorkerServices(services);
                })
                .ConfigureLogging(logging =>
                {
                    logging.AddSimpleConsole(opts =>
                    {
                        opts.SingleLine = true;
                        opts.TimestampFormat = "HH:mm:ss ";
                    });
                })
                .Build();

            // Fail fast with a clear message instead of a DI exception at first tick.
            var cfgValue = host.Services.GetRequiredService<IOptions<CloudSyncConfig>>().Value;
            var configError = ValidateWorkerConfig(cfgValue);
            if (configError != null)
            {
                await Console.Error.WriteLineAsync("CloudSync worker not started: " + configError).ConfigureAwait(false);
                return 78; // EX_CONFIG
            }
            StoreTimeZone.Configure(cfgValue.StoreTimeZone);

            try
            {
                await host.RunAsync().ConfigureAwait(false);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FATAL: {ex}");
                return 1;
            }
        }

        // DI graph for the steady-state worker (WP-02 task 0). Singletons: one SQLite
        // connection to the hub's kasir.db shared by every step (the worker ticks
        // sequentially), one Npgsql-backed sink.
        internal static void AddWorkerServices(IServiceCollection services)
        {
            services.AddSingleton(sp =>
                OpenKasirDb(sp.GetRequiredService<IOptions<CloudSyncConfig>>().Value.KasirDbPath));
            services.AddSingleton(sp => new SyncQueueRepository(sp.GetRequiredService<SqliteConnection>()));
            services.AddSingleton(sp =>
                new GenericSink(sp.GetRequiredService<IOptions<CloudSyncConfig>>().Value.SupabaseConnectionString));
            services.AddSingleton<IMirrorSink>(sp => sp.GetRequiredService<GenericSink>());
            services.AddSingleton(sp => new OutboxRouter(
                sp.GetRequiredService<SqliteConnection>(),
                sp.GetRequiredService<SyncQueueRepository>(),
                sp.GetRequiredService<IMirrorSink>(),
                sp.GetRequiredService<ILogger<OutboxRouter>>(),
                sp.GetRequiredService<IOptions<CloudSyncConfig>>().Value.OutboxTableList()));
            services.AddSingleton(sp => new WatermarkPusher(
                sp.GetRequiredService<SqliteConnection>(),
                sp.GetRequiredService<IMirrorSink>(),
                sp.GetRequiredService<ILogger<WatermarkPusher>>()));
            services.AddSingleton<ICloudCounterSource>(sp =>
                new PostgresCloudCounterSource(sp.GetRequiredService<IOptions<CloudSyncConfig>>().Value.SupabaseConnectionString));
            services.AddSingleton(sp => new CloudCounterReconciler(
                sp.GetRequiredService<SqliteConnection>(),
                sp.GetRequiredService<ICloudCounterSource>(),
                sp.GetRequiredService<ILogger<CloudCounterReconciler>>()));
            services.AddSingleton<IPosRequestSource>(sp =>
                new PostgresPosRequestSource(sp.GetRequiredService<IOptions<CloudSyncConfig>>().Value.SupabaseConnectionString));
            services.AddSingleton<IPullService>(sp =>
            {
                var cfg = sp.GetRequiredService<IOptions<CloudSyncConfig>>().Value;
                if (!cfg.PullEnabled) return new NoOpPullService();
                return new PullService(
                    sp.GetRequiredService<SqliteConnection>(),
                    sp.GetRequiredService<IPosRequestSource>(),
                    sp.GetRequiredService<ILogger<PullService>>(),
                    cfg.PullBatchSize);
            });
            services.AddHostedService<CloudSyncWorker>();
        }

        // null when the worker can run; otherwise what is missing.
        internal static string ValidateWorkerConfig(CloudSyncConfig cfg)
        {
            if (cfg == null) return "missing CloudSync configuration section";
            if (string.IsNullOrWhiteSpace(cfg.SupabaseConnectionString))
                return "CloudSync:SupabaseConnectionString is not set (appsettings.json, KASIR_CLOUDSYNC_ env, or the in-app cloud setup)";
            if (string.IsNullOrWhiteSpace(cfg.KasirDbPath))
                return "CloudSync:KasirDbPath is not set (path to the hub's kasir.db)";
            if (!System.IO.File.Exists(cfg.KasirDbPath))
                return "CloudSync:KasirDbPath does not exist: " + cfg.KasirDbPath;
            if (cfg.BatchSize <= 0 || cfg.PushBatchSize <= 0 || cfg.PushMaxBatchesPerTick <= 0 || cfg.PullBatchSize <= 0)
                return "CloudSync:BatchSize, PushBatchSize, PushMaxBatchesPerTick and PullBatchSize must be > 0";
            if (!string.IsNullOrWhiteSpace(cfg.StoreTimeZone) && !StoreTimeZone.TryResolve(cfg.StoreTimeZone, out _))
                return "CloudSync:StoreTimeZone '" + cfg.StoreTimeZone + "' is not a known time zone without DST (e.g. Asia/Makassar)";
            return null;
        }

        // Read-write (the watermarks and cloud_synced flags live in kasir.db) but never
        // creates the file. The POS writes the same DB concurrently (WAL), so wait on a
        // lock instead of failing the tick.
        internal static SqliteConnection OpenKasirDb(string path)
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                DefaultTimeout = 30
            };
            var conn = new SqliteConnection(csb.ToString());
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout = 5000;";
                cmd.ExecuteNonQuery();
                // Same durability as DbConnection.ConfigurePragmas: this connection writes
                // the push watermarks, queue flags and pulled stock movements.
                cmd.CommandText = "PRAGMA synchronous=FULL;";
                cmd.ExecuteNonQuery();
            }
            return conn;
        }

        internal static async Task<int> RunInitialLoadAsync(string[] args)
        {
        var cfgBuilder = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables(prefix: "KASIR_CLOUDSYNC_")
            .AddCommandLine(args);
        var configuration = cfgBuilder.Build();
        var conn = configuration["CloudSync:SupabaseConnectionString"]
                   ?? Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_SUPABASE");
        if (string.IsNullOrWhiteSpace(conn))
        {
            var fromCreds = TryBuildConnFromCredsJson();
            if (!string.IsNullOrWhiteSpace(fromCreds)) conn = fromCreds;
        }
        var dbPath = configuration["CloudSync:KasirDbPath"]
                   ?? Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_DBPATH");
        if (string.IsNullOrWhiteSpace(conn) || string.IsNullOrWhiteSpace(dbPath))
        {
            await Console.Error.WriteLineAsync(
                "--initial-load requires CloudSync:SupabaseConnectionString and CloudSync:KasirDbPath (or KASIR_CLOUDSYNC_SUPABASE / KASIR_CLOUDSYNC_DBPATH env vars)");
            return 64; // EX_USAGE
        }

        string storeTz = configuration["CloudSync:StoreTimeZone"];
        if (!string.IsNullOrWhiteSpace(storeTz) && !StoreTimeZone.TryResolve(storeTz, out _))
        {
            await Console.Error.WriteLineAsync(
                "--initial-load: CloudSync:StoreTimeZone '" + storeTz + "' is not a known time zone without DST (e.g. Asia/Makassar)");
            return 64; // EX_USAGE
        }
        StoreTimeZone.Configure(storeTz);

        using var loggerFactory = LoggerFactory.Create(b =>
            b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; }));
        var log = loggerFactory.CreateLogger<Loader.InitialLoader>();

        await using var sqlite = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        await sqlite.OpenAsync().ConfigureAwait(false);

            var loader = new Loader.InitialLoader(sqlite, conn, log)
            {
                SkipOrphans = HasFlag(args, "--skip-orphans"),
                SkipConstraints = HasFlag(args, "--skip-constraints")
            };
            var result = await loader.RunAsync(CancellationToken.None).ConfigureAwait(false);
            return result.Mismatches == 0 ? 0 : 1;
        }

        // --build-snapshot: build a register snapshot from the cloud mirror and (with
        // --upload / --process-pending) publish it to Storage + snapshot_metadata.
        // Used by .github/workflows/snapshot-fallback.yml when no in-store hub exists.
        internal static async Task<int> RunBuildSnapshotAsync(string[] args)
        {
            var opts = Snapshot.SnapshotPublisher.ParseArgs(args, Environment.GetEnvironmentVariable, out var error);
            if (opts == null)
            {
                await Console.Error.WriteLineAsync("--build-snapshot: " + error).ConfigureAwait(false);
                await Console.Error.WriteLineAsync(
                    "usage: --build-snapshot --connection-string <pg> [--output <path>] " +
                    "[--upload --supabase-url <url> --service-role-key <key>] " +
                    "[--process-pending | --request-id <uuid>] [--trigger manual|auto_stale|gha_fallback] " +
                    "[--max-upload-mb <n> (default 50, 0 = no limit)] " +
                    "[--no-compress] [--brotli-quality <0-11> (default 9)]")
                    .ConfigureAwait(false);
                return 64; // EX_USAGE
            }

            void Log(string m) => Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} [snapshot] {m}");
            try
            {
                return await Snapshot.SnapshotPublisher.RunAsync(opts, Log, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"{DateTime.UtcNow:HH:mm:ss} [snapshot] FATAL: {ex}").ConfigureAwait(false);
                return 1;
            }
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (var a in args)
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Reads the in-app creds written by CloudSyncSetupView through
        // Kasir.Security.CloudSyncCredentialStore (LocalAppData/Kasir/cloudsync.dat,
        // DPAPI CurrentUser on Windows; ~/Library/Application Support/Kasir/cloudsync.dat
        // 0600 on macOS; an old plaintext cloudsync.json is migrated on first read)
        // and builds a Postgres connection string. Returns "" if the creds are
        // absent, unreadable (e.g. worker runs as a different Windows user than the
        // POS — DPAPI CurrentUser), or have empty fields. Used as the lowest-priority
        // config source so the in-app setup screen can configure the worker without
        // touching appsettings.json.
        internal static string TryBuildConnFromCredsJson()
        {
            try
            {
                return ConnectionFromCreds(Kasir.Security.CloudSyncCredentialStore.TryLoad());
            }
            catch
            {
                return "";
            }
        }

        // "" when there are no credentials or a field is empty.
        internal static string ConnectionFromCreds(Kasir.Security.CloudSyncCreds c)
        {
            if (c == null) return "";
            var host = c.Host ?? "";
            var db = c.Database ?? "";
            var user = c.Username ?? "";
            var pwd = c.Password ?? "";
            var port = c.Port;
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(db)
                || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pwd))
                return "";
            return $"Host={host};Port={port};Database={db};Username={user};Password={pwd};SslMode=Require";
        }
    }

    // Steady-state worker. Each tick runs the push and pull steps in order; a
    // failing step is logged and does not stop the later ones (a Supabase hiccup on
    // sales must not hold back stock_movements). Any failure counts toward the
    // BackoffPolicy so an outage does not hammer the connection budget.
    //
    // Step 0 safety: before any cloud step the till's counters are reconciled with what
    // the cloud already holds (CloudCounterReconciler) at start and after every failed tick
    // (a possible disconnect). Until one reconcile has succeeded in this process NOTHING
    // reaches the cloud and no request is pulled: a restored till with stale counters
    // would otherwise push reissued receipt numbers over real sales. The reconciler
    // reports why it has not succeeded (SucceededSinceStart / LastError / LastErrorIsPermanent).
    // The gate is per register id: if register_id changes under the running worker the gate
    // closes again until a reconcile for the NEW id has succeeded (CoversCurrentRegister).
    //
    // After the first success a LATER failed reconcile does not hold the tick
    // back, it only fails it so the backoff applies. Counters only ever move up and were
    // already raised to what the cloud held at the last success; anything pushed since is
    // our own, and the sales upload guard still protects the cloud's sales if a number was
    // somehow reissued. Holding every push back after a transient outage would only
    // stall the till.
    internal class CloudSyncWorker : BackgroundService
    {
        private readonly ILogger<CloudSyncWorker> _logger;
        private readonly CloudSyncConfig _cfg;
        private readonly OutboxRouter _outboxRouter;
        private readonly WatermarkPusher _watermarkPusher;
        private readonly IPullService _pullService;
        private readonly CloudCounterReconciler _reconciler;
        private bool _reconcileDue = true;

        // One pass at a time: the loop's tick and DrainAsync (the last attempt before the till
        // closes) share the worker's SQLite connection and its state, so they take turns.
        private readonly SemaphoreSlim _tickGate = new SemaphoreSlim(1, 1);

        public CloudSyncWorker(
            ILogger<CloudSyncWorker> logger,
            IOptions<CloudSyncConfig> options,
            OutboxRouter outboxRouter,
            WatermarkPusher watermarkPusher,
            IPullService pullService,
            CloudCounterReconciler reconciler)
        {
            _logger = logger;
            _cfg = options?.Value ?? new CloudSyncConfig();
            _outboxRouter = outboxRouter;
            _watermarkPusher = watermarkPusher;
            _pullService = pullService;
            _reconciler = reconciler;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("CloudSync worker started (outbox tables: {Tables})",
                _outboxRouter.AllowedTables == null ? "*" : string.Join(",", _outboxRouter.AllowedTables));
            // UploadLoop logs a failed tick, backs off (at most a minute) and goes on; only a stop
            // request ends it. A register_id that is not a number cannot fix itself: it waits the
            // long calm interval instead of failing every minute. A tick that THROWS is survived
            // only with the cloud upload switch on; off, it ends the worker as it always did.
            // Inside the POS (RunsInsideThePos) a throwing tick is always survived, and the loop
            // ends cleanly, with a log line, once the switch is read as off.
            _switchLastKnown = RunsInsideThePos;
            await UploadLoop.RunAsync(
                GatedTickAsync,
                () => _reconciler.LastErrorIsPermanent && !_reconciler.CoversCurrentRegister,
                _cfg.PollIntervalSeconds,
                _logger,
                stoppingToken,
                surviveTickException: RunsInsideThePos ? () => true : CloudUploadSwitchOn,
                stopWhen: RunsInsideThePos ? SwitchWasTurnedOff : (Func<bool>)null).ConfigureAwait(false);
            _logger.LogInformation("CloudSync worker stopped cleanly");
        }

        private async Task<bool> GatedTickAsync(CancellationToken ct)
        {
            await _tickGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await TickAsync(ct).ConfigureAwait(false); }
            finally { _tickGate.Release(); }
        }

        // One extra pass of the tick for the POS closing: waits for the pass in progress (if any),
        // then runs one of its own, both only as long as the token allows. True = every step of that
        // pass succeeded. Never throws: a cancelled or failing pass is "false", and whatever it left
        // unsent is sent from the next start (every step is re-sendable).
        internal async Task<bool> DrainAsync(CancellationToken ct)
        {
            try
            {
                await _tickGate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            try
            {
                return await TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The last upload pass before closing failed");
                return false;
            }
            finally
            {
                _tickGate.Release();
            }
        }

        // True when this worker runs inside the POS (CloudUploadHost sets it before the start;
        // the host only starts it with the switch on). False for the standalone worker.
        internal bool RunsInsideThePos { get; set; }

        private bool _switchLastKnown;
        private bool _switchUnreadableLogged;

        // The cloud upload switch as last read. A read that fails (a SQLite lock beyond its
        // timeout) keeps the last known value instead of throwing into the loop: the decision to
        // survive a throwing tick must not depend on a fresh read that can throw as well.
        private bool CloudUploadSwitchOn()
        {
            try
            {
                _switchLastKnown = _watermarkPusher.CloudUploadEnabled;
                _switchUnreadableLogged = false;
            }
            catch (Exception ex)
            {
                if (!_switchUnreadableLogged)
                    _logger.LogWarning(ex, "Reading {Key} failed; carrying on with its last known value ({Value})",
                        Kasir.Sync.SyncConfig.CloudUploadEnabledKey, _switchLastKnown ? "on" : "off");
                _switchUnreadableLogged = true;
            }
            return _switchLastKnown;
        }

        private bool SwitchWasTurnedOff()
        {
            if (CloudUploadSwitchOn()) return false;
            _logger.LogWarning(
                "{Key} was turned off: the uploader inside the POS stops now. Turn it on and restart the POS to start it again",
                Kasir.Sync.SyncConfig.CloudUploadEnabledKey);
            return true;
        }

        // One pass: reconcile (when due) -> outbox -> stock_movements -> shifts -> pull.
        // True when every step succeeded.
        internal virtual async Task<bool> TickAsync(CancellationToken ct)
        {
            bool ok = true;

            // Also due when register_id changed since the last successful reconcile (re-pair
            // under a running worker): the new register has not been checked against the cloud.
            if (!_reconciler.CoversCurrentRegister) _reconcileDue = true;

            if (_reconcileDue)
            {
                if (await _reconciler.ReconcileAsync(ct).ConfigureAwait(false))
                {
                    _reconcileDue = false;
                }
                else
                {
                    ok = false;
                    if (!_reconciler.CoversCurrentRegister)
                    {
                        // The reconciler has already logged why (a permanent error, a person
                        // has to fix register_id, is logged at Error with its own wording).
                        _logger.LogWarning("Counters not reconciled with the cloud yet ({Error}): no push or pull this tick",
                            _reconciler.LastError);
                        return false;
                    }
                }
            }

            ok &= await RunStepsAsync(ct).ConfigureAwait(false);

            // A failed tick may mean the link dropped: reconcile again before the next pushes.
            if (!ok) _reconcileDue = true;
            return ok;
        }

        private async Task<bool> RunStepsAsync(CancellationToken ct)
        {
            bool ok = true;

            try
            {
                // A sale the upload guard refuses is not a failed tick: the router logs it
                // (count, once per change) and asks it again on its own 10-minute schedule.
                // Failing the tick would slow every push and trigger a reconcile for a
                // problem a person has to look at.
                await _outboxRouter.TickAsync(_cfg.BatchSize, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ok = false;
                _logger.LogError(ex, "Outbox push step failed");
            }

            ok &= await PushAsync(WatermarkPusher.StockMovementsTable, WatermarkPusher.StockMovementsWatermarkKey, ct)
                .ConfigureAwait(false);
            // Rows issued while register_id was present but invalid: their own read position.
            ok &= await PushAsync(WatermarkPusher.StockMovementsTable, WatermarkPusher.StockMovementsUnregisteredWatermarkKey, ct)
                .ConfigureAwait(false);
            // Movements the till wrote for website requests (ids >= 5e9: receipts, returns, counts):
            // only with cloud_upload_enabled AND cloud_push_dashboard_movements on.
            if (_watermarkPusher.DashboardMovementPushEnabled)
                ok &= await PushAsync(WatermarkPusher.StockMovementsTable, WatermarkPusher.StockMovementsDashboardWatermarkKey, ct)
                    .ConfigureAwait(false);
            ok &= await PushAsync(WatermarkPusher.ShiftsTable, WatermarkPusher.ShiftsWatermarkKey, ct)
                .ConfigureAwait(false);

            // Stock lines and shifts the cloud refused earlier (cloud_upload_enabled only): asked
            // again, then re-keyed when the cloud really holds a different row. The re-keyed row
            // goes up in the NEXT tick's pass.
            if (_watermarkPusher.CloudUploadEnabled)
            {
                try
                {
                    var resolution = await _watermarkPusher.ResolveConflictsAsync(ct).ConfigureAwait(false);
                    if (resolution.Failed) ok = false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    ok = false;
                    _logger.LogError(ex, "Conflict resolution step failed");
                }
            }

            try
            {
                await _pullService.TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                ok = false;
                _logger.LogError(ex, "Pull step failed");
            }

            return ok;
        }

        private async Task<bool> PushAsync(string table, string key, CancellationToken ct)
        {
            try
            {
                var r = await _watermarkPusher.DrainAsync(table, key, _cfg.PushBatchSize, _cfg.PushMaxBatchesPerTick, ct)
                    .ConfigureAwait(false);
                return !r.Failed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // e.g. SQLite busy beyond the timeout; the watermark is unchanged.
                _logger.LogError(ex, "{Table} push step failed", table);
                return false;
            }
        }
    }
}
