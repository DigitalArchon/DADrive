// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Tests;

/// <summary>Keeps what is logged, to show when a test fails.</summary>
internal sealed class RecordingLogger(bool keepOnlyRecent = false) : ILoggerProvider, ILogger
{
    internal const int RecentLineLimit = 1000;
    private readonly Lock _historyLock = new();

    public ConcurrentQueue<string> Lines { get; } = new();

    public ILoggerFactory Factory()
    {
        var factory = new LoggerFactory();
        factory.AddProvider(this);

        return factory;
    }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {logLevel} {formatter(state, exception)}{(exception is null ? string.Empty : " " + exception.ToString())}";

        if (!keepOnlyRecent)
        {
            Lines.Enqueue(line);
            return;
        }

        lock (_historyLock)
        {
            if (Lines.Count >= RecentLineLimit)
            {
                Lines.TryDequeue(out _);
            }

            Lines.Enqueue(line);
        }
    }

    public void Dispose()
    {
    }
}
