using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.CloudSync.Pull;
using Kasir.CloudSync.Tests.TestHelpers;
using Kasir.Data;
using Kasir.Data.Repositories;
using Kasir.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Pull
{
    // A request_kind this build does not know (the website is newer than the till, e.g. the price
    // page was released before this till build): it stays pending exactly as it is, it holds nothing
    // back, it does not fill the batch, and it is logged once per kind, not every tick.
    [TestFixture]
    public class PullUnknownKindTests
    {
        private static readonly TimeSpan Wita = TimeSpan.FromHours(8);

        private SqliteConnection _db;
        private InMemoryPosRequestSource _source;
        private Capture _log;

        private sealed class Capture : ILogger<PullService>
        {
            public List<string> Warnings { get; } = new List<string>();
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception ex, Func<TState, Exception, string> formatter)
            {
                if (level >= LogLevel.Warning) Warnings.Add(formatter(state, ex));
            }
        }

        [SetUp]
        public void SetUp()
        {
            _db = TestDb.Create();
            new ConfigRepository(_db).Set("register_id", "01");
            new ProductRepository(_db).InsertFromSystem(new Product
            {
                ProductCode = "P001", Name = "P001", Price = 500000, CostPrice = 300000,
                Status = "A", OpenPrice = "N", VatFlag = "N", LuxuryTaxFlag = "N", IsConsignment = "N"
            });
            _source = new InMemoryPosRequestSource();
            _log = new Capture();
        }

        [TearDown]
        public void TearDown()
        {
            _db.Close();
            _db.Dispose();
        }

        private PullService NewPull(int batch = 200) => new PullService(_db, _source, _log, batch,
            () => new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero));

        private static DateTimeOffset At(int hour) => new DateTimeOffset(2026, 12, 21, hour, 0, 0, Wita);

        private PosStockRequest Future(string kind, string code, int hour) =>
            _source.Add(new PosStockRequest
            {
                RequestKind = kind, IdempotencyKey = kind + ":" + code + ":" + hour, ProductCode = code,
                PayloadJson = "{}", HappenedAt = At(hour), CreatedAt = At(hour)
            });

        private PosStockRequest Purchase(string code, int hour) =>
            _source.Add(new PosStockRequest
            {
                RequestKind = PosRequestKinds.Purchase, IdempotencyKey = "PURCHASE:" + code + ":" + hour, ProductCode = code,
                Qty = 600, UnitCost = 300000, VendorCode = "V001", DocNo = "RCV-" + hour,
                PayloadJson = "{}", HappenedAt = At(hour), CreatedAt = At(hour)
            });

        [Test]
        public async Task an_unknown_kind_is_left_pending_and_holds_nothing_back()
        {
            var future = Future("FUTURE_KIND", "P001", 8);
            var purchase = Purchase("P001", 9);
            var pull = NewPull();

            (await pull.TickAsync(CancellationToken.None)).Should().Be(1);

            pull.LastResult.UnknownKind.Should().Equal(future.Id);
            pull.LastResult.HeldBack.Should().BeEmpty("the receipt of the same product is not held for an unknown kind");
            pull.LastResult.Failed.Should().BeEmpty();
            _source.RowOf(purchase.Id).AppliedAt.Should().NotBeNull();
            _source.RowOf(future.Id).AppliedAt.Should().BeNull();
            _source.RowOf(future.Id).FailedAt.Should().BeNull("an unknown kind is not a rejection: a newer till will apply it");
            _source.RowOf(future.Id).MarkCalls.Should().Be(0);
        }

        [Test]
        public async Task it_is_logged_once_per_kind_not_every_tick()
        {
            Future("FUTURE_KIND", "P001", 8);
            Future("FUTURE_KIND", "P001", 9);
            Future("OTHER_FUTURE", "P001", 10);
            var pull = NewPull();

            await pull.TickAsync(CancellationToken.None);
            await pull.TickAsync(CancellationToken.None);
            await pull.TickAsync(CancellationToken.None);

            _log.Warnings.Count(m => m.Contains("FUTURE_KIND")).Should().Be(1);
            _log.Warnings.Count(m => m.Contains("OTHER_FUTURE")).Should().Be(1);
            _log.Warnings.Single(m => m.Contains("FUTURE_KIND")).Should().Contain("not known to this build");
        }

        [Test]
        public async Task a_pile_of_unknown_kinds_cannot_fill_the_batch_and_starve_the_requests_that_can_be_applied()
        {
            for (int i = 1; i <= 5; i++) Future("FUTURE_KIND", "P001", i);
            var purchase = Purchase("P001", 9);
            var pull = NewPull(batch: 3);

            (await pull.TickAsync(CancellationToken.None)).Should().Be(1, "the known request is in the first batch although it is the newest");

            _source.RowOf(purchase.Id).AppliedAt.Should().NotBeNull();
        }

        // Every public string constant of PosRequestKinds, found by reflection: a kind added there but left
        // out of All (which drives the skip and the fetch order) is caught here, not at the till.
        private static List<string> DeclaredKinds() =>
            typeof(PosRequestKinds).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue())
                .ToList();

        [Test]
        public void all_lists_exactly_the_declared_kinds()
        {
            DeclaredKinds().Should().NotBeEmpty();
            PosRequestKinds.All.Should().BeEquivalentTo(DeclaredKinds());
        }

        [Test]
        public void every_kind_the_applier_dispatches_is_a_known_kind()
        {
            // PosRequestKinds.All drives both the skip and the fetch order; a kind added to Dispatch
            // but not to All would be skipped for ever. Bad data throws, but never "unknown request_kind".
            var applier = new PosRequestApplier(_db);
            foreach (var kind in DeclaredKinds())
            {
                PosRequestKinds.All.Should().Contain(kind, "every declared kind is in All");
                PosRequestKinds.IsKnown(kind).Should().BeTrue();
                PosRequestKinds.Priority(kind).Should().BeLessThan(9, "kind " + kind + " has an apply order");
                try
                {
                    applier.Apply(new PosStockRequest
                    {
                        RequestKind = kind, IdempotencyKey = kind + ":probe", ProductCode = "P001", PayloadJson = "{}",
                        HappenedAt = At(9), CreatedAt = At(9)
                    });
                }
                catch (Exception ex)
                {
                    ex.Message.Should().NotContain("unknown request_kind", "kind " + kind);
                }
            }
            Assert.Throws<PosRequestApplyException>(() => applier.Apply(new PosStockRequest
            {
                RequestKind = "FUTURE_KIND", IdempotencyKey = "FUTURE_KIND:probe", ProductCode = "P001", PayloadJson = "{}"
            })).Message.Should().Contain("unknown request_kind");
            PosRequestKinds.IsKnown("FUTURE_KIND").Should().BeFalse();
            PosRequestKinds.IsKnown(null).Should().BeFalse();
        }
    }
}
