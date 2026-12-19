using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Health;
using Kasir.CloudSync.Hosting;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Reconcile;
using Kasir.CloudSync.Sinks;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Hosting
{
    // The uploader hosted inside the POS: OFF by default, never started without credentials,
    // ticks when ON, and a failing first tick does not stop it. A real database FILE, because the
    // host opens the till's kasir.db by path on its own connection.
    [TestFixture]
    public class CloudUploadHostTests
    {
        private string _dir;
        private string _dbPath;
        private string _logPath;
        private SqliteConnection _till; // the "sale screen" connection
        private readonly List<CloudUploadHost> _started = new List<CloudUploadHost>();
        private RecordingAliveSink _alive;

        // Stands in for the website's alive endpoint: nothing leaves the machine.
        private sealed class RecordingAliveSink : IAliveSink
        {
            private readonly object _lock = new object();
            private readonly List<AliveReport> _reports = new List<AliveReport>();
            public Func<AliveReport, CancellationToken, Task> Behaviour = (r, ct) => Task.CompletedTask;
            public List<AliveReport> Reports { get { lock (_lock) return _reports.ToList(); } }
            public async Task<AliveAck> SendAsync(AliveReport report, CancellationToken ct)
            {
                lock (_lock) _reports.Add(report);
                await Behaviour(report, ct).ConfigureAwait(false);
                return AliveAck.Accepted;
            }
        }

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 12, 16, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-8);
        }

        [SetUp]
        public void SetUp()
        {
            _alive = new RecordingAliveSink();
            _dir = Path.Combine(Path.GetTempPath(), "kasir-cloudupload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _dbPath = Path.Combine(_dir, "kasir.db");
            _logPath = Path.Combine(_dir, "logs", "cloud-upload.log");
            _till = TestDb.CreateFile(_dbPath);
            new ConfigRepository(_till).Set("register_id", "01");
            new ProductRepository(_till).InsertFromSystem(new Product
            {
                ProductCode = "P001", Name = "LAMPU 10W", Price = 2500000, CostPrice = 1800000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
        }

        [TearDown]
        public async Task TearDown()
        {
            foreach (var host in _started) await host.StopAsync(TimeSpan.FromSeconds(5));
            _till?.Close();
            _till?.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_dir, true); } catch { /* temp folder; best effort */ }
        }

        private void SetEnabled(string value) => new ConfigRepository(_till).Set(Kasir.Sync.SyncConfig.CloudUploadEnabledKey, value);

        private string Sell()
        {
            var sales = new SalesService(_till, new FixedClock());
            sales.SetCashier("ADM", 1);
            sales.AddItem("P001", 2);
            return sales.CompleteSale(100000000, 0, 0, "", "", "").JournalNo;
        }

        private sealed class Probe
        {
            public int CredentialReads;
            public int ServiceConfigurations;
        }

        private CloudUploadHostOptions Options(Probe probe, InMemoryMirrorSink sink, string connection = "Host=fake",
            IPullService pull = null, FakeCloudCounterSource counters = null) => new CloudUploadHostOptions
        {
            DbPath = _dbPath,
            LogPath = _logPath,
            ConnectionStringProvider = () => { probe.CredentialReads++; return connection; },
            ConfigureConfig = c => c.PollIntervalSeconds = 1,
            AliveInterval = TimeSpan.FromMilliseconds(100),
            ConfigureServices = services =>
            {
                probe.ServiceConfigurations++;
                services.AddSingleton<IAliveSink>(_alive);
                // Fakes in place of Supabase: nothing leaves the machine.
                services.AddSingleton<IMirrorSink>(sink);
                services.AddSingleton<ICloudCounterSource>(counters ?? new FakeCloudCounterSource());
                services.AddSingleton<IPullService>(pull ?? new NoOpPullService());
            }
        };

        private async Task<CloudUploadHost> Start(CloudUploadHostOptions options)
        {
            var host = await CloudUploadHost.StartAsync(options);
            _started.Add(host);
            return host;
        }

        private string LogText()
        {
            try
            {
                using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            }
            catch (IOException) { return ""; }
        }

        private static async Task<bool> WaitFor(Func<bool> condition, int seconds = 20)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                if (condition()) return true;
                await Task.Delay(50);
            }
            return condition();
        }

        [Test]
        public async Task KeyAbsent_IsOff_NothingIsStarted()
        {
            var probe = new Probe();

            var host = await Start(Options(probe, new InMemoryMirrorSink()));

            host.IsRunning.Should().BeFalse();
            host.Status.Should().Be("off");
            probe.CredentialReads.Should().Be(0, "off means off: the credentials are not even read");
            probe.ServiceConfigurations.Should().Be(0, "no services are built");
            File.Exists(_logPath).Should().BeFalse("and nothing is logged");
        }

        [TestCase("false")]
        [TestCase("0")]
        [TestCase("")]
        [TestCase("yes please")]
        public async Task AnythingButTrueOr1_IsOff(string value)
        {
            SetEnabled(value);
            var probe = new Probe();

            var host = await Start(Options(probe, new InMemoryMirrorSink()));

            host.IsRunning.Should().BeFalse();
            probe.ServiceConfigurations.Should().Be(0);
        }

        [Test]
        public async Task On_ButNoCloudCredentials_IsNotStarted_AndTheLogSaysWhy()
        {
            SetEnabled("true");
            var probe = new Probe();

            var host = await Start(Options(probe, new InMemoryMirrorSink(), connection: ""));

            host.IsRunning.Should().BeFalse();
            host.Status.Should().Be("no cloud credentials");
            probe.ServiceConfigurations.Should().Be(0, "no services are built without credentials");
            File.ReadAllText(_logPath).Should().Contain(Kasir.Sync.SyncConfig.CloudUploadEnabledKey).And.Contain("no cloud credentials");
        }

        [Test]
        public async Task On_WithAMissingDatabaseFile_IsNotStarted_AndTheFileIsNotCreated()
        {
            var options = Options(new Probe(), new InMemoryMirrorSink());
            options.DbPath = Path.Combine(_dir, "nothing-here", "kasir.db");

            var host = await Start(options);

            host.IsRunning.Should().BeFalse();
            File.Exists(options.DbPath).Should().BeFalse();
        }

        [TestCase("true")]
        [TestCase("TRUE")]
        [TestCase("1")]
        public async Task On_WithCredentials_Ticks_AndUploadsTheSale(string value)
        {
            SetEnabled(value);
            string journalNo = Sell();
            var sink = new InMemoryMirrorSink();

            var host = await Start(Options(new Probe(), sink));

            host.IsRunning.Should().BeTrue();
            (await WaitFor(() => sink.Table("sales").ContainsKey(journalNo))).Should().BeTrue("the worker ticked and shipped the sale");
            sink.Table("sale_items").Values.Count(l => (string)l["journal_no"] == journalNo).Should().Be(1);
            (await WaitFor(() => new SyncQueueRepository(_till).GetPendingCloud(10, new[] { "sales" }).Count == 0))
                .Should().BeTrue("and marked it sent");
        }

        private sealed class FailsOncePull : IPullService
        {
            public int Calls;
            public Task<int> TickAsync(CancellationToken ct)
            {
                if (Interlocked.Increment(ref Calls) == 1) throw new InvalidOperationException("pull down");
                return Task.FromResult(0);
            }
        }

        [Test]
        public async Task AFailingFirstTick_DoesNotStopTheWorker_ItKeepsTicking()
        {
            SetEnabled("true");
            var pull = new FailsOncePull();
            var counters = new FakeCloudCounterSource { Throw = true };

            var host = await Start(Options(new Probe(), new InMemoryMirrorSink(), pull: pull, counters: counters));

            host.IsRunning.Should().BeTrue();
            // The cloud was unreachable at first (reconcile fails), then comes back.
            (await WaitFor(() => counters.Calls.Count >= 1)).Should().BeTrue();
            counters.Throw = false;
            (await WaitFor(() => pull.Calls >= 2, seconds: 30)).Should().BeTrue("the loop outlived the failed tick");
            host.IsRunning.Should().BeTrue();
        }

        [Test]
        public async Task TheInAppUploader_ShipsTheDefaultOutboxTables_WhichIsTheScopeTheStatusBarCounts()
        {
            // CloudSyncStatusModel counts the unsent rows over `new CloudSyncConfig().OutboxTableList()`.
            // In the POS nothing else configures the uploader (ConfigureConfig is this test seam
            // only), so both sides are the default; this fails if the host ever ships another scope.
            SetEnabled("true");
            string shipped = null;
            var options = Options(new Probe(), new InMemoryMirrorSink());
            var seam = options.ConfigureConfig;
            options.ConfigureConfig = c => { shipped = c.OutboxTables; seam(c); };

            await Start(options);

            shipped.Should().Be(new CloudSyncConfig().OutboxTables).And.Be(CloudSyncConfig.DefaultOutboxTables);
        }

        [Test]
        public async Task TurningTheSwitchOffWhileRunning_EndsTheWorkerCleanly_AndTheLogSaysSo()
        {
            SetEnabled("true");
            var pull = new FailsOncePull();
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink(), pull: pull));
            (await WaitFor(() => pull.Calls >= 1)).Should().BeTrue("the worker is ticking");

            SetEnabled("false");

            (await WaitFor(() => LogText().Contains("CloudSync worker stopped cleanly"))).Should().BeTrue();
            var log = LogText();
            log.Should().Contain(Kasir.Sync.SyncConfig.CloudUploadEnabledKey + " was turned off");
            log.Should().NotContain("crashed").And.NotContain("Unhandled");
            await host.StopAsync(TimeSpan.FromSeconds(5)); // still safe afterwards
        }

        [Test]
        public async Task Stop_EndsTheWorker_AndNeverThrows()
        {
            SetEnabled("true");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));

            await host.StopAsync(TimeSpan.FromSeconds(5));
            await host.StopAsync(TimeSpan.FromSeconds(5)); // twice is fine

            host.IsRunning.Should().BeFalse();
            host.Status.Should().Be("stopped");
        }

        [Test]
        public async Task RequestStop_ReturnsAtOnce_AndTheWorkerEndsOnItsOwn()
        {
            SetEnabled("true");
            var pull = new FailsOncePull();
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink(), pull: pull));
            (await WaitFor(() => pull.Calls >= 1)).Should().BeTrue("the worker is ticking");

            var watch = System.Diagnostics.Stopwatch.StartNew();
            host.RequestStop();
            watch.Stop();

            watch.ElapsedMilliseconds.Should().BeLessThan(1000, "nothing is awaited");
            (await WaitFor(() => LogText().Contains("CloudSync worker stopped cleanly"))).Should().BeTrue("the worker saw the stop and ended");
            host.RequestStop(); // twice is fine
        }

        // ---------------- the alive signal (cutover step 4, design A9) ----------------

        [Test]
        public async Task On_TheAliveSignalIsSent_WithTheRegisterAndTheVersion()
        {
            SetEnabled("true");

            await Start(Options(new Probe(), new InMemoryMirrorSink()));

            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue("the alive signal starts with the uploader");
            var first = _alive.Reports[0];
            first.RegisterId.Should().Be("01");
            first.IsTest.Should().BeFalse();
            first.Closing.Should().BeFalse();
            first.AppVersion.Should().Be(AppVersion.Current);
        }

        [Test]
        public async Task Off_NoAliveSignalIsSent_AndNothingIsBuilt()
        {
            SetEnabled("false");
            var probe = new Probe();

            await Start(Options(probe, new InMemoryMirrorSink()));
            await Task.Delay(400);

            _alive.Reports.Should().BeEmpty();
            probe.ServiceConfigurations.Should().Be(0);
        }

        [Test]
        public async Task On_ButNoCloudCredentials_NoAliveSignalIsSent()
        {
            SetEnabled("true");

            await Start(Options(new Probe(), new InMemoryMirrorSink(), connection: ""));
            await Task.Delay(400);

            _alive.Reports.Should().BeEmpty();
        }

        [TestCase("99")]
        [TestCase("KLR-99")]
        public async Task TheTestTill_SaysItIsTheTestTill(string registerId)
        {
            new ConfigRepository(_till).Set("register_id", registerId);
            SetEnabled("true");

            await Start(Options(new Probe(), new InMemoryMirrorSink()));

            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();
            _alive.Reports[0].IsTest.Should().BeTrue();
            _alive.Reports[0].RegisterId.Should().Be("99");
        }

        [Test]
        public async Task TurningTheSwitchOffWhileRunning_StopsTheAliveSignalToo()
        {
            SetEnabled("true");
            await Start(Options(new Probe(), new InMemoryMirrorSink()));
            (await WaitFor(() => _alive.Reports.Count >= 2)).Should().BeTrue();

            SetEnabled("false");
            await Task.Delay(500);
            var count = _alive.Reports.Count;
            await Task.Delay(500);

            _alive.Reports.Count.Should().Be(count, "off means off: no more beats");
        }

        [Test]
        public async Task AFailingAliveSignal_DoesNotStopTheUploader()
        {
            SetEnabled("true");
            _alive.Behaviour = (r, ct) => throw new InvalidOperationException("the alive endpoint is down");
            string journalNo = Sell();
            var sink = new InMemoryMirrorSink();

            var host = await Start(Options(new Probe(), sink));

            (await WaitFor(() => _alive.Reports.Count >= 3)).Should().BeTrue("the signal keeps trying");
            (await WaitFor(() => sink.Table("sales").ContainsKey(journalNo))).Should().BeTrue("and the sale still goes");
            host.IsRunning.Should().BeTrue();
        }

        [Test]
        public async Task AHangingAliveSignal_DoesNotStopTheUploader_NorTheStop()
        {
            SetEnabled("true");
            _alive.Behaviour = (r, ct) => Task.Delay(Timeout.Infinite, ct);
            string journalNo = Sell();
            var sink = new InMemoryMirrorSink();

            var host = await Start(Options(new Probe(), sink));

            (await WaitFor(() => sink.Table("sales").ContainsKey(journalNo))).Should().BeTrue("a hung alive call does not hold up an upload");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await host.StopAsync(TimeSpan.FromSeconds(5));
            watch.ElapsedMilliseconds.Should().BeLessThan(3000);
        }

        [Test]
        public async Task ReportCleanClose_SendsOneClosingBeat_AndNothingAfterIt()
        {
            SetEnabled("true");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();

            var sent = await host.ReportCleanCloseAsync(TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(30));
            await host.ReportCleanCloseAsync(TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(30)); // twice is fine
            await Task.Delay(400);

            sent.Should().BeTrue();
            _alive.Reports.Count(r => r.Closing).Should().Be(1);
            _alive.Reports.Last().Closing.Should().BeTrue("no normal beat after the closing one");
        }

        [Test]
        public async Task ReportCleanClose_ForACallerThatCannotAwait_SendsTheBeat_AndWaitsAtMostTheBound()
        {
            SetEnabled("true");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();

            var sent = host.ReportCleanClose(TimeSpan.FromSeconds(3));

            sent.Should().BeTrue();
            _alive.Reports.Count(r => r.Closing).Should().Be(1);
        }

        [Test]
        public async Task ReportCleanClose_ForACallerThatCannotAwait_NeverBlocksLongerThanTheBound_WhenTheNetworkHangs()
        {
            SetEnabled("true");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();
            _alive.Behaviour = (r, ct) => Task.Delay(Timeout.Infinite, ct);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var sent = host.ReportCleanClose(TimeSpan.FromMilliseconds(600));
            watch.Stop();

            sent.Should().BeFalse();
            watch.ElapsedMilliseconds.Should().BeLessThan(2500, "closing the till must not wait on the network");
        }

        [Test]
        public async Task ReportCleanClose_OnTheUiThreadOfAnApp_DoesNotDeadlock()
        {
            // The caller is a UI thread with a single-threaded synchronization context that only
            // runs work when the thread itself is free: blocking it must still finish.
            SetEnabled("true");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();

            bool? sent = null;
            var thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new NeverRunsContext());
                sent = host.ReportCleanClose(TimeSpan.FromSeconds(3));
            });
            thread.Start();

            thread.Join(TimeSpan.FromSeconds(8)).Should().BeTrue("no deadlock");
            sent.Should().BeTrue();
        }

        private sealed class NeverRunsContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state) { /* a busy UI thread never gets to it */ }
        }

        [Test]
        public async Task RequestStop_IsNotACleanClose()
        {
            SetEnabled("true");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();

            host.RequestStop();
            await Task.Delay(500);

            _alive.Reports.Should().OnlyContain(r => !r.Closing);
        }

        [Test]
        public async Task ReportCleanClose_OnAHostThatIsOff_DoesNothing_AndNeverThrows()
        {
            SetEnabled("false");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));

            var sent = await host.ReportCleanCloseAsync(TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(30));

            sent.Should().BeFalse();
            _alive.Reports.Should().BeEmpty();
        }

        [Test]
        public async Task ReportCleanClose_WithTheSwitchTurnedOff_SendsNothing()
        {
            SetEnabled("true");
            var host = await Start(Options(new Probe(), new InMemoryMirrorSink()));
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();

            SetEnabled("false");
            var sent = await host.ReportCleanCloseAsync(TimeSpan.FromSeconds(2)).WaitAsync(TimeSpan.FromSeconds(30));

            sent.Should().BeFalse();
            _alive.Reports.Should().OnlyContain(r => !r.Closing);
        }

        // ---------------- the last upload attempt before the close ----------------

        private sealed class CountingPull : IPullService
        {
            public int Calls;
            public Task<int> TickAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(0);
            }
        }

        [Test]
        public async Task ReportCleanClose_UploadsWhatIsStillUnsent_First_AndTheClosingBeatSaysWhatIsLeft()
        {
            SetEnabled("true");
            var pull = new CountingPull();
            var sink = new InMemoryMirrorSink();
            var options = Options(new Probe(), sink, pull: pull);
            options.ConfigureConfig = c => c.PollIntervalSeconds = 3600; // the loop will not upload again by itself
            var host = await Start(options);
            (await WaitFor(() => pull.Calls >= 1)).Should().BeTrue("the first pass has finished");
            string journalNo = Sell();
            (await WaitFor(() => _alive.Reports.Any(r => r.Unsent > 0))).Should().BeTrue("a sale and its stock line are waiting");
            sink.Table("sales").Should().NotContainKey(journalNo);

            var sent = await host.ReportCleanCloseAsync(TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(30));

            sent.Should().BeTrue();
            sink.Table("sales").Keys.Should().Contain(journalNo, "the close made one last attempt to send it");
            var closing = _alive.Reports.Single(r => r.Closing);
            closing.Unsent.Should().Be(0, "counted after the attempt");
            pull.Calls.Should().Be(2, "one extra pass, not a second loop");
        }

        [Test]
        public async Task ReportCleanClose_WithNothingUnsent_RunsNoExtraPass()
        {
            SetEnabled("true");
            var pull = new CountingPull();
            var options = Options(new Probe(), new InMemoryMirrorSink(), pull: pull);
            options.ConfigureConfig = c => c.PollIntervalSeconds = 3600;
            var host = await Start(options);
            (await WaitFor(() => pull.Calls >= 1 && _alive.Reports.Count >= 1)).Should().BeTrue();

            (await host.ReportCleanCloseAsync(TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

            pull.Calls.Should().Be(1);
        }

        // ---------------- a start that fails is tried again ----------------

        private static readonly TimeSpan[] QuickBackoff = { TimeSpan.FromMilliseconds(20) };

        [Test]
        public async Task AStartThatFails_IsTriedAgain_AndTheUploaderComesUpWhenItWorks()
        {
            SetEnabled("true");
            var options = Options(new Probe(), new InMemoryMirrorSink());
            var configure = options.ConfigureServices;
            int attempts = 0;
            options.ConfigureServices = s =>
            {
                if (Interlocked.Increment(ref attempts) <= 2) throw new InvalidOperationException("credential store busy");
                configure(s);
            };

            var host = await CloudUploadHost.StartWithRetryAsync(options, QuickBackoff).WaitAsync(TimeSpan.FromSeconds(30));
            _started.Add(host);

            host.IsRunning.Should().BeTrue();
            attempts.Should().Be(3);
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue("the alive signal comes up with it");
            LogText().Should().Contain("could not be started").And.Contain("credential store busy");
        }

        [Test]
        public async Task ACredentialReadThatThrows_IsTriedAgain_AndTheUploaderComesUpWhenItCanRead()
        {
            SetEnabled("true");
            var options = Options(new Probe(), new InMemoryMirrorSink());
            int reads = 0;
            options.ConnectionStringProvider = () =>
            {
                if (Interlocked.Increment(ref reads) <= 2) throw new IOException("the credentials file is locked");
                return "Host=fake";
            };

            var host = await CloudUploadHost.StartWithRetryAsync(options, QuickBackoff).WaitAsync(TimeSpan.FromSeconds(30));
            _started.Add(host);

            host.IsRunning.Should().BeTrue();
            reads.Should().Be(3);
            LogText().Should().Contain("credentials file is locked");
        }

        // A file that can never be read is tried again for as long as the program runs; the log says
        // so once per streak, not every five minutes, and says again when the reason changes.
        [Test]
        public async Task AStartThatKeepsFailingTheSameWay_IsLoggedOnce_ButANewReasonIsLoggedToo()
        {
            SetEnabled("true");
            var options = Options(new Probe(), new InMemoryMirrorSink());
            int reads = 0;
            options.ConnectionStringProvider = () =>
            {
                int n = Interlocked.Increment(ref reads);
                if (n <= 4) throw new IOException("the credentials file is locked");
                if (n == 5) throw new IOException("the credentials file is damaged");
                return "Host=fake";
            };

            var host = await CloudUploadHost.StartWithRetryAsync(options, QuickBackoff).WaitAsync(TimeSpan.FromSeconds(30));
            _started.Add(host);

            host.IsRunning.Should().BeTrue();
            reads.Should().Be(6);
            var log = LogText();
            System.Text.RegularExpressions.Regex.Matches(log, "could not be started").Count.Should().Be(2, "once for the first reason, once for the next");
            System.Text.RegularExpressions.Regex.Matches(log, "is locked").Count.Should().Be(1);
            System.Text.RegularExpressions.Regex.Matches(log, "is damaged").Count.Should().Be(1);
        }

        [TestCase("false")]
        [TestCase("no credentials")]
        public async Task AStartThatIsOffOrHasNoCredentials_IsNotRetried(string why)
        {
            SetEnabled(why == "false" ? "false" : "true");
            var probe = new Probe();
            var options = Options(probe, new InMemoryMirrorSink(), connection: why == "false" ? "Host=fake" : "");

            var host = await CloudUploadHost.StartWithRetryAsync(options, QuickBackoff).WaitAsync(TimeSpan.FromSeconds(30));
            _started.Add(host);

            host.IsRunning.Should().BeFalse();
            host.Status.Should().NotStartWith("start failed");
            await Task.Delay(200);
            probe.CredentialReads.Should().Be(why == "false" ? 0 : 1, "no second attempt");
        }

        [Test]
        public async Task TheRetries_StopWhenAskedTo_AndReturnTheFailedHost()
        {
            SetEnabled("true");
            var options = Options(new Probe(), new InMemoryMirrorSink());
            using var cts = new CancellationTokenSource();
            int attempts = 0;
            options.ConfigureServices = s =>
            {
                if (Interlocked.Increment(ref attempts) == 2) cts.Cancel();
                throw new InvalidOperationException("still broken");
            };

            var host = await CloudUploadHost.StartWithRetryAsync(options, QuickBackoff, cts.Token).WaitAsync(TimeSpan.FromSeconds(30));

            host.IsRunning.Should().BeFalse();
            host.Status.Should().StartWith("start failed");
            attempts.Should().Be(2);
        }

        [Test]
        public async Task AStartThatFailsBeforeTheLogExists_IsStillLogged()
        {
            SetEnabled("true");
            var options = Options(new Probe(), new InMemoryMirrorSink());
            var notADatabase = Path.Combine(_dir, "garbage.db");
            File.WriteAllText(notADatabase, "this is not a sqlite file at all");
            options.DbPath = notADatabase;

            var host = await CloudUploadHost.StartAsync(options);

            host.Status.Should().StartWith("start failed");
            LogText().Should().Contain("could not be started");
        }

        // ---------------- the lifecycle the POS drives ----------------

        [Test]
        public async Task ACloseThatCameBeforeTheUploaderWasUp_IsReportedWhenItComesUp_BeforeTheStop()
        {
            SetEnabled("true");
            var options = Options(new Probe(), new InMemoryMirrorSink());
            var configure = options.ConfigureServices;
            var letItStart = new ManualResetEventSlim(false);
            options.ConfigureServices = s => { letItStart.Wait(TimeSpan.FromSeconds(30)); configure(s); };
            var lifecycle = new CloudUploadLifecycle(TimeSpan.FromSeconds(3));

            var started = lifecycle.StartInBackground(options, QuickBackoff);
            lifecycle.ReportCleanClose();   // the POS is closing; nothing is up yet
            lifecycle.RequestStop();
            letItStart.Set();
            await started.WaitAsync(TimeSpan.FromSeconds(30));
            if (lifecycle.Host != null) _started.Add(lifecycle.Host);

            _alive.Reports.Count(r => r.Closing).Should().Be(1, "told to the website once the uploader was there");
            var count = _alive.Reports.Count;
            await Task.Delay(400);
            _alive.Reports.Count.Should().Be(count, "and then stopped");
        }

        [Test]
        public async Task AStopRequestedWhileTheStartIsBeingRetried_EndsTheRetries()
        {
            SetEnabled("true");
            var options = Options(new Probe(), new InMemoryMirrorSink());
            int attempts = 0;
            options.ConfigureServices = s => { Interlocked.Increment(ref attempts); throw new InvalidOperationException("still broken"); };
            var lifecycle = new CloudUploadLifecycle(TimeSpan.FromSeconds(3));

            var started = lifecycle.StartInBackground(options, new[] { TimeSpan.FromMilliseconds(30) });
            (await WaitFor(() => attempts >= 2)).Should().BeTrue();
            lifecycle.RequestStop();
            await started.WaitAsync(TimeSpan.FromSeconds(30));

            int seen = attempts;
            await Task.Delay(300);
            attempts.Should().Be(seen, "no attempt after the stop");
        }

        [Test]
        public async Task TheLifecycle_ClosesAHostThatIsAlreadyUp_AtOnce()
        {
            SetEnabled("true");
            var lifecycle = new CloudUploadLifecycle(TimeSpan.FromSeconds(3));
            await lifecycle.StartInBackground(Options(new Probe(), new InMemoryMirrorSink()), QuickBackoff).WaitAsync(TimeSpan.FromSeconds(30));
            _started.Add(lifecycle.Host);
            (await WaitFor(() => _alive.Reports.Count >= 1)).Should().BeTrue();

            lifecycle.ReportCleanClose();

            _alive.Reports.Count(r => r.Closing).Should().Be(1);
        }

        [Test]
        public void TheWorkerConnection_WaitsOnALock_AndIsAsDurableAsTheTill()
        {
            // The uploader writes the queue flags, watermarks and pulled stock into the
            // till's database next to the sale screen. busy_timeout waits instead of failing the
            // tick; synchronous=FULL keeps a committed flag from rolling back on a power cut.
            using var conn = Program.OpenKasirDb(_dbPath);
            Pragma(conn, "busy_timeout").Should().Be(5000L);
            Pragma(conn, "synchronous").Should().Be(2L, "FULL");
        }

        private static long Pragma(SqliteConnection conn, string name)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA " + name + ";";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }
}
