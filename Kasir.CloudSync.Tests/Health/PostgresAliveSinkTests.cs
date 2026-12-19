using System;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Kasir.CloudSync.Health;
using Npgsql;
using NpgsqlTypes;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Health
{
    // How a refused beat is explained in the log (no database needed).
    [TestFixture]
    public class PostgresAliveSinkTests
    {
        private static PostgresException Refusal(string sqlState, string message) =>
            new PostgresException(message, "ERROR", "ERROR", sqlState);

        [Test]
        public void AMissingGrant_NamesTheGrantAndTheRunbook()
        {
            var text = PostgresAliveSink.Explain(Refusal("42501", "permission denied for function till_heartbeat_report"));

            text.Should().Contain("EXECUTE").And.Contain("till_heartbeat_report").And.Contain("RUNBOOK");
        }

        [Test]
        public void AMissingFunction_SaysTheWebsiteNeedsMigration0094()
        {
            var text = PostgresAliveSink.Explain(Refusal("42883", "function till_heartbeat_report(...) does not exist"));

            text.Should().Contain("0094");
        }

        [Test]
        public void AnythingElse_IsLeftAlone()
        {
            PostgresAliveSink.Explain(Refusal("22023", "register id must be 1-16 letters")).Should().BeNull();
            PostgresAliveSink.Explain(new TimeoutException("x")).Should().BeNull();
        }

        // The call is positional: till_heartbeat_report(register, is_test, session, seq, closing,
        // unsent, unsent_stuck, conflicts, till clock, version). The order and the types here are
        // what the website's function (dashboard migration 0094) is declared with.
        [Test]
        public void TheCall_PassesTenArguments_InTheOrderOfTheFunction_WithTheirTypes()
        {
            var clock = new DateTime(2026, 12, 18, 3, 4, 5, DateTimeKind.Utc);
            var report = new AliveReport("01", false, "sess-1", 7, true, 12, true, 3, clock, "2.13.0");

            using var cmd = PostgresAliveSink.BuildCommand(report);

            var names = Regex.Matches(cmd.CommandText, @"@(\w+)").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            cmd.CommandText.Should().StartWith("SELECT till_heartbeat_report(");
            names.Should().Equal("reg", "test", "sess", "seq", "closing", "unsent", "stuck", "conflicts", "clock", "version");
            var byName = cmd.Parameters.Cast<NpgsqlParameter>().ToDictionary(p => p.ParameterName);
            byName.Keys.Should().BeEquivalentTo(names);
            byName["reg"].NpgsqlDbType.Should().Be(NpgsqlDbType.Text);
            byName["test"].NpgsqlDbType.Should().Be(NpgsqlDbType.Boolean);
            byName["sess"].NpgsqlDbType.Should().Be(NpgsqlDbType.Text);
            byName["seq"].NpgsqlDbType.Should().Be(NpgsqlDbType.Bigint);
            byName["closing"].NpgsqlDbType.Should().Be(NpgsqlDbType.Boolean);
            byName["unsent"].NpgsqlDbType.Should().Be(NpgsqlDbType.Integer);
            byName["stuck"].NpgsqlDbType.Should().Be(NpgsqlDbType.Boolean);
            byName["conflicts"].NpgsqlDbType.Should().Be(NpgsqlDbType.Integer);
            byName["clock"].NpgsqlDbType.Should().Be(NpgsqlDbType.TimestampTz);
            byName["version"].NpgsqlDbType.Should().Be(NpgsqlDbType.Text);
            byName["unsent"].Value.Should().Be(12);
            byName["stuck"].Value.Should().Be(true);
            byName["conflicts"].Value.Should().Be(3);
            byName["closing"].Value.Should().Be(true);
        }

        [Test]
        public void UnknownValues_GoAsNull_NeverAsZeroOrFalse()
        {
            var report = new AliveReport("01", false, "sess-1", 1, false, null, null, null, DateTime.UtcNow, null);

            using var cmd = PostgresAliveSink.BuildCommand(report);

            cmd.Parameters["unsent"].Value.Should().Be(DBNull.Value, "an unknown count is not zero");
            cmd.Parameters["stuck"].Value.Should().Be(DBNull.Value, "unknown is not 'moving'");
            cmd.Parameters["conflicts"].Value.Should().Be(DBNull.Value);
            cmd.Parameters["version"].Value.Should().Be(DBNull.Value);
        }

        // What the website's function answers (dashboard migration 0094): a word per outcome. An answer
        // this version does not know (an older function that returns nothing) counts as accepted.
        [Test]
        public void TheAnswerOfTheWebsite_IsReadAsAWordPerOutcome()
        {
            PostgresAliveSink.ParseAck("accepted").Should().Be(AliveAck.Accepted);
            PostgresAliveSink.ParseAck("ignored_old_seq").Should().Be(AliveAck.IgnoredOldSeq);
            PostgresAliveSink.ParseAck("ignored_other_session").Should().Be(AliveAck.IgnoredOtherSession);
        }

        [Test]
        public void AnAnswerThisVersionDoesNotKnow_CountsAsAccepted()
        {
            PostgresAliveSink.ParseAck(null).Should().Be(AliveAck.Accepted, "no value: an earlier function that returns nothing");
            PostgresAliveSink.ParseAck(DBNull.Value).Should().Be(AliveAck.Accepted);
            PostgresAliveSink.ParseAck("something_new").Should().Be(AliveAck.Accepted);
            PostgresAliveSink.ParseAck(42).Should().Be(AliveAck.Accepted);
        }

        [Test]
        public void ABrokenConnectionString_IsAnErrorOfTheBeat_NotOfTheConstructor()
        {
            Func<PostgresAliveSink> make = () => new PostgresAliveSink("this is not a connection string");

            make.Should().NotThrow("a bad alive setup must never stop the uploader from starting");
        }
    }
}
