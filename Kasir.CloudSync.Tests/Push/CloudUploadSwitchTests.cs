using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Push;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Push
{
    // The stock and shift push has two switches: cloud_upload_enabled (register-change handling,
    // resolving refused ids) and, on top of it, cloud_push_dashboard_movements (the website-request
    // range). With neither on, WatermarkPusher does what it did before they existed.
    [TestFixture]
    public class CloudUploadSwitchTests
    {
        private SqliteConnection _db;
        private InMemoryMirrorSink _sink;
        private WatermarkPusher _pusher;
        private ConfigRepository _config;
        private ListLogger _log;
        private long _lo01;

        private const string SmKey = WatermarkPusher.StockMovementsWatermarkKey;
        private const string DashKey = WatermarkPusher.StockMovementsDashboardWatermarkKey;
        private const long Floor = StockMovementRepository.DashboardIdFloor;

        private sealed class ListLogger : ILogger<WatermarkPusher>
        {
            public List<(LogLevel Level, string Message)> Lines { get; } = new List<(LogLevel, string)>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Lines.Add((logLevel, formatter(state, exception)));
        }

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            _sink = new InMemoryMirrorSink();
            _log = new ListLogger();
            _pusher = new WatermarkPusher(_db, _sink, _log);
            _config = new ConfigRepository(_db);
            _config.Set("register_id", "01");
            PosIdRange.TryForRegister("01", out _lo01, out _);
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        private void InsertMovement(long id, string journal = null, int qtyOut = 100)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText =
                @"INSERT INTO stock_movements (id, product_code, journal_no, movement_type, doc_date, period_code,
                    location_code, qty_in, qty_out, val_in, val_out, cost_price, is_archived, changed_at, created_at)
                  VALUES (@id, 'P001', @j, 'SALE', '2026-12-16', '202612', 'T', 0, @qo, 0, 0, 0, 0, '2026-12-16 15:00:00', '2026-12-16 15:00:00')";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@j", journal ?? "KLR-01-2612-" + (id % 10000).ToString("0000"));
            cmd.Parameters.AddWithValue("@qo", qtyOut);
            cmd.ExecuteNonQuery();
        }

        private void CloudHasADifferentMovement(long id)
        {
            _sink.Table("stock_movements")[id.ToString(CultureInfo.InvariantCulture)] = new Dictionary<string, object>
            {
                ["id"] = id, ["journal_no"] = "KLR-01-2612-9999", ["product_code"] = "OTHER", ["movement_type"] = "SALE",
                ["doc_date"] = "2026-12-16", ["qty_in"] = 0L, ["qty_out"] = 100L
            };
        }

        private List<long> LocalMovementIds()
        {
            var ids = new List<long>();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT id FROM stock_movements ORDER BY id";
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) ids.Add(rd.GetInt64(0));
            return ids;
        }

        private Task<PushResult> PushMain() => _pusher.PushTableAsync("stock_movements", SmKey, 100, CancellationToken.None);
        private Task<PushResult> PushDash() => _pusher.PushTableAsync("stock_movements", DashKey, 100, CancellationToken.None);

        // ---------------- both switches off ----------------

        [Test]
        public async Task SwitchOff_TheWebsiteRequestRangeIsNotPushed_EvenWithTheSecondKeyOn()
        {
            _config.Set("cloud_push_dashboard_movements", "true");
            InsertMovement(Floor);
            InsertMovement(Floor + 1);

            var dash = await PushDash();

            dash.Pushed.Should().Be(0);
            dash.Read.Should().Be(0);
            _sink.Calls.Should().Be(0, "the cloud was not even asked");
            _config.Get(DashKey).Should().BeNull("no watermark is written");
        }

        [Test]
        public async Task SwitchOff_ARefusedLine_IsOnlyRecorded_NeverAskedAgainOrReKeyed()
        {
            CloudHasADifferentMovement(40);
            InsertMovement(40, "KLR-01-2612-0001");
            var first = await PushMain();
            first.Conflicts.Should().Equal(40L);
            int callsBefore = _sink.Calls;

            var resolution = await _pusher.ResolveConflictsAsync(CancellationToken.None);

            resolution.Accepted.Should().Be(0);
            resolution.Rekeyed.Should().Be(0);
            resolution.Failed.Should().BeFalse();
            _sink.Calls.Should().Be(callsBefore, "nothing is asked");
            LocalMovementIds().Should().Equal(40L);
            _config.Get(WatermarkPusher.ConflictsKey).Should().Be("40", "recorded, as before");
            _log.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Message.EndsWith(": 40") && !l.Message.Contains("re-keyed"),
                "the old wording: not pushed, nothing about asking again");
        }

        [Test]
        public async Task SwitchOff_ARegisterChange_DoesNotClampTheWatermark_AdoptTheRegister_OrWarn()
        {
            _config.Set("register_id", "02");
            PosIdRange.TryForRegister("02", out long lo02, out _);
            InsertMovement(lo02 + 1, "KLR-02-2612-0001");
            await PushMain();
            _config.Set("register_id", "01");
            InsertMovement(_lo01 + 5, "KLR-01-2612-0005");

            var r = await PushMain();

            r.Pushed.Should().Be(0, "the old watermark still hides register 01's range, as before");
            long.Parse(_config.Get(SmKey)).Should().Be(lo02 + 1);
            _config.Get(WatermarkPusher.StockWatermarkRegisterKey).Should().BeNull("no register is remembered");
            _log.Lines.Should().NotContain(l => l.Message.Contains("register_id was changed"));
        }

        [Test]
        public async Task SwitchOff_ARefusedShift_IsOnlyRecorded()
        {
            _sink.Table("shifts")["3|01"] = new Dictionary<string, object>
            {
                ["id"] = 3L, ["register_id"] = "01", ["shift_number"] = "1", ["cashier_id"] = 1,
                ["opened_at"] = "2026-09-01 07:00:00", ["status"] = "C"
            };
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = @"INSERT INTO shifts (id, register_id, shift_number, cashier_id, opened_at, closed_at, opening_cash, status)
                                    VALUES (3, '01', '3', 1, '2026-12-16 07:00:00', '2026-12-16 20:00:00', 0, 'C')";
                cmd.ExecuteNonQuery();
            }
            await _pusher.PushTableAsync("shifts", WatermarkPusher.ShiftsWatermarkKey, 100, CancellationToken.None);
            _config.Get(WatermarkPusher.ShiftConflictsKey).Should().Be("3");
            int callsBefore = _sink.Calls;

            var resolution = await _pusher.ResolveConflictsAsync(CancellationToken.None);

            resolution.Rekeyed.Should().Be(0);
            _sink.Calls.Should().Be(callsBefore);
            _config.Get(WatermarkPusher.ShiftConflictsKey).Should().Be("3");
        }

        // ---------------- upload on, website-request movements still off ----------------

        [Test]
        public async Task UploadOn_WithoutTheSecondKey_TheWebsiteRequestRangeIsNotPushed_AndItsConflictListIsNotResolved()
        {
            _config.Set("cloud_upload_enabled", "true");
            InsertMovement(Floor);
            CloudHasADifferentMovement(Floor + 5);
            InsertMovement(Floor + 5);
            _config.Set(WatermarkPusher.DashboardConflictsKey, (Floor + 5).ToString(CultureInfo.InvariantCulture));

            var dash = await PushDash();
            var resolution = await _pusher.ResolveConflictsAsync(CancellationToken.None);

            dash.Pushed.Should().Be(0);
            _sink.Table("stock_movements").Keys.Should().Equal((Floor + 5).ToString(CultureInfo.InvariantCulture));
            resolution.Rekeyed.Should().Be(0);
            LocalMovementIds().Should().Equal(Floor, Floor + 5);
            _config.Get(WatermarkPusher.DashboardConflictsKey).Should().Be((Floor + 5).ToString(CultureInfo.InvariantCulture));
        }

        [Test]
        public async Task UploadOn_WithoutTheSecondKey_TheOwnLinesAreStillResolved()
        {
            _config.Set("cloud_upload_enabled", "true");
            CloudHasADifferentMovement(40);
            InsertMovement(40, "KLR-01-2612-0001");
            await PushMain();

            var resolution = await _pusher.ResolveConflictsAsync(CancellationToken.None);

            resolution.Rekeyed.Should().Be(1);
            LocalMovementIds().Should().Equal(_lo01 + 1);
        }

        [Test]
        public void TheSecondKeyAlone_DoesNothing()
        {
            _config.Set("cloud_push_dashboard_movements", "true");
            _pusher.CloudUploadEnabled.Should().BeFalse();
            _pusher.DashboardMovementPushEnabled.Should().BeFalse("it needs cloud_upload_enabled as well");
        }
    }
}
