using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Kasir.Utils
{
    // One copy of the program per data folder. Two copies on the same kasir.db would each count
    // receipt numbers and upload, and one of them would report the till as alive for the other.
    //
    // The guard is a lock file, one per database path (the same path written another way is the
    // same path), held open for the life of the process. The operating system lets go of it when
    // the process ends, however it ends (a crash, Task Manager, a power cut), so there is never a
    // stale lock to clean up. Another install with its own data folder has its own lock file and
    // runs beside this one. The file is in the user's own application data, never next to the
    // database, so a copy or backup of the data folder is never blocked by it.
    //
    // A broken guard must never keep a till from starting: when the lock cannot be made for any
    // reason except that another copy holds it, the program starts unguarded (Guarded = false).
    public sealed class SingleInstanceGuard : IDisposable
    {
        private FileStream _lock;

        private SingleInstanceGuard(FileStream lockFile, bool acquired)
        {
            _lock = lockFile;
            Acquired = acquired;
        }

        // True = this copy may run: it holds the lock, or the guard could not be made (unguarded).
        // False = another copy of the program is using this data folder.
        public bool Acquired { get; }

        // True = this copy holds the lock; false when another copy has it or when the lock
        // could not be made.
        public bool Guarded => _lock != null;

        // Takes the lock for the data folder of databasePath, waiting up to `wait` for a copy
        // that is still shutting down. lockDirectory = where the lock files are kept (default:
        // Kasir\locks in the user's local application data); tests give their own.
        public static SingleInstanceGuard Acquire(string databasePath, TimeSpan wait, string lockDirectory = null)
        {
            string path;
            try
            {
                if (string.IsNullOrWhiteSpace(databasePath)) return new SingleInstanceGuard(null, true);
                string directory = lockDirectory ?? DefaultLockDirectory();
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, "kasir-" + Key(databasePath) + ".lock");
            }
            catch (Exception)
            {
                return new SingleInstanceGuard(null, true);
            }

            var waited = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
                    return new SingleInstanceGuard(file, true);
                }
                catch (IOException ex) when (IsHeldByAnother(ex))
                {
                    if (waited.Elapsed >= wait) return new SingleInstanceGuard(null, false);
                    Thread.Sleep(100);
                }
                catch (Exception)
                {
                    return new SingleInstanceGuard(null, true);
                }
            }
        }

        public void Dispose()
        {
            var file = Interlocked.Exchange(ref _lock, null);
            try { file?.Dispose(); } catch (IOException) { }
        }

        // The same folder under any spelling (relative parts, case on Windows) gets the same key.
        private static string Key(string databasePath)
        {
            string full = Path.GetFullPath(databasePath);
            if (OperatingSystem.IsWindows()) full = full.ToUpperInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(full));
            return Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
        }

        private static string DefaultLockDirectory()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
            return Path.Combine(local, "Kasir", "locks");
        }

        // Another process holds the file open without sharing: a sharing or lock violation on
        // Windows (the Win32 codes 32 and 33), the "try again" of the operating system (EAGAIN) on
        // the others. Any other I/O error (a full disk, a missing folder) is not another copy.
        internal static bool IsHeldByAnother(IOException ex)
        {
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException || ex is PathTooLongException) return false;
            int code = ex.HResult & 0xFFFF;
            if (OperatingSystem.IsWindows()) return code == 32 || code == 33;
            return ex.HResult == (OperatingSystem.IsLinux() ? 11 : 35);
        }
    }
}
