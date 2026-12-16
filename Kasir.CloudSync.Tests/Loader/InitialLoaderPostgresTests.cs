using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Loader;
using Kasir.CloudSync.Tests.TestHelpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Npgsql;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Loader
{
    // The initial load only fills an EMPTY cloud. [Explicit]: needs a LOCAL database, e.g.
    //   docker run -p 127.0.0.1:54399:5432 -e POSTGRES_PASSWORD=postgres postgres:17
    //   export KASIR_CLOUDSYNC_TEST_PG="Host=127.0.0.1;Port=54399;Database=postgres;Username=postgres;Password=postgres"
    // Each test works in its own throw-away schema; public is never written. Refuses non-local hosts.
    [TestFixture]
    [Explicit("Needs a local Postgres via KASIR_CLOUDSYNC_TEST_PG")]
    public class InitialLoaderPostgresTests
    {
        private string _baseConn;
        private string _schema;
        private string _sinkConn;
        private SqliteConnection _till;

        private sealed class ListLogger : ILogger<InitialLoader>
        {
            public System.Collections.Generic.List<(LogLevel Level, string Message)> Lines { get; } =
                new System.Collections.Generic.List<(LogLevel, string)>();
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                Lines.Add((logLevel, formatter(state, exception)));
        }

        [SetUp]
        public async Task SetUp()
        {
            _baseConn = Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_TEST_PG");
            if (string.IsNullOrWhiteSpace(_baseConn)) Assert.Ignore("KASIR_CLOUDSYNC_TEST_PG not set");
            var csb = new NpgsqlConnectionStringBuilder(_baseConn);
            if (csb.Host != "localhost" && csb.Host != "127.0.0.1") Assert.Ignore("refusing non-local host " + csb.Host);

            _schema = "initload_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            csb.SearchPath = _schema;
            _sinkConn = csb.ToString();

            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"CREATE SCHEMA {_schema};");
            await CloudSaleTables.CreateAsync(pg, _schema, withForeignKeys: false);
            _till = TestDb.Create();
        }

        [TearDown]
        public async Task TearDown()
        {
            _till?.Close();
            _till?.Dispose();
            if (_schema == null || string.IsNullOrWhiteSpace(_baseConn)) return;
            await using var pg = new NpgsqlConnection(_baseConn);
            await pg.OpenAsync();
            await ExecAsync(pg, $"DROP SCHEMA IF EXISTS {_schema} CASCADE;");
        }

        private static async Task ExecAsync(NpgsqlConnection pg, string sql)
        {
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task<long> CloudCount(string table)
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await using var cmd = pg.CreateCommand();
            cmd.CommandText = $"SELECT count(*) FROM {table}";
            return (long)await cmd.ExecuteScalarAsync();
        }

        private async Task CloudHoldsASale()
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();
            await ExecAsync(pg, @"INSERT INTO sales (journal_no, id, doc_type, doc_date, total_value, period_code)
                                  VALUES ('KLR-01-2612-0001', 1, 'SALE', '2026-12-16', 100, '202612')");
        }

        [Test]
        public async Task ANonEmptyCloud_RefusesTheLoad_NothingIsTruncatedOrWritten()
        {
            await CloudHoldsASale();
            var log = new ListLogger();
            var loader = new InitialLoader(_till, _sinkConn, log) { SkipOrphans = true, SkipConstraints = true };

            var result = await loader.RunAsync(CancellationToken.None);

            result.Mismatches.Should().Be(-1);
            (await CloudCount("sales")).Should().Be(1, "the cloud's sale is still there");
            log.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Message.Contains("REFUSED") && l.Message.Contains("sales"));
            log.Lines.Should().NotContain(l => l.Message.Contains("FK constraints disabled"), "nothing was started");
        }

        [Test]
        public async Task TheCheck_NamesOnlyTheTablesThatHoldRows_AndAMissingTableHoldsNone()
        {
            await CloudHoldsASale();
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();

            var found = await InitialLoader.FindNonEmptyTablesAsync(pg, InitialLoader.LoadOrder, CancellationToken.None);

            found.Should().Equal("sales");
        }

        [Test]
        public async Task TheCheck_OnAnEmptyCloud_FindsNothing()
        {
            await using var pg = new NpgsqlConnection(_sinkConn);
            await pg.OpenAsync();

            var found = await InitialLoader.FindNonEmptyTablesAsync(pg, InitialLoader.LoadOrder, CancellationToken.None);

            found.Should().BeEmpty();
        }
    }
}
