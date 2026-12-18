// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Logging;

/// <summary>Turns the detailed log on and off.</summary>
public interface IDetailedLog
{
    /// <summary>The file the detailed log is written to while it is on.</summary>
    string Location { get; }

    /// <summary>On: every message is written in full, to a file of its own. Off: that file is deleted.</summary>
    void Set(bool on);
}

/// <summary>
/// Writes the service's log to a file the user can read and pass on, keeping one older file beside it.
/// </summary>
/// <remarks>
/// <para>
/// The normal log holds nothing private. Proton's components write "&lt;private&gt;" in place of file names and
/// the account's address unless debug messages are wanted; DA Drive's own messages leave paths out, and a value
/// passed under a name that says it is one (<see cref="NameKeys"/>) is written as "&lt;private&gt;" all the same; and
/// the text of an error is left out when it holds a path or a quoted name, as the system's errors name the file they
/// are about and DA Drive's own quote the item's name. Routine HTTP
/// messages (four for every request) are left out too, so that the log keeps more than the last few minutes.
/// </para>
/// <para>
/// The detailed log, for troubleshooting, is off unless the user turns it on in Settings. While it is on, every
/// message goes in full to a file of its own instead of the normal log: with debug messages wanted, Proton's
/// components write names and the address out, so nothing of that time can go into the normal log. Turning it off
/// deletes that file.
/// </para>
/// </remarks>
public sealed class FileLoggerProvider : ILoggerProvider, ILoggerFactory, IDetailedLog
{
    internal const string Withheld = "(the rest is left out of the normal log: it names a file)";

    private const long MaxBytes = 10 * 1024 * 1024;
    private const string HttpCategories = "System.Net.Http.HttpClient.";

    /// <summary>
    /// How long after the detailed log is turned off the normal log takes nothing: a message made a moment before
    /// (by code that asked whether debug messages are wanted, and so wrote names out) may still be on its way.
    /// </summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);

    private readonly string _path;
    private readonly string _detailedPath;
    private readonly Lock _lock = new();
    private StreamWriter _writer;
    private StreamWriter? _detailed;
    private volatile bool _detailedOn;
    private long _quietUntil;

    public FileLoggerProvider(string path, string detailedPath)
    {
        _path = path;
        _detailedPath = detailedPath;
        // Private, as the other folders are: the logs say when the user's files change, if not which.
        // A log that cannot be written is no reason for the service not to start, or for anything that logs to fail:
        // see WriteLine.
        try
        {
            foreach (var folder in new[] { Path.GetDirectoryName(path)!, Path.GetDirectoryName(detailedPath)! }.Distinct())
            {
                Directory.CreateDirectory(folder, PrivateFolder);
                File.SetUnixFileMode(folder, PrivateFolder);
            }

            _writer = Open(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _writer = StreamWriter.Null;
        }
    }

    public string Location => _detailedPath;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Set(bool on)
    {
        lock (_lock)
        {
            if (on && _detailed is null)
            {
                try
                {
                    _detailed = Open(_detailedPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Opened when there is something to write, if it can be then.
                    _detailed = StreamWriter.Null;
                }

                _detailedOn = true;
                WriteLine(ref _writer, _path, Line(LogLevel.Information, "Log", $"Detailed logging is on: until it is turned off, the log is written to {Path.GetFileName(_detailedPath)}"));
            }
            else if (!on)
            {
                if (_detailed is not null)
                {
                    _detailedOn = false;
                    _quietUntil = Stopwatch.GetTimestamp() + (long)(SettleTime.TotalSeconds * Stopwatch.Frequency);
                    Close(_detailed);
                    _detailed = null;
                    WriteLine(ref _writer, _path, Line(LogLevel.Information, "Log", "Detailed logging is off, and its log has been deleted"));
                }

                // Also what is left from an earlier run (one that ended while the detailed log was on).
                Delete(_detailedPath);
                Delete(_detailedPath + ".1");
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            Close(_writer);
            _writer = StreamWriter.Null;
            if (_detailed is not null)
            {
                Close(_detailed);
            }
        }
    }

    /// <summary>Closes a log; what it had not written yet and cannot write now (the disk is full) is dropped.</summary>
    private static void Close(StreamWriter writer)
    {
        try
        {
            writer.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
        }
    }

    private const UnixFileMode PrivateFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Proton's internal IDs (of the volume, shares, items and keys: long base64 strings) as the normal log shows them:
    /// not at all. They identify the account to Proton; the detailed log keeps them.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex ProtonId = new("[A-Za-z0-9_-]{40,}={0,2}", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string WithoutIds(string text) => ProtonId.Replace(text, "[id]");

    private static string Line(LogLevel level, string category, string message) =>
        $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} {level,-11} {category}: {message}";

    /// <summary>An error as the normal log shows it: each error's text only where it holds no path and no quoted name.</summary>
    private static string Plain(Exception exception)
    {
        var text = string.Empty;
        for (var e = exception; e is not null; e = e.InnerException)
        {
            var message = e.Message.AsSpan().IndexOfAny("/\"\u201C\u201D") >= 0 ? Withheld : WithoutIds(e.Message);
            text += $"\n    {(e == exception ? string.Empty : "inner: ")}{e.GetType().Name}: {message}";
        }

        return text + $"\n{exception.StackTrace}";
    }

    private static StreamWriter Open(string path)
    {
        var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });

        return new StreamWriter(stream) { AutoFlush = true };
    }

    /// <summary>
    /// Writes a line, or drops it. Nothing that logs is to fail because the log cannot be written: on a full disk
    /// (which a sync client can cause by downloading) a log call threw into whoever made it, in the middle of a catch
    /// block or of Proton's engine; where what is held for the user's answer is saved, the retry after a failed save
    /// was skipped by it, and the service could fail to start on its first line. A log that was lost (its folder gone,
    /// the turn to a new file failed) is opened again at the next line that can be.
    /// </summary>
    private static void WriteLine(ref StreamWriter writer, string path, string line)
    {
        try
        {
            if (ReferenceEquals(writer, StreamWriter.Null))
            {
                writer = Open(path);
            }

            if (writer.BaseStream.Length > MaxBytes)
            {
                // Never left holding a writer that is closed: whatever fails next, the following line starts afresh.
                var full = writer;
                writer = StreamWriter.Null;
                Close(full);
                File.Move(path, path + ".1", overwrite: true);
                writer = Open(path);
            }

            writer.WriteLine(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or NotSupportedException)
        {
            // Dropped.
        }
    }

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing to be done about it here; the file is the user's to remove.
        }
    }

    private bool IsEnabled(LogLevel level, string category) =>
        _detailedOn
            ? level >= LogLevel.Debug
            : level >= (category.StartsWith(HttpCategories, StringComparison.Ordinal) ? LogLevel.Warning : LogLevel.Information);

    /// <summary>
    /// What a message passes under one of these names is a file's path or name: the normal log writes "&lt;private&gt;"
    /// for it, whoever logs it. A message of DA Drive's own named the file it was about at Information (manual check of
    /// 18 December); this keeps the next such slip out of the normal log.
    /// </summary>
    internal static readonly HashSet<string> NameKeys = new(StringComparer.Ordinal) { "Path", "RelativePath", "LocalPath", "FullPath", "FilePath", "FileName" };

    private static readonly System.Text.RegularExpressions.Regex Hole = new(@"\{\{|\}\}|\{([^{}:,]+)(?:,[^{}:]*)?(?::([^{}]*))?\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The message as the normal log writes it, where it passes a value under one of <see cref="NameKeys"/>: made again
    /// from its template, with "&lt;private&gt;" for those values. Null where it passes none, or has no template.
    /// </summary>
    internal static string? WithoutNames<TState>(TState state)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> values || !values.Any(v => NameKeys.Contains(v.Key))
            || values.FirstOrDefault(v => v.Key == "{OriginalFormat}").Value is not string template)
        {
            return null;
        }

        var byKey = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            byKey.TryAdd(key, value);
        }

        return Hole.Replace(template, hole => hole.Value switch
        {
            "{{" => "{",
            "}}" => "}",
            _ when NameKeys.Contains(hole.Groups[1].Value) => "<private>",
            _ => byKey.GetValueOrDefault(hole.Groups[1].Value) switch
            {
                IFormattable formattable when hole.Groups[2].Success => formattable.ToString(hole.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
                var value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "(null)",
            },
        });
    }

    private void Write(LogLevel level, string category, string message, string? normalMessage, Exception? exception)
    {
        var shortCategory = category[(category.LastIndexOf('.') + 1)..];
        lock (_lock)
        {
            // Checked again here: the detailed log may have been turned off since the message was made, and a
            // message made for it can hold what the normal log must not.
            if (_detailed is not null)
            {
                WriteLine(ref _detailed, _detailedPath, Line(level, shortCategory, message) + (exception is null ? string.Empty : $"\n    {exception}"));
            }
            else if (IsEnabled(level, category) && Stopwatch.GetTimestamp() >= _quietUntil)
            {
                WriteLine(ref _writer, _path, Line(level, shortCategory, WithoutIds(normalMessage ?? message)) + (exception is null ? string.Empty : Plain(exception)));
            }
        }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => owner.IsEnabled(logLevel, category);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                owner.Write(logLevel, category, formatter(state, exception), WithoutNames(state), exception);
            }
        }
    }
}
