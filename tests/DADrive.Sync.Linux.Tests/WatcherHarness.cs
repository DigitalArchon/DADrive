// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using DADrive.Sync.Linux.FileSystem.Watcher;

namespace DADrive.Sync.Linux.Tests;

/// <summary>A watcher on a fresh folder, with the events it reports collected for the test to look at.</summary>
internal sealed class WatcherHarness : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly List<WatcherEvent> _events = [];
    private readonly Lock _lock = new();
    private long _lastEvent = Stopwatch.GetTimestamp();

    private WatcherHarness()
    {
        Root = _folder.Combine("root");
        Outside = _folder.Combine("outside");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Outside);
        Watcher = new DirectoryTreeWatcher(Root, OnEvents, NullLogger.Instance);
    }

    /// <summary>The watched folder.</summary>
    public string Root { get; }

    /// <summary>A folder beside the watched one, on the same file system.</summary>
    public string Outside { get; }

    public DirectoryTreeWatcher Watcher { get; }

    public long RootId => TestFolder.IdOf(Root);

    /// <summary>Starts watching, after <paramref name="prepare"/> has filled the folder, and waits until the whole tree is covered.</summary>
    public static async Task<WatcherHarness> StartAsync(Action<WatcherHarness>? prepare = null)
    {
        var harness = new WatcherHarness();
        try
        {
            // No program is started meanwhile: a file written here would stay open in the new process for a moment, and
            // its closing would be told of after the watcher had begun to listen (see Programs).
            lock (Programs.Gate)
            {
                prepare?.Invoke(harness);
            }

            harness.Watcher.Start();
            await harness.Watcher.Ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            var initial = await harness.SettleAsync(quietMilliseconds: 100);

            // Said in full when it is not so: once, on a busy lab machine, a Changed came with the Skipped, and xunit's
            // comparison cut off what it was of.
            Assert.True(
                initial.SequenceEqual([new WatcherEvent(WatcherChange.Skipped)]),
                "At the start, more than the one Skipped: " + string.Join("; ", initial.Select(e => $"{e.Change} {(e.IsDirectory ? "folder" : "file")} \"{e.Path}\" (id {e.Id}, size {e.Size}, written {e.LastWriteTimeUtc:O})")));

            return harness;
        }
        catch
        {
            harness.Dispose();
            throw;
        }
    }

    public string InRoot(params string[] parts) => Path.Combine([Root, .. parts]);

    public string InOutside(params string[] parts) => Path.Combine([Outside, .. parts]);

    /// <summary>
    /// Waits until no event has arrived for a while, then returns everything reported since the last call.
    /// The default wait is longer than the watcher's own delay for files that are still being written.
    /// </summary>
    /// <param name="includeFolderTimeChanges">
    /// Whether to return the reports that a folder's own modification time changed. They accompany every
    /// change inside a folder, so most tests leave them out.
    /// </param>
    public async Task<List<WatcherEvent>> SettleAsync(int quietMilliseconds = 1200, int maxMilliseconds = 30_000, bool includeFolderTimeChanges = false)
    {
        var start = Stopwatch.GetTimestamp();
        var quiet = TimeSpan.FromMilliseconds(quietMilliseconds);

        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(maxMilliseconds))
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);

            long last;
            lock (_lock)
            {
                last = _lastEvent;
            }

            if (Stopwatch.GetElapsedTime(Math.Max(last, start)) >= quiet)
            {
                break;
            }
        }

        lock (_lock)
        {
            var result = _events.Where(e => includeFolderTimeChanges || !(e.Change == WatcherChange.Changed && e.IsDirectory)).ToList();
            _events.Clear();

            return result;
        }
    }

    public void Dispose()
    {
        Watcher.Dispose();
        _folder.Dispose();
    }

    private void OnEvents(IReadOnlyList<WatcherEvent> events)
    {
        lock (_lock)
        {
            _events.AddRange(events);
            _lastEvent = Stopwatch.GetTimestamp();
        }
    }
}
