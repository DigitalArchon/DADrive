// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Integrity;

public sealed record IntegrityCheckOptions
{
    /// <summary>How often every file is read again.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromDays(30);

    /// <summary>The most it reads per second, so that it never slows the computer down much.</summary>
    public long BytesPerSecond { get; init; } = 10L * 1024 * 1024;

    /// <summary>How long after a folder starts syncing the check begins.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long it waits before looking again, when it has nothing to do or has to wait.</summary>
    public TimeSpan Recheck { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether the computer is on battery: the check then waits.</summary>
    public Func<bool> OnBattery { get; init; } = PowerSupply.OnBattery;
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<IntegrityProblem>))]
public enum IntegrityProblem
{
    /// <summary>The content is not what was recorded, though the size and time are: it changed without being edited.</summary>
    ContentChanged,

    /// <summary>The disk could not read it.</summary>
    Unreadable,
}

/// <summary>
/// A file found damaged: its ID, where it is, what is wrong, and when that was found. <see cref="SavedOverBy"/>: the
/// ID of a file that has since taken its place (most editors save that way), which may carry the damage on.
/// </summary>
public sealed record IntegrityFinding(long FileId, string Path, IntegrityProblem Problem, DateTime FoundUtc, long? SavedOverBy = null);

/// <summary>
/// The background check of one sync folder for silent corruption: every file is read again now and then and
/// compared with what was recorded when it was last seen whole (<see cref="ContentRecords"/>).
/// </summary>
/// <remarks>
/// <para>
/// A file whose size and time are as recorded but whose content is not has changed without being edited: that is
/// reported, and nothing is uploaded. A file the disk cannot read is reported too. A file that was edited (its
/// size or time changed) is left to the sync engine; a file without a record gets one.
/// </para>
/// <para>
/// It never holds anything up: it runs on a task of its own, reads at a limited rate, waits while the folder is
/// syncing or the computer is on battery, and stops as soon as it is told to (within one read of at most a
/// megabyte). A pass that is stopped resumes where it was, without keeping any names: a record notes when its file
/// was last checked.
/// </para>
/// </remarks>
internal sealed class IntegrityCheck(
    string root,
    ContentRecords records,
    IntegrityCheckOptions options,
    Func<bool> folderBusy,
    Action<IntegrityFinding> found,
    ILogger logger,
    Func<IReadOnlySet<long>, IReadOnlySet<long>>? passEnded = null) : IAsyncDisposable
{
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stopping = new();
    private Task _running = Task.CompletedTask;

    public void Start() => _running = Task.Run(() => RunAsync(_stopping.Token));

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _running.WaitAsync(StopLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A read stuck on the disk: it is let go of, and nothing it finds later is used.
            logger.LogWarning("The integrity check did not stop in time; it is left to finish on its own");
        }
    }

    private static bool IsEngineTemporary(string path) => Path.GetFileName(path).StartsWith(".~", StringComparison.Ordinal);

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(options.StartDelay, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                var due = records.PassStartedUtc is not null
                    || records.LastPassFinishedUtc is not { } last
                    || DateTime.UtcNow - last >= options.Interval;

                if (due)
                {
                    await RunPassAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(options.Recheck, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }
        catch (Exception ex)
        {
            logger.LogWarning("The integrity check stopped: {ExceptionType}", ex.GetType().Name);
        }
    }

    private async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var passStarted = records.BeginPass();
        var seen = new HashSet<long>();
        var files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,

            // Not into links; hidden files are synced, so they are checked too.
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        });

        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsEngineTemporary(path) || !LinuxFs.TryDescribeAt(Libc.AT_FDCWD, path, out var stat) || stat.Kind != NodeKind.File)
            {
                continue;
            }

            seen.Add(stat.Id);
            if (records.TryGet(stat.Id, out var known) && known.CheckedUtc >= passStarted && Same(known, stat))
            {
                // Checked already in this pass (it was stopped and resumed).
                continue;
            }

            await WaitWhileBusyAsync(cancellationToken).ConfigureAwait(false);
            Check(path, cancellationToken);
        }

        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        // A file still held as damaged keeps its record though it is gone from its place (saved over): Restore needs it.
        var keep = passEnded?.Invoke(seen);
        records.EndPass(keep is { Count: > 0 } ? [.. seen, .. keep] : seen);
    }

    private void Check(string path, CancellationToken cancellationToken)
    {
        ContentReading reading;
        try
        {
            reading = ContentReader.Read(path, options.BytesPerSecond, cancellationToken);
        }
        catch (IOException ex)
        {
            logger.LogInformation("A file could not be checked: {Message}", ex.Message);

            return;
        }

        var stat = reading.Stat;
        switch (reading.Outcome)
        {
            case ReadOutcome.NotAFile or ReadOutcome.Changed:
                return;

            case ReadOutcome.Unreadable:
                Report(stat.Id, path, IntegrityProblem.Unreadable);

                return;
        }

        var hashes = reading.Hashes!;
        if (!records.TryGet(stat.Id, out var record) || !Same(record, stat))
        {
            // No record yet, or an edit since the last one (which the engine uploads as usual): this is now the record.
            records.Saw(stat.Id, stat.Size, stat.LastWriteTimeUtc, hashes);

            return;
        }

        if (record.Sha256.AsSpan().SequenceEqual(hashes.Sha256))
        {
            records.Checked(stat.Id);

            return;
        }

        Report(stat.Id, path, IntegrityProblem.ContentChanged);
    }

    private static bool Same(ContentRecord record, NodeStat stat) => record.Size == stat.Size && record.LastWriteTimeUtc == stat.LastWriteTimeUtc;

    private void Report(long fileId, string path, IntegrityProblem problem)
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        logger.LogWarning("A file in a sync folder is damaged ({Problem})", problem);
        found(new IntegrityFinding(fileId, path, problem, DateTime.UtcNow));
    }

    private async Task WaitWhileBusyAsync(CancellationToken cancellationToken)
    {
        while (folderBusy() || options.OnBattery())
        {
            await Task.Delay(options.Recheck, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Whether the computer is running on battery, from the kernel's power supply list.</summary>
internal static class PowerSupply
{
    private const string Root = "/sys/class/power_supply";

    public static bool OnBattery()
    {
        try
        {
            if (!Directory.Exists(Root))
            {
                return false;
            }

            var supplies = Directory.GetDirectories(Root);
            var mains = supplies.Where(s => Read(s, "type") == "Mains").ToList();
            var hasBattery = supplies.Any(s => Read(s, "type") == "Battery");

            // A desktop has no battery; a laptop is on battery when no mains supply is online.
            return hasBattery && mains.Count > 0 && mains.All(s => Read(s, "online") != "1");
        }
        catch (IOException)
        {
            return false;
        }

        static string? Read(string supply, string name)
        {
            var path = Path.Combine(supply, name);

            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
    }
}
