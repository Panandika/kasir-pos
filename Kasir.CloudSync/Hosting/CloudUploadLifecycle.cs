using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kasir.CloudSync.Hosting
{
    // What the POS does with the hosted uploader over one run: start it in the background (again
    // after a wait if the start itself fails), tell the website about a clean close, stop it. The
    // POS can be told to close or stop before the uploader is up (a start that is still being
    // retried); a close that came first is reported as soon as the uploader is there, before it is
    // stopped, and a stop ends the retries. Every method returns at once or waits at most the
    // close bound, and none throws.
    public sealed class CloudUploadLifecycle
    {
        private readonly object _gate = new object();
        private readonly CancellationTokenSource _retries = new CancellationTokenSource();
        private readonly TimeSpan _closeBound;
        private CloudUploadHost _host;
        private bool _stopRequested;
        private bool _closeRequested;

        public CloudUploadLifecycle(TimeSpan closeBound)
        {
            _closeBound = closeBound;
        }

        // The uploader once it has answered (running or declined); null while it has not.
        public CloudUploadHost Host
        {
            get { lock (_gate) return _host; }
        }

        // Returns at once with the task that ends when the start has answered. A failure of the
        // start is handed to onError and never thrown.
        public Task StartInBackground(CloudUploadHostOptions options, IReadOnlyList<TimeSpan> backoff = null, Action<Exception> onError = null)
        {
            return Task.Run(async () =>
            {
                try
                {
                    var host = await CloudUploadHost.StartWithRetryAsync(options, backoff, _retries.Token).ConfigureAwait(false);

                    bool stopNow, closeNow;
                    lock (_gate)
                    {
                        _host = host;
                        stopNow = _stopRequested;
                        closeNow = _closeRequested;
                    }
                    if (closeNow) await host.ReportCleanCloseAsync(_closeBound).ConfigureAwait(false);
                    if (stopNow) host.RequestStop();
                }
                catch (Exception ex)
                {
                    try { onError?.Invoke(ex); } catch { }
                }
            });
        }

        // The POS is being closed on purpose. Waits at most the close bound; does nothing when the
        // uploader is not up (it is told as soon as it is, if the POS is still there).
        public void ReportCleanClose()
        {
            try
            {
                CloudUploadHost host;
                lock (_gate)
                {
                    _closeRequested = true;
                    host = _host;
                }
                host?.ReportCleanClose(_closeBound);
            }
            catch
            {
                // Closing the till must not depend on this.
            }
        }

        // Stops the uploader (or the retries of its start) and returns at once; nothing is awaited.
        public void RequestStop()
        {
            CloudUploadHost host;
            lock (_gate)
            {
                _stopRequested = true;
                host = _host;
            }
            try { _retries.Cancel(); } catch (ObjectDisposedException) { }
            host?.RequestStop();
        }
    }
}
