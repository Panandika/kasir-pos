using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Health
{
    // The copy of the dashboard's table and two functions that the Postgres tests run against
    // (till_heartbeat.fixture.sql) is checked on every plain test run, no database needed.
    //
    // What this protects: the three statements (table, till_heartbeat_report, till_alive_banner)
    // cannot be edited on one side only. The dashboard repository holds the same fingerprint of
    // its migration (src/lib/__tests__/till-heartbeat-sql.test.ts), so changing the migration
    // fails the build there until the copy here and both constants are updated together.
    //
    // What it does not protect: the grants, row level security, comments and the banner view of
    // the migration (not part of the fingerprint); that the migration was applied to the live
    // database; and that the till's code matches what the function does. The Postgres tests
    // (Step4AlivePostgresTests, run in CI against a local Postgres) cover the last one.
    [TestFixture]
    public class TillHeartbeatFixtureTests
    {
        internal static readonly string[] Statements =
        {
            @"create table if not exists public\.till_heartbeat \(.*?\n\);",
            @"create or replace function public\.till_heartbeat_report\(.*?\n\$\$;",
            @"create or replace function public\.till_alive_banner\(.*?\n\$\$;"
        };

        // The three statements, one way of writing them down: line ends and trailing blanks do not
        // count.
        internal const string MigrationFingerprint = "a269b75b20be79d6b5e0cbff4ff89e021336d6259f5930dd07649d9da91d7ed9";

        internal static string FixtureSql() => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "Health", "till_heartbeat.fixture.sql"));

        internal static string Fingerprint(string sql)
        {
            var parts = Statements.Select(pattern =>
            {
                var m = Regex.Match(sql, pattern, RegexOptions.Singleline);
                m.Success.Should().BeTrue("the text has " + pattern);
                return string.Join("\n", m.Value.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd(' ', '\t')));
            });
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n\n", parts)));
            return string.Concat(bytes.Select(b => b.ToString("x2")));
        }

        [Test]
        public void TheFixture_HasTheFingerprintTheDashboardHolds()
        {
            Fingerprint(FixtureSql()).Should().Be(MigrationFingerprint,
                "till_heartbeat.fixture.sql must be the table and the two functions of the dashboard's 0094_till_heartbeat.sql, " +
                "and the same fingerprint is in the dashboard's src/lib/__tests__/till-heartbeat-sql.test.ts: " +
                "when the migration changes, copy the three statements here and update both constants");
        }

        [Test]
        public void TheFingerprint_NoticesAChangeInAnyOfTheThreeStatements_ButNotLineEndsOrTrailingBlanks()
        {
            var sql = FixtureSql();
            foreach (var (from, to) in new[]
            {
                ("interval '30 minutes'", "interval '31 minutes'"),
                ("text := left(nullif", "text := right(nullif"),
                ("not null default '{}'", "not null default '{x}'")
            })
            {
                sql.Should().Contain(from);
                Fingerprint(sql.Replace(from, to)).Should().NotBe(MigrationFingerprint, "a change in '" + from + "' is noticed");
            }

            Fingerprint(sql.Replace("\n", " \r\n")).Should().Be(MigrationFingerprint);
        }
    }
}
