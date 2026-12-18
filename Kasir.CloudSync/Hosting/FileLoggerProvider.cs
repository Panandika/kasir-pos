using System;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Hosting
{
    // A small append-only log file for the uploader inside the POS (no console there).
    // Rotates to <file>.old above 1 MB, like Kasir.Utils.CrashLog. Never throws: a log that
    // cannot be written must not take the till down.
    internal sealed class FileLoggerProvider : ILoggerProvider
    {
        public const long MaxBytes = 1024 * 1024;
        private static readonly object Gate = new object();
        private readonly string _path;

        public FileLoggerProvider(string path)
        {
            _path = path;
        }

        public ILogger CreateLogger(string categoryName) => new FileLogger(_path, categoryName);

        public void Dispose()
        {
        }

        private sealed class FileLogger : ILogger
        {
            private readonly string _path;
            private readonly string _category;

            public FileLogger(string path, string category)
            {
                _path = path;
                _category = category;
            }

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
            {
                if (!IsEnabled(logLevel) || string.IsNullOrEmpty(_path)) return;
                try
                {
                    var sb = new StringBuilder();
                    sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                      .Append(' ').Append(logLevel.ToString().ToUpperInvariant())
                      .Append(' ').Append(_category).Append(": ").AppendLine(formatter(state, exception));
                    if (exception != null) sb.AppendLine(exception.ToString());
                    lock (Gate)
                    {
                        var dir = Path.GetDirectoryName(_path);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        var info = new FileInfo(_path);
                        if (info.Exists && info.Length > MaxBytes) File.Move(_path, _path + ".old", overwrite: true);
                        File.AppendAllText(_path, sb.ToString());
                    }
                }
                catch
                {
                    // Logging must never take the till down.
                }
            }
        }
    }
}
