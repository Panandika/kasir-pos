using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Health;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Kasir.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.E2E
{
    // The alive signal against a real (LOCAL) Postgres: the till's call reaches the website's
    // till_heartbeat_report() with the right types, the website stamps every time with its own
    // clock, the beats are ordered, a clean close is recorded, and the banner rule reads what the
    // till wrote. The cloud side is dashboard migration 0094 (till_heartbeat.fixture.sql, verbatim
    // functions and table) in a throw-away schema.
    //
    // [Explicit]: needs a LOCAL database, e.g.
    //   docker run -p 127.0.0.1:54399:5432 -e POSTGRES_PASSWORD=postgres postgres:17
    //   export KASIR_CLOUDSYNC_TEST_PG="Host=127.0.0.1;Port=54399;Database=postgres;Username=postgres;Password=postgres"
    //   dotnet test Kasir.CloudSync.Tests --filter "FullyQualifiedName~Step4AlivePostgresTests"
    // Each test works in its own throw-away schema; public is never written (except by
    // AgainstTheDashboardsOwnMigration, which only runs when public has the real function). Refuses
    // non-local hosts.
    [TestFixture]
    [Explicit("Needs a local Postgres via KASIR_CLOUDSYNC_TEST_PG")]
    public class Step4AlivePostgresTests
    {
        private string _baseConn;
        private string _schema;
        private string _sinkConn;

        [SetUp]
        public async Task SetUp()
        {
            _baseConn = Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_TEST_PG");
            if (string.IsNullOrWhiteSpace(_baseConn)) Assert.Ignore("KASIR_CLOUDSYNC_TEST_PG not set");
            var csb = new NpgsqlConnectionStringBuilder(_baseConn);
            if (csb.Host != "localhost" && csb.Host != "127.0.0.1") Assert.Ignore("refusing non-local host " + csb.Host);

            _schema = "step4_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            csb.SearchPath = _schema;
            _sinkConn = csb.ToString();

            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"CREATE SCHEMA {_schema};");
            // The two things the banner function reads that live elsewhere in the dashboard: the store's
            // time zone (0073) and the legacy sync switch. The zone is picked so the store's clock
            // reads about noon now: no test here depends on the hour it runs at.
            int utcHour = DateTime.UtcNow.Hour;
            int offset = 12 - utcHour;
            string zone = offset == 0 ? "Etc/UTC" : offset > 0 ? "Etc/GMT-" + offset : "Etc/GMT+" + (-offset);
            await ExecAsync(pg, $"CREATE FUNCTION {_schema}.store_tz() RETURNS text LANGUAGE sql IMMUTABLE AS $$ select '{zone}'::text $$;");
            await ExecAsync(pg, $"CREATE TABLE {_schema}.legacy_sync_state (table_name text PRIMARY KEY, legacy_sync_disabled boolean NOT NULL DEFAULT false);");
            await ExecAsync(pg, FixtureSql().Replace("public.", _schema + "."));
        }

        [TearDown]
        public async Task TearDown()
        {
            if (_schema == null || string.IsNullOrWhiteSpace(_baseConn)) return;
            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"DROP SCHEMA IF EXISTS {_schema} CASCADE;");
        }

        private static string FixtureSql() => Health.TillHeartbeatFixtureTests.FixtureSql();

        private static async Task ExecAsync(NpgsqlConnection pg, string sql)
        {
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task<T> Scalar<T>(string sql)
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            var v = await cmd.ExecuteScalarAsync();
            return v == null || v is DBNull ? default : (T)v;
        }

        private PostgresAliveSink Sink() => new PostgresAliveSink(_sinkConn);

        private static AliveReport Report(string register = "01", bool isTest = false, string session = "sess-1", long seq = 1,
            bool closing = false, int? unsent = 0, bool? stuck = false, int? conflicts = 0, DateTime? clock = null, string version = "2.13.0") =>
            new AliveReport(register, isTest, session, seq, closing, unsent, stuck, conflicts,
                clock ?? DateTime.UtcNow, version);

        // ---------------- the cloud contract ----------------

        [Test]
        public async Task TheWebsiteStampsTheTime_TheTillsClockOnlyGivesTheClockDifference()
        {
            var wrong = DateTime.UtcNow.AddDays(400);

            await Sink().SendAsync(Report(clock: wrong), CancellationToken.None);

            var skew = await Scalar<long>("SELECT clock_skew_s FROM till_heartbeat WHERE register_id = '01'");
            skew.Should().BeInRange(400L * 86400 - 30, 400L * 86400 + 30);
            var lastSeenAgeSeconds = await Scalar<double>("SELECT extract(epoch from (now() - last_seen_at))::float8 FROM till_heartbeat WHERE register_id = '01'");
            lastSeenAgeSeconds.Should().BeInRange(-5, 60, "last_seen_at is the database's own clock at the beat, not 400 days ahead");
            (await Scalar<string>("SELECT app_version FROM till_heartbeat WHERE register_id = '01'")).Should().Be("2.13.0");
        }

        [Test]
        public async Task UnknownCounts_KeepTheStoredValues_AndKnownOnesReplaceThem()
        {
            await Sink().SendAsync(Report(seq: 1, unsent: 4, conflicts: 1), CancellationToken.None);
            await Sink().SendAsync(Report(seq: 2, unsent: null, conflicts: null), CancellationToken.None);

            (await Scalar<int>("SELECT unsent_count FROM till_heartbeat WHERE register_id = '01'")).Should().Be(4);
            (await Scalar<int>("SELECT id_conflicts FROM till_heartbeat WHERE register_id = '01'")).Should().Be(1);

            await Sink().SendAsync(Report(seq: 3, unsent: 0, conflicts: 0), CancellationToken.None);

            (await Scalar<int>("SELECT unsent_count FROM till_heartbeat WHERE register_id = '01'")).Should().Be(0);
            (await Scalar<bool>("SELECT unsent_since IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
        }

        [Test]
        public async Task ALateBeat_IsIgnored_AndACleanCloseIsRecordedAndUndoneOnlyByANewerBeat()
        {
            await Sink().SendAsync(Report(seq: 1), CancellationToken.None);
            await Sink().SendAsync(Report(seq: 3, closing: true), CancellationToken.None);
            await Sink().SendAsync(Report(seq: 2, closing: false), CancellationToken.None); // late: arrives after the close

            (await Scalar<bool>("SELECT clean_close_at IS NOT NULL FROM till_heartbeat WHERE register_id = '01'"))
                .Should().BeTrue("a late beat of the same run must not undo the clean close");

            await Sink().SendAsync(Report(seq: 4), CancellationToken.None);

            (await Scalar<bool>("SELECT clean_close_at IS NULL FROM till_heartbeat WHERE register_id = '01'"))
                .Should().BeTrue("a newer beat means the till is running again");
        }

        [Test]
        public async Task TheTestTill_IsStoredAsTest_WhateverItSays()
        {
            await Sink().SendAsync(Report(register: "99", isTest: false), CancellationToken.None);
            await Sink().SendAsync(Report(register: "02", isTest: true), CancellationToken.None);
            await Sink().SendAsync(Report(register: "01", isTest: false), CancellationToken.None);

            (await Scalar<bool>("SELECT is_test FROM till_heartbeat WHERE register_id = '99'")).Should().BeTrue();
            (await Scalar<bool>("SELECT is_test FROM till_heartbeat WHERE register_id = '02'")).Should().BeTrue();
            (await Scalar<bool>("SELECT is_test FROM till_heartbeat WHERE register_id = '01'")).Should().BeFalse();
        }

        [Test]
        public async Task TheBannerRule_ReadsWhatTheTillWrote()
        {
            await Sink().SendAsync(Report(), CancellationToken.None);

            // 31 minutes of silence later, a running till is red; the same till closed cleanly is not.
            const string severitySql = "SELECT severity FROM till_alive_banner(now() + interval '31 minutes') WHERE register_id = '01'";
            (await Scalar<string>(severitySql)).Should().Be("red");

            await Sink().SendAsync(Report(seq: 2, closing: true), CancellationToken.None);
            (await Scalar<string>(severitySql)).Should().Be("none");

            await Sink().SendAsync(Report(seq: 3, unsent: 2, closing: true), CancellationToken.None);
            (await Scalar<string>(severitySql)).Should().Be("red", "unsent data stays red after a clean close");
        }

        // ---------------- unknown counts ----------------

        [Test]
        public async Task ACountThatIsUnknownFromTheFirstBeat_IsStoredAsUnknown_NotAsZero()
        {
            await Sink().SendAsync(Report(unsent: null, stuck: null, conflicts: null), CancellationToken.None);

            (await Scalar<bool>("SELECT unsent_count IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
            (await Scalar<bool>("SELECT id_conflicts IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
            (await Scalar<bool>("SELECT unsent_unknown_since IS NOT NULL AND conflicts_unknown_since IS NOT NULL FROM till_heartbeat WHERE register_id = '01'"))
                .Should().BeTrue("the website records since when it does not know");
            await BackdateUnknown(31);   // and the till is still beating
            (await Scalar<string>("SELECT severity FROM till_alive_banner(now()) WHERE register_id = '01'"))
                .Should().Be("amber", "a running till whose counts cannot be read for half an hour is not 'all good'");
        }

        // ---------------- waiting or just going out (the flag the till sends) ----------------

        private Task BackdateUnknown(int minutes) => ExecSink(
            $"UPDATE till_heartbeat SET unsent_unknown_since = now() - interval '{minutes} minutes', conflicts_unknown_since = now() - interval '{minutes} minutes' WHERE register_id = '01'");

        // The run has been going, and the item stuck, for that long (a run's first two minutes raise no "unsent").
        private Task BackdateUnsent(int minutes) => ExecSink(
            $"UPDATE till_heartbeat SET unsent_since = now() - interval '{minutes} minutes', started_at = least(started_at, now() - interval '{minutes} minutes') WHERE register_id = '01'");

        private async Task ExecSink(string sql)
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await ExecAsync(pg, sql);
        }

        private Task<double> UnsentAgeMinutes() => Scalar<double>(
            "SELECT extract(epoch from (now() - unsent_since))::float8 / 60 FROM till_heartbeat WHERE register_id = '01'");

        [Test]
        public async Task TheStuckFlag_KeepsTheUnsentClock_WhenTrueOrUnknown_AndRestartsItWhenFalse()
        {
            await Sink().SendAsync(Report(seq: 1, unsent: 4, stuck: false), CancellationToken.None);
            await BackdateUnsent(45);

            await Sink().SendAsync(Report(seq: 2, unsent: 4, stuck: true), CancellationToken.None);
            (await UnsentAgeMinutes()).Should().BeInRange(44, 46, "the same item has been waiting all the while");
            (await Scalar<string>("SELECT severity FROM till_alive_banner(now()) WHERE register_id = '01'")).Should().Be("red");

            await Sink().SendAsync(Report(seq: 3, unsent: 4, stuck: null), CancellationToken.None);
            (await UnsentAgeMinutes()).Should().BeInRange(44, 46, "an unknown look changes nothing");

            await Sink().SendAsync(Report(seq: 4, unsent: 4, stuck: false), CancellationToken.None);
            (await UnsentAgeMinutes()).Should().BeInRange(-1, 1, "the oldest item moved on: a fresh half hour");
            (await Scalar<string>("SELECT severity FROM till_alive_banner(now() + interval '29 minutes') WHERE register_id = '01'")).Should().Be("none");

            await Sink().SendAsync(Report(seq: 5, unsent: 0, stuck: false), CancellationToken.None);
            (await Scalar<bool>("SELECT unsent_since IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
        }

        // The first beat of a run cannot tell stuck from going out, so it sends "unknown": the website
        // keeps its own clock. A restart does not reset it, and the first two minutes of the run raise
        // nothing (normal leftovers go out in them).
        [Test]
        public async Task ANewRunsFirstBeat_KeepsTheStuckClock_NothingIsRedInItsFirstMinutes_ThenItIsRedWithTheTrueTime()
        {
            await Sink().SendAsync(Report(session: "yesterday", seq: 9, unsent: 3, stuck: true, closing: true), CancellationToken.None);
            await BackdateUnsent(600);
            (await Scalar<string>("SELECT severity FROM till_alive_banner(now()) WHERE register_id = '01'")).Should().Be("red", "overnight, unsent stays red");

            await Sink().SendAsync(Report(session: "today", seq: 1, unsent: 3, stuck: null), CancellationToken.None);

            (await UnsentAgeMinutes()).Should().BeInRange(599, 601, "the restart did not reset how long it has been stuck");
            (await Scalar<string>("SELECT severity FROM till_alive_banner(now()) WHERE register_id = '01'"))
                .Should().Be("none", "no red flash at the start of the day");

            await Sink().SendAsync(Report(session: "today", seq: 2, unsent: 3, stuck: true), CancellationToken.None);
            (await Scalar<string>("SELECT severity FROM till_alive_banner(now() + interval '3 minutes') WHERE register_id = '01'"))
                .Should().Be("red", "still the same sale, three minutes into the run");
            (await UnsentAgeMinutes()).Should().BeInRange(599, 601);
        }

        [Test]
        public async Task ANewRunsFirstBeat_WithLeftoversThatGoOut_NeverTurnsRed()
        {
            await Sink().SendAsync(Report(session: "yesterday", seq: 9, unsent: 3, stuck: true, closing: true), CancellationToken.None);
            await BackdateUnsent(600);

            await Sink().SendAsync(Report(session: "today", seq: 1, unsent: 3, stuck: null), CancellationToken.None);
            await Sink().SendAsync(Report(session: "today", seq: 2, unsent: 0, stuck: false), CancellationToken.None);

            (await Scalar<string>("SELECT severity FROM till_alive_banner(now() + interval '3 minutes') WHERE register_id = '01'")).Should().Be("none");
        }

        // ---------------- what the website says about each beat ----------------

        [Test]
        public async Task TheSink_ReturnsWhatTheWebsiteDidWithEachBeat()
        {
            (await Sink().SendAsync(Report(session: "A", seq: 1), CancellationToken.None)).Should().Be(AliveAck.Accepted);
            (await Sink().SendAsync(Report(session: "A", seq: 1), CancellationToken.None)).Should().Be(AliveAck.IgnoredOldSeq);
            (await Sink().SendAsync(Report(session: "B", seq: 1), CancellationToken.None)).Should().Be(AliveAck.Accepted);
            (await Sink().SendAsync(Report(session: "A", seq: 2), CancellationToken.None)).Should().Be(AliveAck.IgnoredOtherSession);
        }

        // A late beat of a run the website never saw displaces the live till; the live till takes the
        // row back with its own beats within a few minutes, and the closing beat of the stray run
        // does not leave the live till shown as closed.
        [Test]
        public async Task ALateClosingBeatOfAnUnseenRun_LocksTheLiveTillOutForMinutesOnly()
        {
            await Sink().SendAsync(Report(session: "Y", seq: 5), CancellationToken.None);
            await Sink().SendAsync(Report(session: "B", seq: 1), CancellationToken.None);
            (await Sink().SendAsync(Report(session: "A", seq: 7, closing: true), CancellationToken.None)).Should().Be(AliveAck.Accepted);

            (await Sink().SendAsync(Report(session: "B", seq: 2), CancellationToken.None)).Should().Be(AliveAck.IgnoredOtherSession);
            await ExecSink("UPDATE till_heartbeat SET last_seen_at = now() - interval '3 minutes' WHERE register_id = '01'");

            (await Sink().SendAsync(Report(session: "B", seq: 3), CancellationToken.None)).Should().Be(AliveAck.Accepted);
            (await Scalar<string>("SELECT session_id FROM till_heartbeat WHERE register_id = '01'")).Should().Be("B");
            (await Scalar<bool>("SELECT clean_close_at IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
            (await Sink().SendAsync(Report(session: "A", seq: 8), CancellationToken.None)).Should().Be(AliveAck.IgnoredOtherSession,
                "the stray run is old now, and the live one is alive");
        }

        [Test]
        public async Task ALateClosingBeat_OfAnOlderRun_CannotCloseTheNewerRun()
        {
            await Sink().SendAsync(Report(session: "old", seq: 5), CancellationToken.None);
            await Sink().SendAsync(Report(session: "new", seq: 1), CancellationToken.None);

            await Sink().SendAsync(Report(session: "old", seq: 6, closing: true), CancellationToken.None);

            (await Scalar<string>("SELECT session_id FROM till_heartbeat WHERE register_id = '01'")).Should().Be("new");
            (await Scalar<bool>("SELECT clean_close_at IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
        }

        // ---------------- the real service, reader and sink together ----------------

        [Test]
        public async Task ARunningTill_ReportsItsUnsentSale_AndItsCleanClose()
        {
            var dir = Path.Combine(Path.GetTempPath(), "kasir-alive-pg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var dbPath = Path.Combine(dir, "kasir.db");
            using (var till = TestDb.CreateFile(dbPath))
            {
                var config = new ConfigRepository(till);
                config.Set("register_id", "KLR-01");
                config.Set(Kasir.Sync.SyncConfig.CloudUploadEnabledKey, "true");
                new ProductRepository(till).InsertFromSystem(new Product
                {
                    ProductCode = "P001", Name = "LAMPU 10W", Price = 2500000, CostPrice = 1800000,
                    Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
                });
                var sales = new SalesService(till, new FixedClock());
                sales.SetCashier("ADM", 1);
                sales.AddItem("P001", 2);
                sales.CompleteSale(100000000, 0, 0, "", "", "");
            }

            var reader = new AliveStateReader(dbPath, new CloudSyncConfig().OutboxTableList(), NullLogger.Instance);
            using var service = new AliveSignalService(Sink(), reader.Read, NullLogger.Instance,
                TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10), null, "2.13.0");
            try
            {
                await service.StartAsync(CancellationToken.None);
                await WaitFor(async () => await Scalar<long>("SELECT count(*) FROM till_heartbeat") == 1);

                (await Scalar<int>("SELECT unsent_count FROM till_heartbeat WHERE register_id = '01'")).Should().Be(2, "one sale and one stock line");
                (await Scalar<bool>("SELECT unsent_since IS NOT NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
                (await Scalar<bool>("SELECT clean_close_at IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();

                (await service.CloseAsync(TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
                (await Scalar<bool>("SELECT clean_close_at IS NOT NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
            }
            finally
            {
                await service.StopAsync(new CancellationToken(true));
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(dir, true); } catch { /* temp folder; best effort */ }
            }
        }

        private sealed class FixedClock : IClock
        {
            public DateTime Now => new DateTime(2026, 12, 16, 15, 0, 0);
            public DateTime UtcNow => Now.AddHours(-8);
        }

        // A till database with one product and the "sale screen" connection to it.
        private sealed class TillFile : IDisposable
        {
            public readonly string Dir = Path.Combine(Path.GetTempPath(), "kasir-alive-pg-" + Guid.NewGuid().ToString("N"));
            public readonly string DbPath;
            public readonly SqliteConnection Till;

            public TillFile()
            {
                Directory.CreateDirectory(Dir);
                DbPath = Path.Combine(Dir, "kasir.db");
                Till = TestDb.CreateFile(DbPath);
                var config = new ConfigRepository(Till);
                config.Set("register_id", "01");
                config.Set(Kasir.Sync.SyncConfig.CloudUploadEnabledKey, "true");
                new ProductRepository(Till).InsertFromSystem(new Product
                {
                    ProductCode = "P001", Name = "LAMPU 10W", Price = 2500000, CostPrice = 1800000,
                    Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
                });
            }

            public void Sell()
            {
                var sales = new SalesService(Till, new FixedClock());
                sales.SetCashier("ADM", 1);
                sales.AddItem("P001", 2);
                sales.CompleteSale(100000000, 0, 0, "", "", "");
            }

            // What a successful upload does: the waiting sales are marked sent and the stock lines
            // are pushed past their watermarks.
            public void UploadEverything()
            {
                var queue = new SyncQueueRepository(Till);
                foreach (var e in queue.GetPendingCloud(1000, new CloudSyncConfig().OutboxTableList())) queue.MarkCloudSynced(e.Id);
                var pusher = new WatermarkPusher(Till, new InMemoryMirrorSink(), NullLogger<WatermarkPusher>.Instance);
                foreach (var key in new[]
                {
                    WatermarkPusher.StockMovementsWatermarkKey,
                    WatermarkPusher.StockMovementsUnregisteredWatermarkKey,
                    WatermarkPusher.StockMovementsDashboardWatermarkKey
                })
                    pusher.DrainAsync(WatermarkPusher.StockMovementsTable, key, 100, 10, CancellationToken.None).GetAwaiter().GetResult();
            }

            public void Dispose()
            {
                Till.Dispose();
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(Dir, true); } catch { /* temp folder; best effort */ }
            }
        }

        private async Task<long> BeatsOf() => await Scalar<long>("SELECT seq FROM till_heartbeat WHERE register_id = '01'");

        // The whole chain for a till that is waiting on the same sale: the website's clock for the
        // unsent items is not restarted by the beats, so after 45 minutes it is red.
        [Test]
        public async Task ATillThatIsStuckOnTheSameSale_StaysRed_BeatAfterBeat()
        {
            using var file = new TillFile();
            file.Sell();
            var reader = new AliveStateReader(file.DbPath, new CloudSyncConfig().OutboxTableList(), NullLogger.Instance);
            using var service = new AliveSignalService(Sink(), reader.Read, NullLogger.Instance,
                TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), null, "2.13.0");
            try
            {
                await service.StartAsync(CancellationToken.None);
                await WaitFor(async () => await Scalar<long>("SELECT count(*) FROM till_heartbeat") == 1);
                await BackdateUnsent(45);
                long seen = await BeatsOf();

                await WaitFor(async () => await BeatsOf() >= seen + 3);

                (await UnsentAgeMinutes()).Should().BeInRange(44, 46, "the same sale has been first in the queue the whole time");
                (await Scalar<string>("SELECT severity FROM till_alive_banner(now()) WHERE register_id = '01'")).Should().Be("red");
            }
            finally
            {
                await service.StopAsync(new CancellationToken(true));
            }
        }

        // A busy half hour: at every look there is something unsent, but it is never the same sale
        // for two looks in a row, because each goes out within the minute. Never red.
        [Test]
        public async Task ABusyTill_WhereEverySaleGoesOut_NeverGoesRed()
        {
            using var file = new TillFile();
            file.Sell();
            var reader = new AliveStateReader(file.DbPath, new CloudSyncConfig().OutboxTableList(), NullLogger.Instance);
            Func<AliveState> busyRead = () =>
            {
                file.UploadEverything();   // the previous sale went out ...
                file.Sell();               // ... and a new one is waiting
                return reader.Read();
            };
            using var service = new AliveSignalService(Sink(), busyRead, NullLogger.Instance,
                TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), null, "2.13.0");
            try
            {
                await service.StartAsync(CancellationToken.None);
                await WaitFor(async () => await Scalar<long>("SELECT count(*) FROM till_heartbeat") == 1);
                await BackdateUnsent(45);
                long seen = await BeatsOf();

                await WaitFor(async () => await BeatsOf() >= seen + 3);

                (await Scalar<bool>("SELECT unsent_count > 0 FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue("something is waiting at every look");
                (await UnsentAgeMinutes()).Should().BeInRange(-1, 2, "each look finds a different oldest sale, so the half hour starts over");
                (await Scalar<string>("SELECT severity FROM till_alive_banner(now() + interval '20 minutes') WHERE register_id = '01'")).Should().Be("none");
            }
            finally
            {
                await service.StopAsync(new CancellationToken(true));
            }
        }

        [Test]
        public async Task ATillWhoseCountsCannotBeRead_IsStoredAsUnknown_ThroughTheRealReader()
        {
            using var file = new TillFile();
            using (var cmd = file.Till.CreateCommand())
            {
                cmd.CommandText = "ALTER TABLE sync_queue RENAME TO sync_queue_away";
                cmd.ExecuteNonQuery();
            }
            var reader = new AliveStateReader(file.DbPath, new CloudSyncConfig().OutboxTableList(), NullLogger.Instance);
            using var service = new AliveSignalService(Sink(), reader.Read, NullLogger.Instance,
                TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10), null, "2.13.0");
            try
            {
                await service.StartAsync(CancellationToken.None);
                await WaitFor(async () => await Scalar<long>("SELECT count(*) FROM till_heartbeat") == 1);

                (await Scalar<bool>("SELECT unsent_count IS NULL AND id_conflicts IS NULL FROM till_heartbeat WHERE register_id = '01'")).Should().BeTrue();
                await BackdateUnknown(31);
                (await Scalar<string>("SELECT severity FROM till_alive_banner(now()) WHERE register_id = '01'")).Should().Be("amber");
            }
            finally
            {
                await service.StopAsync(new CancellationToken(true));
            }
        }

        private static async Task WaitFor(Func<Task<bool>> condition, int seconds = 15)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                if (await condition()) return;
                await Task.Delay(50);
            }
            Assert.Fail("the condition did not become true in " + seconds + " s");
        }

        // ---------------- when the website is not ready ----------------

        [Test]
        public async Task AWebsiteWithoutTheFunction_GivesOneActionableError()
        {
            await using (var pg = new NpgsqlConnection(_baseConn))
            {
                await pg.OpenAsync();
                await ExecAsync(pg, $"DROP FUNCTION {_schema}.till_heartbeat_report(text, boolean, text, bigint, boolean, integer, boolean, integer, timestamptz, text);");
            }

            Func<Task> act = () => Sink().SendAsync(Report(), CancellationToken.None);

            (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("0094");
        }

        [Test]
        public async Task ABadRegisterId_IsRefusedByTheWebsite()
        {
            Func<Task> act = () => Sink().SendAsync(Report(register: "not valid!"), CancellationToken.None);

            await act.Should().ThrowAsync<Exception>();
            (await Scalar<long>("SELECT count(*) FROM till_heartbeat")).Should().Be(0);
        }

        // ---------------- the fixture is the dashboard's migration ----------------

        [Test]
        public void TheFixture_IsStillTheDashboardsMigration()
        {
            var path = Environment.GetEnvironmentVariable("KASIR_DASHBOARD_MIGRATION_0094");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                Assert.Ignore("KASIR_DASHBOARD_MIGRATION_0094 not set (path of the dashboard's 0094_till_heartbeat.sql)");
            var migration = File.ReadAllText(path);
            var fixture = FixtureSql();

            foreach (var pattern in Health.TillHeartbeatFixtureTests.Statements)
            {
                var inMigration = Regex.Match(migration, pattern, RegexOptions.Singleline);
                var inFixture = Regex.Match(fixture, pattern, RegexOptions.Singleline);
                inMigration.Success.Should().BeTrue("the migration has " + pattern);
                inFixture.Success.Should().BeTrue("the fixture has " + pattern);
                inFixture.Value.Should().Be(inMigration.Value, "the fixture must be the migration, verbatim");
            }
        }

        // The same sink against the dashboard's own public schema, when this database has it (the
        // dashboard's local stack after its migrations). Writes one row and removes it again.
        [Test]
        public async Task AgainstTheDashboardsOwnMigration()
        {
            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await using (var probe = pg.CreateCommand())
            {
                probe.CommandText = "SELECT to_regprocedure('public.till_heartbeat_report(text, boolean, text, bigint, boolean, integer, boolean, integer, timestamptz, text)') IS NOT NULL";
                if (!(bool)(await probe.ExecuteScalarAsync())) Assert.Ignore("public.till_heartbeat_report() does not exist in this database");
            }

            var publicConn = new NpgsqlConnectionStringBuilder(_baseConn) { SearchPath = "public" }.ToString();
            string id = "T" + Guid.NewGuid().ToString("N").Substring(0, 10);
            try
            {
                await new PostgresAliveSink(publicConn).SendAsync(Report(register: id, unsent: 3, clock: DateTime.UtcNow.AddDays(400)), CancellationToken.None);
                await new PostgresAliveSink(publicConn).SendAsync(Report(register: id, seq: 2, unsent: 3, closing: true), CancellationToken.None);

                await using var cmd = pg.CreateCommand();
                cmd.CommandText = "SELECT unsent_count, unsent_since IS NOT NULL, clean_close_at IS NOT NULL, clock_skew_s FROM public.till_heartbeat WHERE register_id = @id";
                cmd.Parameters.AddWithValue("id", id);
                await using var rd = await cmd.ExecuteReaderAsync();
                (await rd.ReadAsync()).Should().BeTrue();
                rd.GetInt32(0).Should().Be(3);
                rd.GetBoolean(1).Should().BeTrue();
                rd.GetBoolean(2).Should().BeTrue();
            }
            finally
            {
                await using var del = pg.CreateCommand();
                del.CommandText = "DELETE FROM public.till_heartbeat WHERE register_id = @id";
                del.Parameters.AddWithValue("id", id);
                try { await del.ExecuteNonQueryAsync(); } catch { /* best effort */ }
            }
        }
    }
}
