using System;
using System.IO;
using System.Reflection;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using FluentAssertions;
using Kasir.Data;

namespace Kasir.Tests.Data
{
    // Step 0 safety: under WAL, synchronous=NORMAL does not fsync the WAL on commit, so a
    // sale committed just before a power cut can vanish together with the receipt
    // counter increment. Every connection to the live till database must run FULL (2).
    [TestFixture]
    [NonParallelizable]
    public class DbConnectionDurabilityTests
    {
        private const long SynchronousFull = 2;

        private static readonly string DataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");

        [SetUp]
        public void SetUp()
        {
            ResetDbConnection();
            if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
            DbConnection.FirstRunHandler = () => new FirstRunResult { Choice = "seed" };
            DbConnection.InitializeDatabase();
        }

        [TearDown]
        public void TearDown()
        {
            ResetDbConnection();
            if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
        }

        private static void ResetDbConnection()
        {
            DbConnection.CloseConnection();
            SqliteConnection.ClearAllPools();
            typeof(DbConnection).GetProperty(nameof(DbConnection.IsInitialized))
                .SetValue(null, false);
            typeof(DbConnection).GetField("_uiThreadId", BindingFlags.NonPublic | BindingFlags.Static)
                .SetValue(null, 0);
            DbConnection.FirstRunHandler = null;
        }

        private static long Pragma(SqliteConnection conn, string name)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA " + name + ";";
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
        }

        [Test]
        public void GetConnection_UsesSynchronousFull()
        {
            Pragma(DbConnection.GetConnection(), "synchronous").Should().Be(SynchronousFull);
        }

        [Test]
        public void CreateConnection_UsesSynchronousFull()
        {
            using (var conn = DbConnection.CreateConnection())
            {
                Pragma(conn, "synchronous").Should().Be(SynchronousFull);
            }
        }
    }
}
