// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace Stowage.Daemon;

/// <summary>
/// Writes the service's log to a file the user can read, keeping one older file beside it. The sync engine's
/// own messages leave file names out ("&lt;private&gt;"); Stowage's leave out paths.
/// </summary>
internal sealed class FileLoggerProvider : ILoggerProvider, ILoggerFactory
{
    private const long MaxBytes = 10 * 1024 * 1024;

    private readonly string _path;
    private readonly LogLevel _minimum;
    private readonly Lock _lock = new();
    private StreamWriter _writer;

    public FileLoggerProvider(string path, LogLevel minimum)
    {
        _path = path;
        _minimum = minimum;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _writer = Open();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName[(categoryName.LastIndexOf('.') + 1)..]);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _writer.Dispose();
        }
    }

    private StreamWriter Open()
    {
        var stream = new FileStream(_path, new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });

        return new StreamWriter(stream) { AutoFlush = true };
    }

    private void Write(string line)
    {
        lock (_lock)
        {
            if (_writer.BaseStream.Length > MaxBytes)
            {
                _writer.Dispose();
                File.Move(_path, _path + ".1", overwrite: true);
                _writer = Open();
            }

            _writer.WriteLine(line);
        }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= owner._minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var text = $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} {logLevel,-11} {category}: {formatter(state, exception)}";
            if (exception is not null)
            {
                text += $"\n    {exception.GetType().Name}: {exception.Message}\n{exception.StackTrace}";
            }

            owner.Write(text);
        }
    }
}
