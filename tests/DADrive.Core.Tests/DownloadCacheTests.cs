// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Configuration;
using DADrive.Core.Integrity;
using DADrive.Core.OnDemand;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

public sealed class DownloadCacheTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_a_closed_verified_download_can_be_freed()
    {
        using var root = new TestFolder();
        await using var records = ContentRecords.Open(null, 1, NullLogger.Instance);
        var store = new OnDemandStore(root.Path, NullLogger.Instance, records)
        {
            IsExcluded = FolderRules.Parse("/in/private")!.IsExcluded,
        };
        var directory = Directory.CreateDirectory(root.Combine("in")).FullName;
        var ready = Make("clean");
        var excluded = Path.Combine(directory, "private");
        File.Move(Make("once synced"), excluded);
        var original = File.ReadAllBytes(excluded);
        var pinned = Make("kept", pin: true);
        var local = Make("local", receipt: false);
        var same = Make("same size and time");
        var when = File.GetLastWriteTimeUtc(same);
        File.WriteAllBytes(same, new byte[32]);
        File.SetLastWriteTimeUtc(same, when);
        var changed = Make("edit");
        File.AppendAllText(changed, "new");
        var stale = Make("newer record");
        var later = File.ReadAllBytes(stale);
        records.Saw(TestFolder.IdOf(stale), later.Length, File.GetLastWriteTimeUtc(stale), new(SHA256.HashData(later), SHA1.HashData(later)));
        var raced = Make("changed after recheck");
        store.BeforeLettingGo = fileId =>
        {
            if (fileId != TestFolder.IdOf(raced)) return;
            var old = File.GetLastWriteTimeUtc(raced);
            File.WriteAllBytes(raced, new byte[32]);
            File.SetLastWriteTimeUtc(raced, old);
        };
        var opened = Make("open");
        using var reading = LinuxFs.Open(Libc.AT_FDCWD, opened, Libc.O_RDONLY, "open");
        Assert.Equal(0, Libc.Flock(reading.Value, Libc.LOCK_SH | Libc.LOCK_NB));
        var linked = Make("linked");
        TestFolder.HardLink(linked, root.Combine("alias"));
        Directory.CreateSymbolicLink(root.Combine("loop"), directory);
        var id = TestFolder.IdOf(root.Path);
        long Trim(long budget, bool active = true) => DownloadCache.Trim(store, id, budget, () => active, Ct);
        var usage = DownloadCache.Scan(store, id, null, () => true, Ct, inventory: true);
        Assert.NotNull(usage);
        Assert.Equal(32, usage.Kept);
        Assert.Equal(32 * 11 + 3, usage.Local);
        Assert.Equal(0, usage.Online);
        Assert.True(usage.Partial); // The symbolic link was skipped.
        Assert.Equal(0, usage.Freed);
        Assert.Equal(0, Trim(0));
        Assert.Equal(0, Trim(1, active: false));
        Assert.Equal(0, Trim(512));
        Assert.Equal(0, DownloadCache.Trim(store, id + 1, 1, () => true, Ct));
        Assert.Equal(32, Trim(1));
        Assert.Equal(0, new FileInfo(ready).Length);
        using var emptied = LinuxFs.Open(Libc.AT_FDCWD, ready, Libc.O_RDONLY, "open");
        Assert.True(OnDemandState.TryRead(emptied.Value, out var state));
        Assert.Equal(32, state.DriveSize);
        Assert.True(state.IsInSyncAt(32, state.DriveTimeUtc));
        foreach (var path in new[] { pinned, local, same, opened, linked, stale, raced }) Assert.Equal(32, new FileInfo(path).Length);
        Assert.Equal(35, new FileInfo(changed).Length);
        Assert.Equal(0, Libc.Flock(reading.Value, Libc.LOCK_UN));
        Assert.Equal(32, Trim(1));
        Assert.Equal(0, new FileInfo(opened).Length);

        Assert.Equal(original, File.ReadAllBytes(excluded));
        var stranded = StoreRemoval.Survey(root.Path, Ct, (name, _) => name == "in/clean");
        Assert.Equal("in/clean", stranded.ExcludedPlaceholder);
        var all = StoreRemoval.Survey(root.Path, Ct);
        var protectedFiles = StoreRemoval.Survey(root.Path, Ct, store.IsExcluded);
        Assert.Equal(all.Unsynced + 1, protectedFiles.Unsynced);
        using var kept = new TestFolder();
        StoreRemoval.Keep(root.Path, kept.Path, false, null, Ct, excluded: store.IsExcluded);
        Assert.Equal(original, File.ReadAllBytes(kept.Combine("in/private")));

        string Make(string name, bool pin = false, bool receipt = true)
        {
            var path = Path.Combine(directory, name);
            var data = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(path, data);
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDWR, "open");
            var stat = LinuxFs.Describe(fd);
            new OnDemandState(Keep: pin).InSyncAt(stat.Size, stat.LastWriteTimeUtc).Write(fd, stat.Id);
            var hashes = new ContentHashes(SHA256.HashData(data), SHA1.HashData(data));
            records.Saw(stat.Id, stat.Size, stat.LastWriteTimeUtc, hashes);
            if (receipt)
            {
                Assert.True(records.TryGet(stat.Id, out var record));
                DownloadCache.NoteDownload(fd, record.RecordedUtc.Ticks);
            }
            return path;
        }
    }

    /// <summary>
    /// A file found here before a rename takes it out of sync is not emptied before the rename: out of sync, an empty
    /// placeholder could no longer be fetched. The hold ends by itself; one already emptied is not found here.
    /// </summary>
    [Fact]
    public async Task A_file_leaving_sync_is_not_freed_while_it_goes()
    {
        using var root = new TestFolder();
        await using var records = ContentRecords.Open(null, 1, NullLogger.Instance);
        var path = root.Combine("leaving");
        var data = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, data);
        using (var made = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDWR, "open"))
        {
            var stat = LinuxFs.Describe(made);
            new OnDemandState().InSyncAt(stat.Size, stat.LastWriteTimeUtc).Write(made, stat.Id);
            records.Saw(stat.Id, stat.Size, stat.LastWriteTimeUtc, new ContentHashes(SHA256.HashData(data), SHA1.HashData(data)));
            Assert.True(records.TryGet(stat.Id, out var record));
            DownloadCache.NoteDownload(made, record.RecordedUtc.Ticks);
        }

        var id = TestFolder.IdOf(root.Path);
        using var file = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY, "open");
        var held = new OnDemandStore(root.Path, NullLogger.Instance, records);
        Assert.True(held.KeepForLeaving(file, TestFolder.IdOf(path)));
        Assert.Equal(0, DownloadCache.Trim(held, id, 1, () => true, Ct));
        Assert.Equal(32, new FileInfo(path).Length);

        var ended = new OnDemandStore(root.Path, NullLogger.Instance, records) { LeavingHold = TimeSpan.Zero };
        Assert.True(ended.KeepForLeaving(file, TestFolder.IdOf(path)));
        Assert.Equal(32, DownloadCache.Trim(ended, id, 1, () => true, Ct));
        Assert.Equal(0, new FileInfo(path).Length);
        Assert.False(held.KeepForLeaving(file, TestFolder.IdOf(path)));
    }

    [Fact]
    public void Automatic_trimming_skips_an_excluded_tree_but_manual_inventory_still_visits_it()
    {
        using var root = new TestFolder();
        var hidden = Directory.CreateDirectory(root.Combine("private"));
        File.WriteAllText(Path.Combine(hidden.FullName, "local"), "untouched");
        var store = new OnDemandStore(root.Path, NullLogger.Instance)
        {
            IsExcluded = FolderRules.Parse("/private/")!.IsExcluded,
        };
        var id = TestFolder.IdOf(root.Path);
        // Visiting this directory reports the regular file and marks the symlink as skipped.
        File.CreateSymbolicLink(Path.Combine(hidden.FullName, "link"), "local");
        var automatic = DownloadCache.Scan(store, id, 1, () => true, Ct, inventory: false);
        var manual = DownloadCache.Scan(store, id, null, () => true, Ct, inventory: true);
        Assert.False(automatic!.Partial);
        Assert.True(manual!.Partial);
        Assert.Equal(9, manual.Local);
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(hidden.FullName, "local")));
    }

    [Fact]
    public void Automatic_cache_checks_do_not_keep_revisiting_an_unchanged_store()
    {
        using var root = new TestFolder();
        var store = new OnDemandStore(root.Path, NullLogger.Instance);
        Assert.True(store.TakeCacheChange());
        Assert.False(store.TakeCacheChange());
        store.CacheChanged();
        store.CacheChanged();
        Assert.True(store.TakeCacheChange());
        Assert.False(store.TakeCacheChange());
    }

    [Fact]
    public async Task Budget_is_opt_in_and_survives_restart()
    {
        using var drive = new ProtonDriveHarness();
        await using (var service = await drive.StartServiceAsync())
        {
            var before = service.GetState().Settings;
            Assert.Equal(0, before.CacheGiB);
            await service.UpdateSettingsAsync(before with { CacheGiB = 12 }, Ct);
        }

        await using var again = await drive.StartServiceAsync(signIn: false);
        Assert.Equal(12, again.GetState().Settings.CacheGiB);
        Assert.Equal(0, new AppSettings { CacheGiB = -1 }.Validated().CacheGiB);
    }
}
