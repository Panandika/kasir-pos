using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Kasir.Utils;

namespace Kasir.Hardware
{
    // One unit of printer work. Work runs on a thread of its own, so it must only touch the
    // device: everything it needs (bytes, printer object) is prepared by the caller.
    //   Reference     the receipt number (or a short label such as "Laci" / "Tes").
    //   Bound         the most the job may take; after that it is given up on.
    //   ShowInFooter  a real sale receipt: its result is the "last print" shown to the cashier.
    //   Target        the port or printer name the work writes to. A job that was given up on
    //                 holds up later jobs for the same target only, so a frozen printer does not
    //                 block another one chosen in the settings afterwards. Null means "not
    //                 known": such a job is held up by any stuck job and holds up all others.
    //   UsesDevice    false for work that touches no printer at all (a receipt that could not
    //                 be built, only its failure is recorded): never held up by a stuck printer.
    public sealed class PrintJob
    {
        public PrintJob(string reference, Func<PrintOutcome> work, TimeSpan bound, bool showInFooter,
            string target = null, bool usesDevice = true)
        {
            Reference = reference;
            Work = work;
            Bound = bound;
            ShowInFooter = showInFooter;
            Target = target;
            UsesDevice = usesDevice;
        }

        public string Reference { get; }
        public Func<PrintOutcome> Work { get; }
        public TimeSpan Bound { get; }
        public bool ShowInFooter { get; }
        public string Target { get; }
        public bool UsesDevice { get; }
    }

    // All printer work (sale receipts with their drawer kick, manual drawer opens, test prints,
    // status probes) goes through one first-in-first-out worker, whatever the printer kind:
    //   - jobs never overlap, so two sessions can never fight over one port or one device file;
    //   - jobs finish in the order they were queued, and a job's result is recorded before the
    //     next job starts, so an older result can never overwrite a newer one;
    //   - a job that hangs (a port or driver that never returns) is given up on after its bound:
    //     the job is recorded as "printer tidak menjawab" and the worker moves on. The stuck call
    //     cannot be cancelled, so it is left running on its own background thread, and until it
    //     returns, every new job for the same printer fails at once (StillStuck: nothing was
    //     sent, so it is definite) instead of starting a second thread: at most one stuck thread
    //     ever exists per printer, and a device that more than one writer can open (a device
    //     file, the Windows spooler) never gets two. A different printer, chosen in the settings
    //     afterwards, is not held up. When the stuck call finally returns, printing resumes;
    //     its late result is discarded.
    //   - every receipt shown as "Mencetak..." is completed exactly once, whatever happens to
    //     the job or the queue, so the footer can never stay on "Mencetak..." for ever.
    // Enqueueing never blocks and never throws.
    public sealed class PrintQueue : IDisposable
    {
        public static PrintQueue Current { get; } =
            new PrintQueue(LastPrintStatus.Current, message => CrashLog.WriteMessage("Print", message));

        private sealed class Entry
        {
            public PrintJob Job;
            public TaskCompletionSource<PrintOutcome> Done;
        }

        private readonly LastPrintStatus _status;
        private readonly Action<string> _log;
        private readonly BlockingCollection<Entry> _queue = new BlockingCollection<Entry>();
        private readonly object _gate = new object();
        private Thread _worker;
        private int _outstanding;
        private bool _disposed;

        // The most and least a job may be given. A bound from a caller is clamped into this
        // range: zero or less would give up on a job at once (or wait for ever), and an
        // enormous one would never give up.
        public static readonly TimeSpan MinimumBound = TimeSpan.FromMilliseconds(100);
        public static readonly TimeSpan MaximumBound = TimeSpan.FromMinutes(10);

        // Jobs that were given up on, one per target: each is signalled when its stuck thread
        // returns. Only the worker thread reads or writes this list.
        private readonly List<StuckJob> _stuck = new List<StuckJob>();

        private sealed class StuckJob
        {
            public string Target;
            public ManualResetEventSlim Returned;
        }

        public PrintQueue(LastPrintStatus status, Action<string> log)
        {
            _status = status ?? throw new ArgumentNullException(nameof(status));
            _log = log ?? (_ => { });
        }

        public Task<PrintOutcome> Enqueue(PrintJob job)
        {
            bool shown = false;     // "Mencetak..." was switched on for this job
            bool accepted = false;  // the job is in the queue: the worker will complete it
            try
            {
                if (job == null || job.Work == null)
                    return Task.FromResult(PrintOutcome.Failed(PrintFailure.Other, "Pekerjaan cetak kosong"));

                var entry = new Entry
                {
                    Job = job,
                    Done = new TaskCompletionSource<PrintOutcome>(TaskCreationOptions.RunContinuationsAsynchronously)
                };

                // Shown before the job can possibly be taken by the worker (which completes it),
                // and outside the lock: a screen update never runs while the queue is locked.
                if (job.ShowInFooter)
                {
                    Safely(() => _status.BeginPending());
                    shown = true;
                }

                // Taking the job in and counting it happen under the lock Dispose takes before it
                // stops the queue accepting work: a job is either refused here or accepted, and an
                // accepted job is always completed by the worker.
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        EnsureWorker();
                        _outstanding++;
                        try
                        {
                            _queue.Add(entry);
                        }
                        catch (Exception)
                        {
                            _outstanding--;
                            Monitor.PulseAll(_gate);
                            throw;
                        }
                        accepted = true;
                    }
                }

                if (accepted) return entry.Done.Task;

                if (shown) Safely(() => _status.CompletePending(null));
                return Task.FromResult(PrintOutcome.Failed(PrintFailure.Other, "Antrian cetak sudah ditutup").ForReceipt(job.Reference));
            }
            catch (Exception ex)
            {
                if (shown && !accepted) Safely(() => _status.CompletePending(null));
                return Task.FromResult(PrintOutcome.FailedBy(ex));
            }
        }

        // Waits until everything queued so far has finished, or until max has passed. False
        // when work was still going on. Never throws. For app exit: wait a little, then leave.
        public bool WaitForIdle(TimeSpan max)
        {
            try
            {
                // A stopwatch, not the wall clock: setting the clock back must not extend the wait.
                var waited = Stopwatch.StartNew();
                lock (_gate)
                {
                    while (_outstanding > 0)
                    {
                        var left = max - waited.Elapsed;
                        if (left <= TimeSpan.Zero) return false;
                        Monitor.Wait(_gate, left);
                    }
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                try { _queue.CompleteAdding(); } catch (Exception) { }
            }
        }

        private void EnsureWorker()
        {
            if (_worker != null) return;
            // Kept only once it started: a thread whose Start threw must be tried again.
            var worker = new Thread(WorkerLoop) { IsBackground = true, Name = "PrintQueue" };
            worker.Start();
            _worker = worker;
        }

        private void WorkerLoop()
        {
            foreach (var entry in _queue.GetConsumingEnumerable())
            {
                PrintOutcome outcome = null;
                try
                {
                    outcome = RunWithBound(entry.Job);
                }
                catch (Exception ex)
                {
                    outcome = PrintOutcome.FailedBy(ex, bytesMayHaveLeft: true).ForReceipt(entry.Job.Reference);
                }
                finally
                {
                    // Once for every entry taken from the queue, however the job went: the
                    // outcome is recorded (which ends its "Mencetak..."), the caller is told,
                    // and the job stops counting as outstanding.
                    outcome ??= PrintOutcome.Failed(PrintFailure.Other, "Pekerjaan cetak tidak selesai", bytesMayHaveLeft: true).ForReceipt(entry.Job.Reference);
                    Finish(entry.Job, outcome);
                    entry.Done.TrySetResult(outcome);
                    lock (_gate)
                    {
                        _outstanding--;
                        Monitor.PulseAll(_gate);
                    }
                }
            }
        }

        // Runs the work on its own background thread and waits for it at most its bound.
        private PrintOutcome RunWithBound(PrintJob job)
        {
            if (job.UsesDevice && IsHeldUpByAStuckJob(job.Target))
                // Never started, so nothing was sent: a definite outcome, not an unknown one.
                return PrintOutcome.Failed(PrintFailure.StillStuck,
                    "Printer masih macet dari pekerjaan sebelumnya (" + (job.Target ?? "?") + "); pekerjaan ini tidak dikirim")
                    .ForReceipt(job.Reference);

            TimeSpan bound = job.Bound < MinimumBound ? MinimumBound : job.Bound > MaximumBound ? MaximumBound : job.Bound;
            PrintOutcome result = null;
            Exception error = null;
            var finished = new ManualResetEventSlim(false);
            try
            {
                var thread = new Thread(() =>
                {
                    try { result = job.Work(); }
                    catch (Exception ex) { error = ex; }
                    finally { finished.Set(); }
                })
                { IsBackground = true, Name = "PrintJob" };
                thread.Start();
            }
            catch (Exception ex)
            {
                // The work never started: nothing was sent.
                return PrintOutcome.FailedBy(ex).ForReceipt(job.Reference);
            }

            if (!finished.Wait(bound))
            {
                _stuck.Add(new StuckJob { Target = job.Target, Returned = finished });
                return PrintOutcome.Failed(PrintFailure.NotResponding,
                    "Printer tidak menjawab dalam " + (int)bound.TotalSeconds + " detik; pekerjaan ditinggalkan")
                    .ForReceipt(job.Reference);
            }

            // The work started, so an exception out of it says nothing about how far it got.
            if (error != null)
                return PrintOutcome.FailedBy(error, bytesMayHaveLeft: true).ForReceipt(job.Reference);
            if (result == null)
                return PrintOutcome.Failed(PrintFailure.Other, "Pekerjaan cetak tidak memberi hasil", bytesMayHaveLeft: true).ForReceipt(job.Reference);
            return result.ForReceipt(job.Reference);
        }

        // True while a job for the same printer (or a job of unknown target) that was given up
        // on has not returned yet. Stuck jobs that have returned are forgotten here.
        private bool IsHeldUpByAStuckJob(string target)
        {
            _stuck.RemoveAll(s => s.Returned.IsSet);
            foreach (var stuck in _stuck)
                if (SameTarget(stuck.Target, target)) return true;
            return false;
        }

        // Unknown (null or empty) targets count as the same as any other: when in doubt, one
        // writer at a time. The same device written another way ("COM3", "COM3:", "\\.\COM3",
        // " com3 ") is still one device.
        private static bool SameTarget(string a, string b)
        {
            string x = FileRawPrinter.NormalizeDeviceName(a);
            string y = FileRawPrinter.NormalizeDeviceName(b);
            return x.Length == 0 || y.Length == 0 || string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
        }

        private void Finish(PrintJob job, PrintOutcome outcome)
        {
            if (!job.ShowInFooter) return;

            if (outcome.IsProblem)
                Safely(() => _log(DescribeForLog(job, outcome)));
            Safely(() => _status.CompletePending(outcome));
        }

        private static string DescribeForLog(PrintJob job, PrintOutcome outcome)
        {
            string line = $"Struk {job.Reference}: {outcome.Kind}/{outcome.Failure} - {PrintOutcome.FailureReason(outcome.Failure)}";
            return string.IsNullOrEmpty(outcome.Detail) ? line : line + " (" + outcome.Detail + ")";
        }

        private static void Safely(Action action)
        {
            try { action(); } catch (Exception) { /* a log or a screen update must never stop the queue */ }
        }
    }
}
