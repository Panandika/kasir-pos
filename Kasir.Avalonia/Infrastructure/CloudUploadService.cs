using System;
using System.IO;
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
/// end first, which loses nothing: see the RUNBOOK). The one thing closing does wait for, and only
/// a few seconds at most, is one last upload attempt of what is unsent followed by telling the
/// website the till was closed on purpose (ReportCleanClose).
/// </summary>
public static class CloudUploadService
{
    // The longest closing the POS (or Windows shutting down) waits to tell the website. It covers
    // one last upload attempt of what is unsent AND the closing beat together; a slow or dead link
    // costs the closing this much and no more, and the website then sees a till that went quiet,
    // which is true as far as it can tell.
    private static readonly TimeSpan CleanCloseBound = TimeSpan.FromSeconds(3);

    private static readonly CloudUploadLifecycle Lifecycle = new(CleanCloseBound);

    /// <summary>
    /// Call once the database is initialized. Returns at once. A start that fails (a locked
    /// database at boot, credentials that cannot be read yet) is tried again after a wait.
    /// </summary>
    public static void StartInBackground()
    {
        _ = Lifecycle.StartInBackground(new CloudUploadHostOptions
        {
            DbPath = DbConnection.DatabasePath,
            LogPath = Path.Combine(AppContext.BaseDirectory, "logs", "cloud-upload.log")
        }, onError: ex => CrashLog.Write("CloudUploadService.Start", ex));
    }

    /// <summary>
    /// Tells the website the till is being closed on purpose (the POS exiting, Windows shutting down
    /// or logging off). Waits at most a few seconds, once (later calls do nothing), and never throws.
    /// Does nothing when the uploader is not running (switch off, no credentials); when it is not
    /// up yet it is told as soon as it is.
    /// </summary>
    public static void ReportCleanClose() => Lifecycle.ReportCleanClose();

    /// <summary>Signals the uploader to stop and returns at once; it does not wait for it.</summary>
    public static void RequestStop() => Lifecycle.RequestStop();
}
