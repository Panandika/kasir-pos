using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Health;
using Kasir.Data.Repositories;
using Kasir.Sync;
using Kasir.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Hosting
{
    public sealed class CloudUploadHostOptions
    {
        // The till's kasir.db. Must exist (a missing file is never created here).
        public string DbPath { get; set; }

        // Where the uploader writes its log (the POS has no console). null = no log file.
        public string LogPath { get; set; }

        // Test seams. Defaults: the in-app cloud credentials (CloudSyncCredentialStore, DPAPI)
        // and the real services.
        public Func<string> ConnectionStringProvider { get; set; }
        public Action<IServiceCollection> ConfigureServices { get; set; }
        public Action<CloudSyncConfig> ConfigureConfig { get; set; }

        // Seconds between alive beats (default one minute); tests shorten it.
        public TimeSpan? AliveInterval { get; set; }
    }

    // The cloud uploader (CloudSyncWorker + the services of Program.AddWorkerServices) hosted
    // inside the POS process. OFF unless config key cloud_upload_enabled (SyncConfig) is "true" or
    // "1", the same switch that turns on the extra behaviour of the standalone worker. It is read
    // at start: ON starts the uploader only at the next start of the POS. Turned OFF while the POS
    // runs, the worker sees it at its next tick, logs that it stops and ends cleanly (it is not
    // restarted until the POS is). When OFF, or when it is ON but the till has no cloud
    // credentials, nothing is started: no connection, no thread.
    //
    // Started from a background thread, never the UI thread. It uses its own SQLite connection
    // (busy_timeout 5 s, synchronous=FULL, see Program.OpenKasirDb) so the sale screen's
    // connection is never shared or blocked, and its own Postgres connections. A failing tick is
    // caught by UploadLoop, whatever the switch says or whether it can be read. StartAsync and
    // StopAsync never throw.
    //
    // Next to the worker runs the alive signal (AliveSignalService): once a minute, on its own
    // loop, connections and sink, it tells the website the till is alive and what is unsent. It
    // lives and dies with the same switch. ReportCleanCloseAsync sends the "closed on purpose"
    // beat, after one last bounded upload pass of the worker when something is unsent;
    // RequestStop and StopAsync only end the loops and are NOT a clean close.
    //
    // A start that fails (a locked database at boot, credentials that cannot be read yet) is tried
    // again by StartWithRetryAsync; "off", "no cloud credentials" and a configuration error are
    // answers, not failures, and are not retried.
    public sealed class CloudUploadHost
    {
        private ServiceProvider _provider;
        private List<IHostedService> _services = new List<IHostedService>();
        private AliveSignalService _alive;

        private CloudUploadHost(string status)
        {
            Status = status;
        }

        public bool IsRunning => _provider != null;

        // "running", or why nothing was started ("off", "no cloud credentials", ...).
        public string Status { get; private set; }

        // The start itself broke (as opposed to being declined): worth trying again.
        public bool StartFailed => Status != null && Status.StartsWith("start failed", StringComparison.Ordinal);

        // Between attempts of StartWithRetryAsync; the last wait repeats.
        private static readonly TimeSpan[] DefaultStartBackoff =
        {
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)
        };

        // StartAsync, and again after a wait for as long as the start itself fails. Ends with the
        // first answer that is not a failure, or, when ct is cancelled, with the last failed host.
        // Never throws.
        public static async Task<CloudUploadHost> StartWithRetryAsync(CloudUploadHostOptions options,
            IReadOnlyList<TimeSpan> backoff = null, CancellationToken ct = default)
        {
            backoff = backoff == null || backoff.Count == 0 ? DefaultStartBackoff : backoff;
            string alreadyLogged = null;
            for (int attempt = 0; ; attempt++)
            {
                var host = await StartAttemptAsync(options, ct: default, alreadyLogged).ConfigureAwait(false);
                if (!host.StartFailed || ct.IsCancellationRequested) return host;
                alreadyLogged = host.Status;
                try { await Task.Delay(backoff[Math.Min(attempt, backoff.Count - 1)], ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return host; }
            }
        }

        // The in-app cloud credentials as a connection string, "" when this till has none (no file:
        // nothing to retry). A file that is there but cannot be read right now (the protected store,
        // a file another program holds) is not "no credentials": it throws, the start fails, and
        // StartWithRetryAsync tries again.
        internal static string CredentialsConnectionString() =>
            CredentialsConnectionString(
                Kasir.Security.CloudSyncCredentialStore.TryLoad,
                () => System.IO.File.Exists(Kasir.Security.CloudSyncCredentialStore.FilePath)
                    || System.IO.File.Exists(Kasir.Security.CloudSyncCredentialStore.LegacyPlaintextPath));

        // The store is read once: what that one read says decides, so a read that fails and a second
        // one that would have worked cannot turn "cannot read it right now" into "no credentials".
        internal static string CredentialsConnectionString(Func<Kasir.Security.CloudSyncCreds> load, Func<bool> credentialsFilePresent)
        {
            var creds = load();
            string connection = Program.ConnectionFromCreds(creds);
            if (connection.Length > 0) return connection;
            if (creds == null && credentialsFilePresent())
                throw new System.IO.IOException("the cloud credentials file is there but cannot be read right now");
            return "";
        }

        public static Task<CloudUploadHost> StartAsync(CloudUploadHostOptions options, CancellationToken ct = default) =>
            StartAttemptAsync(options, ct, alreadyLogged: null);

        // alreadyLogged: the status of the failed attempt before this one. The same failure again
        // is not logged again (a start that can never succeed is tried every five minutes for as
        // long as the program runs); a different one is.
        private static async Task<CloudUploadHost> StartAttemptAsync(CloudUploadHostOptions options, CancellationToken ct, string alreadyLogged)
        {
            ILogger logger = null;
            ServiceProvider provider = null;
            try
            {
                if (options == null || string.IsNullOrWhiteSpace(options.DbPath) || !System.IO.File.Exists(options.DbPath))
                    return new CloudUploadHost("no database");

                bool enabled;
                using (var conn = Program.OpenKasirDb(options.DbPath))
                    enabled = SyncConfig.IsCloudUploadEnabled(new ConfigRepository(conn));
                if (!enabled) return new CloudUploadHost("off");

                var fileLog = new FileLoggerProvider(options.LogPath);
                logger = fileLog.CreateLogger("Kasir.CloudSync.CloudUpload");

                string connectionString = (options.ConnectionStringProvider ?? CredentialsConnectionString)();
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    logger.LogWarning(
                        "{Key} is on but this till has no cloud credentials (Admin > Cloud setup): the uploader is not started",
                        SyncConfig.CloudUploadEnabledKey);
                    return new CloudUploadHost("no cloud credentials");
                }

                var cfg = new CloudSyncConfig
                {
                    SupabaseConnectionString = connectionString,
                    KasirDbPath = options.DbPath
                };
                options.ConfigureConfig?.Invoke(cfg);
                var configError = Program.ValidateWorkerConfig(cfg);
                if (configError != null)
                {
                    logger.LogError("Cloud upload not started: {Error}", configError);
                    return new CloudUploadHost("config: " + configError);
                }
                StoreTimeZone.Configure(cfg.StoreTimeZone);

                var services = new ServiceCollection();
                services.AddOptions();
                services.AddLogging(b =>
                {
                    b.ClearProviders();
                    b.SetMinimumLevel(LogLevel.Information);
                    b.AddProvider(fileLog);
                });
                services.Configure<CloudSyncConfig>(c =>
                {
                    c.SupabaseConnectionString = cfg.SupabaseConnectionString;
                    c.KasirDbPath = cfg.KasirDbPath;
                    c.PollIntervalSeconds = cfg.PollIntervalSeconds;
                    c.BatchSize = cfg.BatchSize;
                    c.OutboxTables = cfg.OutboxTables;
                    c.PushBatchSize = cfg.PushBatchSize;
                    c.PushMaxBatchesPerTick = cfg.PushMaxBatchesPerTick;
                    c.PullEnabled = cfg.PullEnabled;
                    c.PullBatchSize = cfg.PullBatchSize;
                    c.StoreTimeZone = cfg.StoreTimeZone;
                });
                Program.AddWorkerServices(services);

                // The alive signal: nothing shared with the worker (its own connection per beat, its
                // own Postgres connection). Registered before the test seam so a test can replace
                // the sink.
                var outboxTables = cfg.OutboxTableList();
                services.AddSingleton<IAliveSink>(sp => new PostgresAliveSink(cfg.SupabaseConnectionString));
                services.AddSingleton(sp => new AliveSignalService(
                    sp.GetRequiredService<IAliveSink>(),
                    new AliveStateReader(options.DbPath, outboxTables, logger).Read,
                    logger,
                    options.AliveInterval,
                    null,
                    null,
                    AppVersion.Current));
                services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<AliveSignalService>());

                options.ConfigureServices?.Invoke(services);

                provider = services.BuildServiceProvider();
                var hosted = provider.GetServices<IHostedService>().ToList();
                var alive = hosted.OfType<AliveSignalService>().FirstOrDefault();
                foreach (var service in hosted)
                {
                    if (service is CloudSyncWorker worker)
                    {
                        worker.RunsInsideThePos = true;
                        // The close makes one last upload pass through the worker, never beside its own.
                        if (alive != null) alive.DrainBeforeClose = worker.DrainAsync;
                    }
                    await service.StartAsync(ct).ConfigureAwait(false);
                }
                logger.LogInformation("Cloud upload started inside the POS (db {Db})", options.DbPath);
                return new CloudUploadHost("running")
                {
                    _provider = provider,
                    _services = hosted,
                    _alive = alive
                };
            }
            catch (Exception ex)
            {
                string status = "start failed: " + ex.Message;
                // Failing before the log was opened (the database, say) is logged all the same.
                if (status != alreadyLogged)
                {
                    try { (logger ?? new FileLoggerProvider(options?.LogPath).CreateLogger("Kasir.CloudSync.CloudUpload")).LogError(ex, "Cloud upload could not be started"); } catch { }
                }
                try { provider?.Dispose(); } catch { }
                return new CloudUploadHost(status);
            }
        }

        // Tells the website the till was closed on purpose (the POS closing, Windows shutting down):
        // one last alive beat marked "closed cleanly", at most `bound` in all (the beat in progress
        // is cancelled, the counts are read once more, the beat is sent). Only the first call does
        // anything. True = it reached the website; false = nothing was sent (the switch is off, the
        // website could not be reached in time, or it was already reported). Never throws.
        public async Task<bool> ReportCleanCloseAsync(TimeSpan bound)
        {
            var alive = _alive;
            if (alive == null) return false;
            try { return await alive.CloseAsync(bound).ConfigureAwait(false); }
            catch { return false; }
        }

        // The same for a caller that cannot await (the closing window's OnClosed, the UI thread):
        // waits at most the bound plus half a second, whatever the network does. Never throws.
        public bool ReportCleanClose(TimeSpan bound)
        {
            try
            {
                var task = Task.Run(() => ReportCleanCloseAsync(bound));
                return task.Wait(bound + TimeSpan.FromMilliseconds(500)) && task.Result;
            }
            catch
            {
                return false;
            }
        }

        // Tells the worker to stop and returns at once; nothing is awaited or disposed. For the
        // POS closing: the process may end before the worker has noticed, which is safe (one cloud
        // transaction per sale, the local mark only after the commit, everything re-sendable;
        // see the RUNBOOK). Never throws.
        public void RequestStop()
        {
            var services = _services;
            foreach (var service in services)
            {
                try { _ = service.StopAsync(new CancellationToken(true)); }
                catch { /* closing the till must not depend on the uploader */ }
            }
        }

        // Ask the worker to stop and wait up to the timeout. Never throws.
        public async Task StopAsync(TimeSpan timeout)
        {
            var provider = _provider;
            if (provider == null) return;
            _provider = null;
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                foreach (var service in _services)
                    await service.StopAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Closing the till must not depend on the uploader stopping politely.
            }
            try { provider.Dispose(); } catch { }
            Status = "stopped";
        }
    }
}
