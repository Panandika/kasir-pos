using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Kasir.Utils;
using NUnit.Framework;

namespace Kasir.Core.Tests.Utils
{
    // One copy of the program per data folder. Two copies would each count receipt numbers and
    // upload, and one would report the till as alive for the other.
    [TestFixture]
    public class SingleInstanceGuardTests
    {
        private string _dir;
        private string _locks;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "kasir-single-" + Guid.NewGuid().ToString("N"));
            _locks = Path.Combine(_dir, "locks");
            Directory.CreateDirectory(_dir);
        }

        [TearDown]
        public void TearDown()
        {
            try { Directory.Delete(_dir, true); } catch { /* temp folder; best effort */ }
        }

        private string Db(string install) => Path.Combine(_dir, install, "data", "kasir.db");

        [Test]
        public void TheFirstCopy_IsLetIn_AndASecondCopyOfTheSameDataFolder_IsNot()
        {
            using var first = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);
            using var second = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);

            first.Acquired.Should().BeTrue();
            first.Guarded.Should().BeTrue();
            second.Acquired.Should().BeFalse("another copy is using this data folder");
        }

        [Test]
        public void AnotherInstallWithItsOwnDataFolder_RunsBesideIt()
        {
            using var klr01 = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);
            using var testPos = SingleInstanceGuard.Acquire(Db("pos-test"), TimeSpan.Zero, _locks);

            klr01.Acquired.Should().BeTrue();
            testPos.Acquired.Should().BeTrue("a different data folder is a different till");
        }

        [Test]
        public void TheSameFolderWrittenAnotherWay_IsTheSameFolder()
        {
            using var first = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);
            var other = Path.Combine(_dir, "pos", "extra", "..", "data", "kasir.db");
            using var second = SingleInstanceGuard.Acquire(other, TimeSpan.Zero, _locks);

            second.Acquired.Should().BeFalse();
        }

        [Test]
        public void WhenTheFirstCopyEnds_TheNextOneIsLetIn()
        {
            var first = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);
            first.Dispose();

            using var second = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);

            second.Acquired.Should().BeTrue();
        }

        // A lock file left behind by a program that crashed (or a power cut) holds nothing: the
        // operating system let go of it. Nothing needs cleaning up.
        [Test]
        public void ALockFileLeftBehind_DoesNotBlock()
        {
            using (var left = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks)) { left.Acquired.Should().BeTrue(); }
            Directory.GetFiles(_locks).Should().HaveCount(1, "the file stays; only the hold ends");

            using var next = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);

            next.Acquired.Should().BeTrue();
        }

        // The copy that is still shutting down (a clean close takes a few seconds) must not turn the
        // next start away.
        [Test]
        public async Task ASecondCopy_WaitsForAFirstOneThatIsLeaving()
        {
            var first = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);
            var leaving = Task.Run(async () => { await Task.Delay(300); first.Dispose(); });

            using var second = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.FromSeconds(10), _locks);
            await leaving;

            second.Acquired.Should().BeTrue();
        }

        [Test]
        public void TheWait_IsBounded()
        {
            using var first = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);
            var started = DateTime.UtcNow;

            using var second = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.FromMilliseconds(600), _locks);

            second.Acquired.Should().BeFalse();
            (DateTime.UtcNow - started).Should().BeGreaterOrEqualTo(TimeSpan.FromMilliseconds(500)).And.BeLessThan(TimeSpan.FromSeconds(10));
        }

        // A till must never be locked out by the guard itself: if the lock cannot be made at all
        // (a folder that cannot be created, no rights), the program starts, unguarded.
        [Test]
        public void IfTheLockCannotBeMade_TheProgramStarts_Unguarded()
        {
            var aFile = Path.Combine(_dir, "not-a-folder");
            File.WriteAllText(aFile, "x");

            using var guard = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, Path.Combine(aFile, "locks"));

            guard.Acquired.Should().BeTrue("a broken guard must not keep the till from starting");
            guard.Guarded.Should().BeFalse();
        }

        // Any other failure to open the lock file (here: something that is not a file sits where it
        // belongs) also starts the program, unguarded; it is never taken for another copy.
        [Test]
        public void AnErrorThatIsNotAnotherCopy_StartsUnguarded_WithoutWaiting()
        {
            using (var first = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks)) { }
            var lockFile = Directory.GetFiles(_locks, "kasir-*.lock").Single();
            File.Delete(lockFile);
            Directory.CreateDirectory(lockFile);
            var started = DateTime.UtcNow;

            using var guard = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.FromSeconds(5), _locks);

            guard.Acquired.Should().BeTrue();
            guard.Guarded.Should().BeFalse();
            (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(4), "it is not a copy that is about to end");
        }

        [Test]
        public void OnlyASharingProblem_IsTakenForAnotherCopy()
        {
            SingleInstanceGuard.IsHeldByAnother(new FileNotFoundException()).Should().BeFalse();
            SingleInstanceGuard.IsHeldByAnother(new DirectoryNotFoundException()).Should().BeFalse();
            SingleInstanceGuard.IsHeldByAnother(new PathTooLongException()).Should().BeFalse();
            if (OperatingSystem.IsWindows())
            {
                SingleInstanceGuard.IsHeldByAnother(new IOException("in use", unchecked((int)0x80070020))).Should().BeTrue("sharing violation");
                SingleInstanceGuard.IsHeldByAnother(new IOException("locked", unchecked((int)0x80070021))).Should().BeTrue("lock violation");
                SingleInstanceGuard.IsHeldByAnother(new IOException("full", unchecked((int)0x80070070))).Should().BeFalse("disk full");
            }
            else
            {
                // A lock held by another process surfaces as the operating system's "try again"
                // (EAGAIN: 35 on macOS and the BSDs, 11 on Linux); any other I/O error is not that.
                int busy = OperatingSystem.IsLinux() ? 11 : 35;
                SingleInstanceGuard.IsHeldByAnother(new IOException("in use", busy)).Should().BeTrue();
                SingleInstanceGuard.IsHeldByAnother(new IOException("disk full", 28)).Should().BeFalse("an error that is not a lock is never another copy");
                SingleInstanceGuard.IsHeldByAnother(new IOException("no reason given")).Should().BeFalse();
            }
        }

        [Test]
        public void ADatabasePathThatIsNotUsable_StartsUnguarded()
        {
            using var guard = SingleInstanceGuard.Acquire("", TimeSpan.Zero, _locks);

            guard.Acquired.Should().BeTrue();
            guard.Guarded.Should().BeFalse();
        }

        [Test]
        public void TheLockFile_IsNotInsideTheDataFolder_SoACopyOfThatFolderIsNeverBlockedByIt()
        {
            using var guard = SingleInstanceGuard.Acquire(Db("pos"), TimeSpan.Zero, _locks);

            Directory.Exists(Path.GetDirectoryName(Db("pos"))).Should().BeFalse("nothing is created next to the database");
            Directory.GetFiles(_locks).Should().ContainSingle();
        }
    }
}
