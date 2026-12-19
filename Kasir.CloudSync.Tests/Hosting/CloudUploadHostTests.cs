using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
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

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 12, 16, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-8);
        }

        [SetUp]
        public void SetUp()
        {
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
            ConfigureServices = services =>
            {
                probe.ServiceConfigurations++;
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
