using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Kasir.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Npgsql;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.E2E
{
    // The price page's real database function (dashboard 0095 set_product_price, run as the
    // owner at aal2 exactly as PostgREST sets the role and claims) feeds the real till code:
    // the request it queues is fetched by PostgresPosRequestSource, applied to kasir.db,
    // marked applied, and the website's history view reports it applied. Proves the wire
    // contract (key, payload, happened_at) from both sides.
    //
    // [Explicit]: needs the dashboard's LOCAL database with migration 0095 applied
    // (`pnpm db:reset:local` in the dashboard repo, or its migrations on a throw-away Postgres):
    //   export KASIR_CLOUDSYNC_TEST_PG="Host=127.0.0.1;Port=54322;Database=postgres;Username=postgres;Password=postgres"
    //   dotnet test Kasir.CloudSync.Tests --filter "FullyQualifiedName~PriceChangeContractPostgresTests"
    // Writes to public like CrossRepoPostgresTests: its own product code and user per run. The
    // price page opens only when the cutover date is reached AND the old FoxPro sync is switched
    // off (legacy_sync_state.__control__), so both are set for the test and put back afterwards.
    // Refuses non-local hosts.
    [TestFixture]
    [Explicit("Needs the dashboard's local database via KASIR_CLOUDSYNC_TEST_PG")]
    [NonParallelizable]
    public class PriceChangeContractPostgresTests
    {
        private string _pg;
        private string _run;
        private string _code;
        private Guid _owner;
        private string _email;
        private string _cutoverBefore;
        private bool _syncRowExisted;
        private bool? _syncDisabledBefore;
        private SqliteConnection _db;

        [SetUp]
        public async Task SetUp()
        {
            _pg = Environment.GetEnvironmentVariable("KASIR_CLOUDSYNC_TEST_PG");
            if (string.IsNullOrWhiteSpace(_pg)) Assert.Ignore("KASIR_CLOUDSYNC_TEST_PG not set");
            var csb = new NpgsqlConnectionStringBuilder(_pg);
            if (csb.Host != "localhost" && csb.Host != "127.0.0.1") Assert.Ignore("refusing non-local host " + csb.Host);
            if (!Convert.ToBoolean(await Pg("SELECT to_regprocedure('public.set_product_price(text,bigint,bigint,boolean)') IS NOT NULL")))
                Assert.Ignore("dashboard migration 0095 is not applied on this database");

            _run = Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant();
            _code = "XPC" + _run;
            _owner = Guid.NewGuid();
            _email = "xpc-owner-" + _run.ToLowerInvariant() + "@test.local";

            await PgExec("INSERT INTO auth.users (id, email) VALUES (@id, @email) ON CONFLICT (id) DO NOTHING",
                ("@id", _owner), ("@email", _email));
            await PgExec("INSERT INTO public.dashboard_users (email, user_id, role) VALUES (@email, @id, 'owner') ON CONFLICT (email) DO UPDATE SET user_id = excluded.user_id, role = 'owner'",
                ("@id", _owner), ("@email", _email));
            await PgExec(@"INSERT INTO public.products (product_code, name, dept_code, status, unit, price, buying_price, cost_price)
                           VALUES (@c, @n, '10', 'A', 'PCS', 500000, 300000, 300000)",
                ("@c", _code), ("@n", "BARANG UJI HARGA " + _run));

            _cutoverBefore = (string)await Pg("SELECT value::text FROM public.store_settings WHERE key = 'pos_cutover_date'");
            await PgExec(@"DELETE FROM public.store_settings WHERE key = 'pos_cutover_date';
                           INSERT INTO public.store_settings (key, value) VALUES ('pos_cutover_date', to_jsonb((now() at time zone public.store_tz())::date::text))");

            _syncRowExisted = Convert.ToBoolean(await Pg("SELECT EXISTS (SELECT 1 FROM public.legacy_sync_state WHERE table_name = '__control__')"));
            _syncDisabledBefore = (bool?)await Pg("SELECT legacy_sync_disabled FROM public.legacy_sync_state WHERE table_name = '__control__'");
            await PgExec(@"INSERT INTO public.legacy_sync_state (table_name, legacy_sync_disabled) VALUES ('__control__', true)
                           ON CONFLICT (table_name) DO UPDATE SET legacy_sync_disabled = true");

            _db = TestDb.Create();
            new ConfigRepository(_db).Set("register_id", "01");
            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = _code, Name = "BARANG UJI HARGA " + _run, DeptCode = "10", Unit = "PCS",
                Price = 500000, BuyingPrice = 300000, CostPrice = 300000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
        }

        [TearDown]
        public async Task TearDown()
        {
            _db?.Close();
            _db?.Dispose();
            if (_pg == null || _code == null) return;
            await PgExec("DELETE FROM public.store_settings WHERE key = 'pos_cutover_date'");
            if (_cutoverBefore != null)
                await PgExec("INSERT INTO public.store_settings (key, value) VALUES ('pos_cutover_date', @v::jsonb)", ("@v", _cutoverBefore));
            if (!_syncRowExisted)
                await PgExec("DELETE FROM public.legacy_sync_state WHERE table_name = '__control__'");
            else
                await PgExec("UPDATE public.legacy_sync_state SET legacy_sync_disabled = @v WHERE table_name = '__control__'",
                    ("@v", (object)_syncDisabledBefore ?? DBNull.Value));
        }

        [Test]
        public async Task OwnerPriceChange_IsAppliedByTheTill_AtTheWebsiteTime_AndShowsAppliedOnTheWebsite()
        {
            var result = JObject.Parse(await SetPriceAsOwner(650000, 500000));
            result.Value<bool>("changed").Should().BeTrue();
            result.Value<long>("old_price").Should().Be(500000);
            result.Value<long>("new_price").Should().Be(650000);
            DateTimeOffset changedAt = DateTimeOffset.Parse(result.Value<string>("changed_at"), CultureInfo.InvariantCulture);

            (await Pg("SELECT price FROM public.products WHERE product_code = @c", ("@c", _code))).Should().Be(650000L);
            (await Pg("SELECT status FROM public.v_product_price_changes WHERE product_code = @c", ("@c", _code))).Should().Be("pending");

            var source = new ScopedPosRequestSource(_pg, r => r.ProductCode == _code);
            var pull = new PullService(_db, source, NullLogger<PullService>.Instance);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1);

            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(650000);
            SqlHelper.ExecuteScalar<string>(_db, "SELECT changed_at FROM products WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(changedAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    "the till stamps the change with the website's time, in store time");
            SqlHelper.ExecuteScalar<string>(_db, "SELECT old_value || '>' || value FROM price_history WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be("500000>650000");

            (await Pg("SELECT status FROM public.v_product_price_changes WHERE product_code = @c", ("@c", _code))).Should().Be("applied");
            Convert.ToBoolean(await Pg(
                "SELECT abs(extract(epoch FROM now() - applied_at)) < 60 FROM public.v_product_price_changes WHERE product_code = @c",
                ("@c", _code))).Should().BeTrue("the applied time is the database's, not the till's clock");

            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM price_history").Should().Be(1);
        }

        [Test]
        public async Task TwoOwnerChanges_ReachTheTillInOrder_AndTheLastPriceWins()
        {
            await SetPriceAsOwner(650000, 500000);
            await SetPriceAsOwner(700000, 650000);

            var source = new ScopedPosRequestSource(_pg, r => r.ProductCode == _code);
            var pull = new PullService(_db, source, NullLogger<PullService>.Instance);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(2);

            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(700000);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT COUNT(*) FROM price_history WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(2);
        }

        // The till refuses a price it can never apply (here a price level it does not sell). The website
        // must not stay apart from the till: its price goes back to the old one, the history says so, and
        // the same price can be submitted again.
        [Test]
        public async Task ARefusedPriceChange_PutsTheWebsitePriceBack_AndTheSamePriceCanBeSentAgain()
        {
            await SetPriceAsOwner(650000, 500000);
            await PgExec(@"UPDATE public.pos_stock_requests SET payload = jsonb_set(payload, '{price_level}', '5')
                           WHERE product_code = @c AND request_kind = 'PRICE_CHANGE'", ("@c", _code));

            var source = new ScopedPosRequestSource(_pg, r => r.ProductCode == _code);
            var pull = new PullService(_db, source, NullLogger<PullService>.Instance);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);
            pull.LastResult.Rejected.Should().HaveCount(1);

            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(500000, "the till kept its price");
            (await Pg("SELECT price FROM public.products WHERE product_code = @c", ("@c", _code)))
                .Should().Be(500000L, "the website price went back to what the till still has");
            (await Pg("SELECT status FROM public.v_product_price_changes WHERE product_code = @c", ("@c", _code))).Should().Be("failed");
            (await Pg("SELECT price_reverted_to FROM public.v_product_price_changes WHERE product_code = @c", ("@c", _code))).Should().Be(500000L);

            await SetPriceAsOwner(650000, 500000);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1);
            SqlHelper.ExecuteScalar<long>(_db, "SELECT price FROM products WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(650000);
        }

        // Closed gate: the date is reached but the old FoxPro sync is still on, so the database
        // refuses the change even though the date passed.
        [Test]
        public async Task WhileTheFoxProSyncIsStillOn_TheDatabaseRefusesAPriceChange()
        {
            await PgExec("UPDATE public.legacy_sync_state SET legacy_sync_disabled = false WHERE table_name = '__control__'");

            var act = async () => await SetPriceAsOwner(650000, 500000);

            (await act.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should().Contain("sync legacy (FoxPro) masih aktif");
            (await Pg("SELECT price FROM public.products WHERE product_code = @c", ("@c", _code))).Should().Be(500000L);
        }

        // A second till, restored from a snapshot taken before any change: it holds Rp 5.000, an empty
        // applied_requests and the marker the restore leaves for the price catch-up. The first till (_db) is
        // the old one that applied the website's changes.
        private SqliteConnection RestoredTill()
        {
            var db = TestDb.Create();
            var config = new ConfigRepository(db);
            config.Set("register_id", "01");
            config.Set(PullService.PriceCatchUpPendingKey, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            new ProductRepository(db).InsertFromSystem(new Product
            {
                ProductCode = _code, Name = "BARANG UJI HARGA " + _run, DeptCode = "10", Unit = "PCS",
                Price = 500000, BuyingPrice = 300000, CostPrice = 300000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
            SqlHelper.ExecuteNonQuery(db, "UPDATE products SET changed_at = @t",
                SqlHelper.Param("@t", DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)));
            return db;
        }

        private long TillPrice(SqliteConnection db) =>
            SqlHelper.ExecuteScalar<long>(db, "SELECT price FROM products WHERE product_code = @c", SqlHelper.Param("@c", _code));

        // The old till applied the website's changes; a till restored from an older snapshot is brought to the
        // price the website holds, through the real query (products joined for the price it holds now).
        [Test]
        public async Task ARestoredTill_IsBroughtToThePriceTheWebsiteHolds()
        {
            await SetPriceAsOwner(650000, 500000);
            await SetPriceAsOwner(700000, 650000);
            var source = new ScopedPosRequestSource(_pg, r => r.ProductCode == _code);
            await new PullService(_db, source, NullLogger<PullService>.Instance).TickAsync(CancellationToken.None);

            using var restored = RestoredTill();
            var pull = new PullService(restored, source, NullLogger<PullService>.Instance);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(0);

            TillPrice(restored).Should().Be(700000);
            pull.LastResult.PriceCatchUp.Should().HaveCount(1);
            SqlHelper.ExecuteScalar<long>(restored, "SELECT COUNT(*) FROM price_history WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(1, "one write, for the price the website ended on");
            new ConfigRepository(restored).Get(PullService.PriceCatchUpPendingKey).Should().BeEmpty();
        }

        // 6.500 was applied by the old till; 7.000 was asked for after that and is still waiting. The website now
        // holds 7.000, so the applied 6.500 is not what it holds: the restored till must not go to 6.500 first
        // (or stay there): it applies the waiting 7.000 and its history shows that one write only.
        [Test]
        public async Task ARestoredTill_IsNotMovedToAPriceTheWebsiteHasMovedOnFrom()
        {
            await SetPriceAsOwner(650000, 500000);
            var source = new ScopedPosRequestSource(_pg, r => r.ProductCode == _code);
            await new PullService(_db, source, NullLogger<PullService>.Instance).TickAsync(CancellationToken.None);
            await SetPriceAsOwner(700000, 650000);

            using var restored = RestoredTill();
            var pull = new PullService(restored, source, NullLogger<PullService>.Instance);
            (await pull.TickAsync(CancellationToken.None)).Should().Be(1, "the waiting change applies in the normal way");

            pull.LastResult.PriceCatchUp.Should().BeEmpty();
            TillPrice(restored).Should().Be(700000);
            SqlHelper.ExecuteScalar<long>(restored, "SELECT COUNT(*) FROM price_history WHERE product_code = @c", SqlHelper.Param("@c", _code))
                .Should().Be(1, "6.500 was never written");
        }

        // 6.500 applied, 7.000 refused by the till: the website put 6.500 back, so 6.500 is what a restored till gets.
        [Test]
        public async Task ARestoredTill_GetsThePriceTheWebsitePutBackAfterARefusal()
        {
            await SetPriceAsOwner(650000, 500000);
            var source = new ScopedPosRequestSource(_pg, r => r.ProductCode == _code);
            await new PullService(_db, source, NullLogger<PullService>.Instance).TickAsync(CancellationToken.None);
            await SetPriceAsOwner(700000, 650000);
            await PgExec(@"UPDATE public.pos_stock_requests SET payload = jsonb_set(payload, '{price_level}', '5')
                           WHERE product_code = @c AND request_kind = 'PRICE_CHANGE' AND applied_at IS NULL", ("@c", _code));
            await new PullService(_db, source, NullLogger<PullService>.Instance).TickAsync(CancellationToken.None);
            (await Pg("SELECT price FROM public.products WHERE product_code = @c", ("@c", _code))).Should().Be(650000L);

            using var restored = RestoredTill();
            var pull = new PullService(restored, source, NullLogger<PullService>.Instance);
            await pull.TickAsync(CancellationToken.None);

            TillPrice(restored).Should().Be(650000);
        }

        // Runs the RPC the way PostgREST does for a signed-in owner: role authenticated, JWT
        // claims with the aal2 session level, one transaction.
        private async Task<string> SetPriceAsOwner(long newPrice, long expectedOld)
        {
            await using var conn = new NpgsqlConnection(_pg);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var role = new NpgsqlCommand("SET LOCAL ROLE authenticated", conn, tx)) await role.ExecuteNonQueryAsync();
            string claims = new JObject { ["sub"] = _owner.ToString(), ["role"] = "authenticated", ["aal"] = "aal2" }.ToString(Newtonsoft.Json.Formatting.None);
            await using (var jwt = new NpgsqlCommand("SELECT set_config('request.jwt.claims', @c, true)", conn, tx))
            {
                jwt.Parameters.AddWithValue("@c", claims);
                await jwt.ExecuteScalarAsync();
            }
            string json;
            await using (var rpc = new NpgsqlCommand("SELECT public.set_product_price(@c, @n, @o, false)::text", conn, tx))
            {
                rpc.Parameters.AddWithValue("@c", _code);
                rpc.Parameters.AddWithValue("@n", newPrice);
                rpc.Parameters.AddWithValue("@o", expectedOld);
                json = (string)await rpc.ExecuteScalarAsync();
            }
            await tx.CommitAsync();
            return json;
        }

        private async Task<object> Pg(string sql, params (string, object)[] args)
        {
            await using var conn = new NpgsqlConnection(_pg);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
            var r = await cmd.ExecuteScalarAsync();
            return r is DBNull ? null : r;
        }

        private async Task PgExec(string sql, params (string, object)[] args)
        {
            await using var conn = new NpgsqlConnection(_pg);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
