using System;
using System.IO;
using System.Threading.Tasks;
using Kasir.CloudSync.Hosting;
using Kasir.Data;
using Kasir.Utils;

namespace Kasir.Avalonia.Infrastructure;

/// <summary>
/// Runs the cloud uploader (Kasir.CloudSync's worker) inside the POS process. OFF unless the
/// config row <c>cloud_upload_enabled</c> is "true" or "1" (no screen for it: set it in the
/// config table, takes effect at the next start of the POS), and not started without cloud
/// credentials. Everything happens on a background thread and nothing is thrown to the caller:
/// the sale screen never waits for, or hears from, the uploader. Its log is logs\cloud-upload.log.
/// Closing the POS only signals the uploader to stop; it does not wait for it (the process may
/// end first, which loses nothing: see the RUNBOOK).
/// </summary>
public static class CloudUploadService
{
    private static readonly object Gate = new();
    private static CloudUploadHost? _host;
    private static bool _stopRequested;

    /// <summary>Call once the database is initialized. Returns at once.</summary>
    public static void StartInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var host = await CloudUploadHost.StartAsync(new CloudUploadHostOptions
                {
                    DbPath = DbConnection.DatabasePath,
                    LogPath = Path.Combine(AppContext.BaseDirectory, "logs", "cloud-upload.log")
                }).ConfigureAwait(false);

                bool stopNow;
                lock (Gate)
                {
                    _host = host;
                    stopNow = _stopRequested;
                }
                if (stopNow) host.RequestStop();
            }
            catch (Exception ex)
            {
                CrashLog.Write("CloudUploadService.Start", ex);
            }
        });
    }

    /// <summary>Signals the uploader to stop and returns at once; it does not wait for it.</summary>
    public static void RequestStop()
    {
        CloudUploadHost? host;
        lock (Gate)
        {
            _stopRequested = true;
            host = _host;
        }
        host?.RequestStop();
    }
}
