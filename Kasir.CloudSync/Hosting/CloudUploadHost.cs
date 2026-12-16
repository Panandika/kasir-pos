using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kasir.Data.Repositories;
using Kasir.Sync;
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
    public sealed class CloudUploadHost
    {
        private ServiceProvider _provider;
        private List<IHostedService> _services = new List<IHostedService>();

        private CloudUploadHost(string status)
        {
            Status = status;
        }

        public bool IsRunning => _provider != null;

        // "running", or why nothing was started ("off", "no cloud credentials", ...).
        public string Status { get; private set; }

        public static async Task<CloudUploadHost> StartAsync(CloudUploadHostOptions options, CancellationToken ct = default)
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

                string connectionString = (options.ConnectionStringProvider ?? Program.TryBuildConnFromCredsJson)();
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
                options.ConfigureServices?.Invoke(services);

                provider = services.BuildServiceProvider();
                var hosted = provider.GetServices<IHostedService>().ToList();
                foreach (var service in hosted)
                {
                    if (service is CloudSyncWorker worker) worker.RunsInsideThePos = true;
                    await service.StartAsync(ct).ConfigureAwait(false);
                }
                logger.LogInformation("Cloud upload started inside the POS (db {Db})", options.DbPath);
                return new CloudUploadHost("running") { _provider = provider, _services = hosted };
            }
            catch (Exception ex)
            {
                try { logger?.LogError(ex, "Cloud upload could not be started"); } catch { }
                try { provider?.Dispose(); } catch { }
                return new CloudUploadHost("start failed: " + ex.Message);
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
