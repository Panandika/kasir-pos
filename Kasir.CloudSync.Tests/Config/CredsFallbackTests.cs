using System;
using System.IO;
using System.Text.Json;
using FluentAssertions;
using Kasir.Security;
using NUnit.Framework;

namespace Kasir.CloudSync.Tests.Config
{
    /// <summary>
    /// F01: the worker's lowest-priority config source must read the same
    /// encrypted store the POS setup screen writes (and migrate an old plaintext
    /// cloudsync.json), not the plaintext file directly.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class CredsFallbackTests
    {
        private string _dir = "";

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "kasir-cw-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            CloudSyncCredentialStore.DirectoryOverride = _dir;
        }

        [TearDown]
        public void TearDown()
        {
            CloudSyncCredentialStore.DirectoryOverride = null;
            try { Directory.Delete(_dir, true); } catch { }
        }

        private static CloudSyncCreds Sample() => new CloudSyncCreds
        {
            Host = "pooler.example.com", Port = 6543, Database = "postgres",
            Username = "postgres.ref", Password = "pw-1",
        };

        [Test]
        public void ReadsCredsFromProtectedStore()
        {
            CloudSyncCredentialStore.TrySave(Sample()).Should().BeTrue();

            Program.TryBuildConnFromCredsJson().Should().Be(
                "Host=pooler.example.com;Port=6543;Database=postgres;Username=postgres.ref;Password=pw-1;SslMode=Require");
        }

        [Test]
        public void MigratesLegacyPlaintextFile()
        {
            File.WriteAllText(CloudSyncCredentialStore.LegacyPlaintextPath, JsonSerializer.Serialize(Sample()));

            Program.TryBuildConnFromCredsJson().Should().Contain("Password=pw-1");
            File.Exists(CloudSyncCredentialStore.LegacyPlaintextPath).Should().BeFalse();
            File.Exists(CloudSyncCredentialStore.FilePath).Should().BeTrue();
        }

        // The uploader inside the POS tells "not set up" (nothing to retry) from "there but cannot be read
        // right now" (a locked or damaged file: the start is tried again).
        [Test]
        public void TheHostsCredentialRead_ReturnsEmptyWhenThereIsNoFile_AndTheConnectionWhenItCanRead()
        {
            Kasir.CloudSync.Hosting.CloudUploadHost.CredentialsConnectionString().Should().BeEmpty("no file: not set up");

            CloudSyncCredentialStore.TrySave(Sample()).Should().BeTrue();
            Kasir.CloudSync.Hosting.CloudUploadHost.CredentialsConnectionString().Should().Contain("Password=pw-1");
        }

        [Test]
        public void TheHostsCredentialRead_ThrowsWhenTheFileIsThereButCannotBeRead()
        {
            File.WriteAllText(CloudSyncCredentialStore.FilePath, "this is not a credentials file");

            Action read = () => Kasir.CloudSync.Hosting.CloudUploadHost.CredentialsConnectionString();

            read.Should().Throw<IOException>("a start that fails is tried again; 'no credentials' is not");
        }

        // The store is read ONCE per attempt: a file that cannot be read a moment ago and can now
        // must not be taken for "no credentials" by a second read that happens to succeed.
        [Test]
        public void TheHostsCredentialRead_ReadsTheStoreOnce_AndUsesWhatItGot()
        {
            int loads = 0;
            string Read(Func<CloudSyncCreds> load, bool filePresent) =>
                Kasir.CloudSync.Hosting.CloudUploadHost.CredentialsConnectionString(load, () => filePresent);

            Read(() => { loads++; return Sample(); }, true).Should().Contain("Password=pw-1");
            loads.Should().Be(1);

            loads = 0;
            Action unreadable = () => Read(() => { loads++; return null; }, true);
            unreadable.Should().Throw<IOException>();
            loads.Should().Be(1, "no second look that could succeed and be thrown away");

            loads = 0;
            Read(() => { loads++; return null; }, false).Should().BeEmpty("no file: not set up");
            loads.Should().Be(1);
        }

        [Test]
        public void TheHostsCredentialRead_ThrowsForAnUnreadableOlderPlaintextFileToo()
        {
            File.WriteAllText(CloudSyncCredentialStore.LegacyPlaintextPath, "this is not a credentials file");

            Action read = () => Kasir.CloudSync.Hosting.CloudUploadHost.CredentialsConnectionString();

            read.Should().Throw<IOException>();
        }

        [Test]
        public void TheHostsCredentialRead_ReturnsEmptyForAReadableFileWithMissingFields_NoRetry()
        {
            var c = Sample();
            c.Password = "";
            CloudSyncCredentialStore.TrySave(c).Should().BeTrue();

            Kasir.CloudSync.Hosting.CloudUploadHost.CredentialsConnectionString().Should().BeEmpty();
        }

        [Test]
        public void MissingOrIncomplete_ReturnsEmpty()
        {
            Program.TryBuildConnFromCredsJson().Should().BeEmpty();

            var c = Sample();
            c.Password = "";
            CloudSyncCredentialStore.TrySave(c).Should().BeTrue();
            Program.TryBuildConnFromCredsJson().Should().BeEmpty();
        }
    }
}
