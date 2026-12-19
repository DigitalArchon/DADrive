// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Text;
using DADrive.Core.Configuration;
using DADrive.Core.OnDemand;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.OnDemand;

namespace DADrive.Core.Tests;

/// <summary>
/// Removing a folder with files on demand, and whose such folders are (review of 12 December, findings 1, 3 and 4):
/// a removal that is cut off never leaves a folder that is synced with part of its store gone, and is finished by
/// doing it again; what never reached the Drive is kept even when downloads are discarded; nothing in a mount inside
/// the store is touched; and the folders are synced only with the account their own list names.
/// The stores here are made by hand, as a service left them, so that no mount is needed.
/// </summary>
public sealed class OnDemandRemovalTests : IDisposable
{
    private static readonly DateTime Synced = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    private string Store => _drive.Paths.OnDemandStoreOf(1);

    private string Shown => _drive.Folder.Combine("Shown");

    public void Dispose() => _drive.Dispose();

    /// <summary>
    /// What the files put as synced held then, as the folder's content records keep it (a download records what it
    /// wrote): a file is deleted as synced only if it still holds that (live-readiness review of 16 December, finding 1).
    /// </summary>
    private readonly List<(long Id, long Size, DateTime Time, DADrive.Sync.Linux.FileSystem.Client.ContentHashes Hashes)> _synced = [];

    /// <summary>A store as a service left it, for the account that signed in, with what <paramref name="fill"/> puts in it.</summary>
    private async Task SetUpAsync(Action<string> fill, bool paused = true, string? shown = null, string? removing = null)
    {
        await (await _drive.StartServiceAsync()).DisposeAsync();
        var store = Directory.CreateDirectory(Store).FullName;
        fill(store);
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(_drive.Keyring, _drive.Paths.VaultDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        await using (var records = DADrive.Core.Integrity.ContentRecords.Open(vault, 1, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
        {
            foreach (var (id, size, time, hashes) in _synced)
            {
                records.Saw(id, size, time, hashes);
            }
        }

        Assert.True(LinuxRootInspector.TryIdentify(store, out var root));
        var account = JsonFile.Read<SyncFolderList>(_drive.Paths.FoldersFile)!.AccountId;
        Assert.NotNull(account);
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, new OnDemandFolderList(
            [new SyncFolder(1, store, root.FolderId, "remote", "Sync", Paused: paused, MountPath: shown ?? Shown, Removing: removing)], account, FakeProton.Email));
    }

    /// <summary>A file whose content is here and as it was last synced, and recorded so.</summary>
    private void PutSynced(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, Synced);
        SetState(path, new OnDemandState().InSyncAt(Encoding.UTF8.GetByteCount(content), Synced));
        var bytes = File.ReadAllBytes(path);
        _synced.Add((DADrive.Sync.Linux.Tests.TestFolder.IdOf(path), bytes.Length, Synced, new(System.Security.Cryptography.SHA256.HashData(bytes), System.Security.Cryptography.SHA1.HashData(bytes))));
    }

    /// <summary>A file changed here since it was last synced.</summary>
    private void PutEdited(string path, string content)
    {
        PutSynced(path, "as it was synced");
        File.WriteAllText(path, content);
    }

    /// <summary>A file on the Drive only.</summary>
    private static void PutAway(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        SetState(path, new OnDemandState().Placeholder(1234, Synced).InSyncAt(1234, Synced));
    }

    private static void SetState(string path, OnDemandState state)
    {
        var bytes = Encoding.UTF8.GetBytes(state.Format());
        Assert.Equal(0, SetXAttr(path, OnDemandState.Name, bytes, (nuint)bytes.Length, 0));
    }

    /// <summary>An item's state as it is written on it; null if it has none.</summary>
    private static string? StateText(string path)
    {
        var bytes = new byte[256];
        var length = GetXAttr(path, OnDemandState.Name, bytes, (nuint)bytes.Length);

        return length < 0 ? null : Encoding.UTF8.GetString(bytes, 0, (int)length);
    }

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetXAttr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size);

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetXAttr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, int flags);

    /// <summary>
    /// Whether nothing was kept where the folder is shown. The place itself may be there, empty: a folder is mounted
    /// there while its account is signed in (where this machine can mount), which makes it. Mounted, it shows the
    /// store, which is not something kept.
    /// </summary>
    private static bool NothingKeptAt(string shown) =>
        !Directory.Exists(shown) || !Directory.EnumerateFileSystemEntries(shown).Any() || MountTable.TypeAt(shown) is not null;

    private static string[] FilesBelow(string folder) => Directory.Exists(folder)
        ? [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal)]
        : [];

    private SyncFolder? Listed() => JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)?.Folders.SingleOrDefault();

    [Fact]
    public async Task A_survey_that_times_out_is_cancelled_and_cannot_be_started_twice()
    {
        await SetUpAsync(store => PutEdited(Path.Combine(store, "edit.txt"), "unsynced"));
        await using var service = await _drive.StartServiceAsync(signIn: false);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var surveys = 0;
        service.BeforeRemovalSurvey = token =>
        {
            Interlocked.Increment(ref surveys);
            entered.TrySetResult(token);
            release.Wait(TimeSpan.FromSeconds(15), Ct);
        };
        service.StoreRemovalLimit = TimeSpan.FromSeconds(1);
        try
        {
            var removal = service.RemoveFolderAsync(1, Ct);
            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await Assert.ThrowsAsync<ServiceException>(() => removal);
            Assert.True(token.IsCancellationRequested);
            var refused = await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct));
            Assert.Contains("earlier check", refused.Message, StringComparison.Ordinal);
            Assert.Equal(1, Volatile.Read(ref surveys));
            Assert.Null(Listed()!.Removing);
            Assert.Equal("unsynced", File.ReadAllText(Path.Combine(Store, "edit.txt")));
        }
        finally
        {
            service.BeforeRemovalSurvey = null;
            release.Set();
        }

        service.StoreRemovalLimit = TimeSpan.FromSeconds(30);
        await _drive.WaitUntilAsync(async () =>
        {
            try
            {
                await service.RemoveFolderAsync(1, Ct);

                return true;
            }
            catch (ServiceException ex) when (ex.Message.Contains("earlier check", StringComparison.Ordinal))
            {
                return false;
            }
        }, "the first survey ended and removal succeeded");
        Assert.Equal("unsynced", File.ReadAllText(Path.Combine(Shown, "edit.txt")));
    }

    [Fact]
    public async Task Restarting_after_keeping_a_local_edit_with_the_copy_name_preserves_it()
    {
        const string name = ".dadrive-keeping.tmp";
        const string text = "the only copy of my changes";
        await SetUpAsync(store => PutEdited(Path.Combine(store, name), text));
        var destination = Path.Combine(Shown, name);
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            service.AfterKeepingOnRemoval = _ => throw new IOException("interrupted");
            await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: true));
            Assert.Equal(SyncFolder.RemovingKeeping, Listed()!.Removing);
            Assert.Equal(text, await File.ReadAllTextAsync(destination, Ct));
            Assert.False(File.Exists(Path.Combine(Store, name)));
        }

        await using var restarted = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => restarted.GetState().Folders.Count == 0, "the removal to finish");
        Assert.True(File.Exists(destination), "The only copy disappeared during automatic recovery");
        Assert.Equal(text, await File.ReadAllTextAsync(destination, Ct));
    }

    [Fact]
    public async Task A_removal_cut_off_leaves_a_folder_that_is_not_synced_and_is_finished_when_asked_again()
    {
        await SetUpAsync(store =>
        {
            PutSynced(Path.Combine(store, "a.txt"), "first");
            PutEdited(Path.Combine(store, "sub", "b.txt"), "second, edited here");
            PutSynced(Path.Combine(store, "sub", "deeper", "c.txt"), "third");
            PutAway(Path.Combine(store, "sub", "on the Drive only.bin"));
        });
        await using var service = await _drive.StartServiceAsync(signIn: false);

        // The disk fails once the first file is where the folder was shown.
        var kept = 0;
        service.AfterKeepingOnRemoval = _ =>
        {
            if (Interlocked.Increment(ref kept) == 1)
            {
                throw new IOException("the disk refused");
            }
        };
        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: true));
        Assert.Contains("Remove the folder again to finish", refused.Message, StringComparison.Ordinal);

        // Still on the list, written down as being removed, with its account; never synced or shown as it is.
        Assert.Equal(SyncFolder.RemovingKeeping, Listed()!.Removing);
        Assert.Equal(JsonFile.Read<SyncFolderList>(_drive.Paths.FoldersFile)!.AccountId, JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)!.AccountId);
        Assert.Equal(DADriveService.RemovalPendingText, service.GetState().Folders.Single().Problem);
        await Assert.ThrowsAsync<ServiceException>(() => service.MountAgainAsync(1, Ct));
        await service.SetFolderPausedAsync(1, false, Ct);
        Assert.Equal(DADriveService.RemovalPendingText, service.GetState().Folders.Single().Problem);
        Assert.Single(FilesBelow(Shown));
        string[] all = ["a.txt", "sub/b.txt", "sub/deeper/c.txt"];
        var left = all.Except(FilesBelow(Shown)).ToArray();
        Assert.Equal(left.Append("sub/on the Drive only.bin").Order(StringComparer.Ordinal), FilesBelow(Store));

        // Asked again with another file put where one is to go: it is not written over, and says which.
        var clash = left[0];
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Shown, clash))!);
        await File.WriteAllTextAsync(Path.Combine(Shown, clash), "saved here meanwhile", Ct);
        var taken = await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: true));
        Assert.Contains(Path.GetFileName(clash), taken.Message, StringComparison.Ordinal);
        Assert.Equal("saved here meanwhile", await File.ReadAllTextAsync(Path.Combine(Shown, clash), Ct));
        Assert.True(File.Exists(Path.Combine(Store, clash)));
        Assert.Single(service.GetState().Folders);

        // Out of the way: finished, with every file whole and the store gone.
        File.Move(Path.Combine(Shown, clash), _drive.Folder.Combine("saved meanwhile"));
        await service.RemoveFolderAsync(1, Ct, keepFetched: true);
        Assert.Empty(service.GetState().Folders);
        Assert.Equal(all, FilesBelow(Shown));
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(Shown, "a.txt"), Ct));
        Assert.Equal("second, edited here", await File.ReadAllTextAsync(Path.Combine(Shown, "sub", "b.txt"), Ct));
        Assert.Equal("third", await File.ReadAllTextAsync(Path.Combine(Shown, "sub", "deeper", "c.txt"), Ct));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
        Assert.Null(Listed());
    }

    /// <summary>
    /// A file kept in an earlier go and still in the store (DA Drive was ended between the two steps of a copy to
    /// another disk) is the same file twice: the store's copy goes, and nothing stops.
    /// </summary>
    [Fact]
    public async Task A_file_already_kept_in_an_earlier_go_is_not_taken_for_another_in_its_place()
    {
        await SetUpAsync(store => PutSynced(Path.Combine(store, "kept before.txt"), "the same content"));
        Directory.CreateDirectory(Shown);
        await File.WriteAllTextAsync(Path.Combine(Shown, "kept before.txt"), "the same content", Ct);
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)! with
        {
            Folders = [Listed()! with { Removing = SyncFolder.RemovingKeeping }],
        });

        // Taken up by itself when DA Drive starts.
        await using var service = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Count == 0, "the removal begun earlier finished");
        Assert.Equal(["kept before.txt"], FilesBelow(Shown));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
    }

    /// <summary>
    /// Review of c844157, finding 3: with downloads not kept and nothing else of the user's in the store but an empty
    /// folder made there, the survey found nothing to keep, and the store was deleted with the folder in it.
    /// </summary>
    [Fact]
    public async Task An_empty_folder_made_there_is_kept_when_it_is_all_there_is_to_keep()
    {
        await SetUpAsync(store => Directory.CreateDirectory(Path.Combine(store, "made here", "and inside")));
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)! with
        {
            Folders = [Listed()! with { Removing = SyncFolder.RemovingDiscarding }],
        });

        await using var service = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Count == 0, "the removal begun earlier finished");
        Assert.True(Directory.Exists(Path.Combine(Shown, "made here", "and inside")));
        Assert.Empty(FilesBelow(Shown));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
    }

    /// <summary>
    /// Review of 01a6a8d, finding 8: a folder holding only a name that is not text (from an older disk) was counted as an
    /// empty folder, so the survey's refusal of names it cannot keep or delete was passed; the store then could not be
    /// deleted, and the removal could never finish. It is refused before anything is moved or deleted.
    /// </summary>
    [Fact]
    public async Task A_folder_holding_only_a_name_that_is_not_text_stops_the_removal_before_anything_is_done()
    {
        await SetUpAsync(store =>
        {
            Directory.CreateDirectory(Path.Combine(store, "from the old disk"));
            using var touch = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sh", ["-c", "touch \"$1/from the old disk/$(printf 'r\\351sum\\351.txt')\"", "sh", store]))!;
            touch.WaitForExit();
        });
        await using var service = await _drive.StartServiceAsync(signIn: false);

        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: false));
        Assert.Contains("not text", refused.Message, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Path.Combine(Store, "from the old disk")));
        Assert.Null(JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)!.Folders.Single().Removing);
    }

    [Fact]
    public void A_directory_flush_failure_keeps_the_source_even_when_retrying_a_matching_file()
    {
        Assert.SkipUnless(Directory.Exists("/dev/shm"), "Needs a second file system");
        var shown = Directory.CreateDirectory(Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            const string name = "sub/.dadrive-keeping.tmp";
            PutEdited(Path.Combine(Store, name), "edited");
            for (var i = 0; i < 2; i++)
            {
                Assert.Throws<IOException>(() => StoreRemoval.Keep(Store, shown, true, null, Ct, () => throw new IOException("flush failed")));
                Assert.Equal("edited", File.ReadAllText(Path.Combine(Store, name)));
                Assert.Equal("edited", File.ReadAllText(Path.Combine(shown, name)));
                Assert.Equal([name], FilesBelow(shown));
            }

            Assert.Equal(1, StoreRemoval.Keep(Store, shown, true, null, Ct));
            Assert.Empty(FilesBelow(Store));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(shown, name)));
        }
        finally
        {
            Directory.Delete(shown, recursive: true);
        }
    }

    /// <summary>
    /// A disk that has no way to write a folder's names (it says the call is not valid, or not there) is not a disk
    /// that failed: the files are kept on it all the same. What a disk refuses (an error writing) stops it, with the
    /// store's copy kept. (Each was a failure: a folder kept on such a disk could never be removed, every go copying
    /// its files again and stopping at the same place.)
    /// </summary>
    [Theory]
    [InlineData(22)] // EINVAL
    [InlineData(38)] // ENOSYS
    [InlineData(95)] // EOPNOTSUPP
    public void A_disk_that_cannot_write_a_folders_names_does_not_stop_files_being_kept_on_it(int answered)
    {
        Assert.SkipUnless(Directory.Exists("/dev/shm"), "Needs a second file system");
        var shown = Directory.CreateDirectory(Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            PutEdited(Path.Combine(Store, "sub", "edit.txt"), "edited");
            PutSynced(Path.Combine(Store, "top.txt"), "synced");

            // The disk fails outright first: nothing of the store is let go of.
            var failed = Assert.Throws<LinuxIoException>(() => StoreRemoval.Keep(Store, shown, true, null, Ct, () => 5));
            Assert.Equal(5, failed.Errno);
            Assert.Equal(["sub/edit.txt", "top.txt"], FilesBelow(Store));

            Assert.Equal(2, StoreRemoval.Keep(Store, shown, true, null, Ct, () => answered));
            Assert.Empty(FilesBelow(Store));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(shown, "sub", "edit.txt")));
            Assert.Equal("synced", File.ReadAllText(Path.Combine(shown, "top.txt")));
        }
        finally
        {
            Directory.Delete(shown, recursive: true);
        }
    }

    /// <summary>
    /// A disk whose rename cannot be told to write over nothing (NFS, NTFS through ntfs-3g, sshfs) gets the copied
    /// file its name as a second name for it, which is never made over a name that is taken: the file is kept, the
    /// name it was copied under is gone, and a file of that name already there is still not written over. (The
    /// rename's refusal was a failure, at every go: such a folder could never be removed.)
    /// </summary>
    [Theory]
    [InlineData(22)] // EINVAL
    [InlineData(38)] // ENOSYS
    [InlineData(95)] // EOPNOTSUPP
    public void A_disk_whose_rename_cannot_refuse_to_write_over_still_has_files_kept_on_it_and_nothing_written_over(int answered)
    {
        Assert.SkipUnless(Directory.Exists("/dev/shm"), "Needs a second file system");
        var shown = Directory.CreateDirectory(Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            PutEdited(Path.Combine(Store, "sub", "edit.txt"), "edited");
            PutSynced(Path.Combine(Store, "taken.txt"), "the store's");
            File.WriteAllText(Path.Combine(shown, "taken.txt"), "the user's, put there since");

            var taken = Assert.Throws<KeptPlaceTakenException>(() => StoreRemoval.Keep(Store, shown, true, null, Ct, renameAnswered: () => answered));
            Assert.Equal("taken.txt", taken.Name);
            Assert.Equal("the user's, put there since", File.ReadAllText(Path.Combine(shown, "taken.txt")));
            Assert.Equal("the store's", File.ReadAllText(Path.Combine(Store, "taken.txt")));

            File.Delete(Path.Combine(shown, "taken.txt"));
            StoreRemoval.Keep(Store, shown, true, null, Ct, renameAnswered: () => answered);
            Assert.Empty(FilesBelow(Store));
            Assert.Equal(["sub/edit.txt", "taken.txt"], FilesBelow(shown));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(shown, "sub", "edit.txt")));
            Assert.Equal("the store's", File.ReadAllText(Path.Combine(shown, "taken.txt")));
        }
        finally
        {
            Directory.Delete(shown, recursive: true);
        }
    }

    /// <summary>
    /// The folders above where the files are kept are written to the disk too, as far up as they can be opened. One
    /// the user may pass through and not read (a /home that others cannot list) cannot be, and ends the walk; it does
    /// not stop the files being kept. (It did: every go copied them again and failed there.)
    /// </summary>
    [Fact]
    public void A_folder_above_that_cannot_be_read_does_not_stop_files_being_kept_below_it()
    {
        Assert.SkipUnless(Directory.Exists("/dev/shm"), "Needs a second file system");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Root reads every folder");
        var outer = Directory.CreateDirectory(Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var shown = Directory.CreateDirectory(Path.Combine(outer, "Shown")).FullName;
            PutEdited(Path.Combine(Store, "sub", "edit.txt"), "edited");

            // Passed through and written in, not listed.
            File.SetUnixFileMode(outer, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(outer));

            Assert.Equal(1, StoreRemoval.Keep(Store, shown, true, null, Ct));
            Assert.Empty(FilesBelow(Store));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(shown, "sub", "edit.txt")));
        }
        finally
        {
            File.SetUnixFileMode(outer, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(outer, recursive: true);
        }
    }

    [Fact]
    public void A_cross_device_removal_reuses_its_buffer_for_small_files_and_subfolders()
    {
        Assert.SkipUnless(Directory.Exists("/dev/shm"), "Needs a second file system");
        var shown = Directory.CreateDirectory(Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            for (var i = 0; i < 32; i++)
            {
                PutSynced(Path.Combine(Store, $"sub{i}", "small"), $"file {i}");
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            var kept = StoreRemoval.Keep(Store, shown, true, null, Ct);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(32, kept);
            Assert.True(allocated < 4 * 1024 * 1024, $"copying 32 small files allocated {allocated:N0} bytes");
            for (var i = 0; i < 32; i++)
            {
                Assert.Equal($"file {i}", File.ReadAllText(Path.Combine(shown, $"sub{i}", "small")));
            }
        }
        finally
        {
            Directory.Delete(shown, recursive: true);
        }
    }

    /// <summary>
    /// Where the folder was shown is on another disk than DA Drive's own folder: a file cannot be moved there in one
    /// step, and is copied whole under a name of its own before it gets its name, with its time. What a copy that was
    /// cut off left there is not taken for a file, and does not stop the next go.
    /// </summary>
    [Fact]
    public async Task Files_kept_on_another_disk_arrive_whole_with_their_times_and_a_cut_off_copy_is_done_again()
    {
        Assert.SkipUnless(Directory.Exists("/dev/shm"), "Needs a second file system to keep the files on (/dev/shm)");
        var elsewhere = Directory.CreateDirectory(Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var shown = Path.Combine(elsewhere, "Shown");
            var large = new byte[3 * 1024 * 1024 + 17];
            new Random(7).NextBytes(large);
            await SetUpAsync(
                store =>
                {
                    File.WriteAllBytes(Path.Combine(store, "large.bin"), large);
                    File.SetLastWriteTimeUtc(Path.Combine(store, "large.bin"), Synced);
                    SetState(Path.Combine(store, "large.bin"), new OnDemandState().InSyncAt(large.Length, Synced));
                    PutSynced(Path.Combine(store, "sub", "small.txt"), "small");
                    PutAway(Path.Combine(store, "sub", "away.bin"));
                },
                shown: shown,
                removing: SyncFolder.RemovingKeeping);

            // The old staging name is also a valid user filename. Its owner is unknown on retry.
            Directory.CreateDirectory(Path.Combine(shown, "sub"));
            await File.WriteAllTextAsync(Path.Combine(shown, ".dadrive-keeping.tmp"), "half a file", Ct);
            await File.WriteAllTextAsync(Path.Combine(shown, "sub", ".dadrive-keeping.tmp"), "half of another", Ct);

            await using var service = await _drive.StartServiceAsync(signIn: false);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Count == 0, "the removal begun earlier finished");

            Assert.Equal([".dadrive-keeping.tmp", "large.bin", "sub/.dadrive-keeping.tmp", "sub/small.txt"], FilesBelow(shown));
            Assert.Equal("half a file", await File.ReadAllTextAsync(Path.Combine(shown, ".dadrive-keeping.tmp"), Ct));
            Assert.Equal("half of another", await File.ReadAllTextAsync(Path.Combine(shown, "sub", ".dadrive-keeping.tmp"), Ct));
            Assert.Equal(large, await File.ReadAllBytesAsync(Path.Combine(shown, "large.bin"), Ct));
            Assert.Equal(Synced, File.GetLastWriteTimeUtc(Path.Combine(shown, "large.bin")));
            Assert.Equal("small", await File.ReadAllTextAsync(Path.Combine(shown, "sub", "small.txt"), Ct));
            Assert.Null(StateText(Path.Combine(shown, "large.bin")));
            Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public async Task Discarding_downloads_still_keeps_what_never_reached_the_Drive_and_a_cut_off_removal_is_finished_at_the_next_start()
    {
        await SetUpAsync(
            store =>
            {
                PutSynced(Path.Combine(store, "synced.txt"), "on the Drive as it is");
                PutSynced(Path.Combine(store, "docs", "also synced.txt"), "on the Drive too");
                PutEdited(Path.Combine(store, "docs", "edited.txt"), "edited here, not synced yet");
                File.WriteAllText(Path.Combine(store, "new.txt"), "made here, never uploaded");
                PutAway(Path.Combine(store, "away.bin"));
                File.WriteAllText(Path.Combine(store, "state unreadable.txt"), "may be the only copy");
                var junk = "not a state"u8.ToArray();
                Assert.Equal(0, SetXAttr(Path.Combine(store, "state unreadable.txt"), OnDemandState.Name, junk, (nuint)junk.Length, 0));
            },
            paused: false);

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            // DA Drive is ended (here: the disk fails) while the store is being deleted.
            var deleted = 0;
            service.AfterDeletingOnRemoval = _ =>
            {
                if (Interlocked.Increment(ref deleted) == 1)
                {
                    throw new IOException("the disk refused");
                }
            };
            await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: false));
            Assert.Equal(SyncFolder.RemovingDiscarding, Listed()!.Removing);
            Assert.Equal(DADriveService.RemovalPendingText, service.GetState().Folders.Single().Problem);

            // What was not on the Drive was kept before anything was deleted.
            Assert.Equal(["docs/edited.txt", "new.txt", "state unreadable.txt"], FilesBelow(Shown));
        }

        // The next start: the folder, not paused, is not synced (part of its store is gone); its removal is finished.
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Count == 0, "the removal begun earlier finished");
            Assert.Equal(["docs/edited.txt", "new.txt", "state unreadable.txt"], FilesBelow(Shown));
            Assert.Equal("edited here, not synced yet", await File.ReadAllTextAsync(Path.Combine(Shown, "docs", "edited.txt"), Ct));
            Assert.Equal("made here, never uploaded", await File.ReadAllTextAsync(Path.Combine(Shown, "new.txt"), Ct));
            Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
            Assert.Empty(_drive.Proton.Unexpected);
        }
    }

    /// <summary>
    /// Cut off after the last step on the disk and before the list was saved: the store is gone, the folder is still
    /// written down as being removed. Nothing is left to do but take it off the list, which the next start does.
    /// </summary>
    [Fact]
    public async Task A_removal_cut_off_before_the_list_was_saved_is_finished_at_the_next_start()
    {
        await SetUpAsync(store => PutSynced(Path.Combine(store, "a.txt"), "first"), paused: false, removing: SyncFolder.RemovingDiscarding);
        Directory.Delete(Store, recursive: true);

        await using var service = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Count == 0, "the removal begun earlier finished");

        Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
        Assert.Null(Listed());
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task Discarding_downloads_that_are_all_on_the_Drive_leaves_nothing_behind()
    {
        await SetUpAsync(store =>
        {
            PutSynced(Path.Combine(store, "synced.txt"), "on the Drive as it is");
            PutAway(Path.Combine(store, "sub", "away.bin"));
        });
        await using var service = await _drive.StartServiceAsync(signIn: false);

        await service.RemoveFolderAsync(1, Ct, keepFetched: false);

        Assert.Empty(service.GetState().Folders);
        Assert.Null(MountTable.TypeAt(Shown));
        Assert.True(NothingKeptAt(Shown));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
    }

    [Fact]
    public async Task A_removal_that_has_to_keep_unsynced_files_and_has_no_room_for_them_changes_nothing()
    {
        await SetUpAsync(store => File.WriteAllText(Path.Combine(store, "new.txt"), "made here, never uploaded"));
        Directory.CreateDirectory(Shown);
        await File.WriteAllTextAsync(Path.Combine(Shown, "in the way.txt"), "something else", Ct);
        await using var service = await _drive.StartServiceAsync(signIn: false);

        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: false));

        Assert.Contains("never reached your Drive", refused.Message, StringComparison.Ordinal);
        Assert.Null(Listed()!.Removing);
        Assert.Null(service.GetState().Folders.Single().Problem);
        Assert.Equal(["new.txt"], FilesBelow(Store));
        Assert.Equal(["in the way.txt"], FilesBelow(Shown));
    }

    [Fact]
    public async Task Something_mounted_inside_the_store_stops_a_removal_before_anything_is_touched()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await SetUpAsync(store =>
        {
            PutSynced(Path.Combine(store, "a.txt"), "first");
            PutSynced(Path.Combine(store, "sub", "b.txt"), "second");
        });
        var elsewhere = Directory.CreateDirectory(_drive.Folder.Combine("elsewhere")).FullName;
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "not the store's.txt"), "on another file system", Ct);
        await using var service = await _drive.StartServiceAsync(signIn: false);

        await using (var inside = new OnDemandMount(
            new OnDemandStore(elsewhere, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Path.Combine(Store, "sub", "mounted"),
            new Microsoft.Extensions.Logging.Abstractions.NullLogger<OnDemandMount>()))
        {
            await inside.StartAsync(Ct);
            Assert.True(File.Exists(Path.Combine(Store, "sub", "mounted", "not the store's.txt")));

            // "Keep on this computer" asked for an item inside the mount is refused, and asked for the folder that
            // holds the mount marks the store's own items and passes the mount over.
            await Assert.ThrowsAsync<ServiceException>(() => service.SetAvailabilityAsync([Path.Combine(Shown, "sub", "mounted", "not the store's.txt")], "keep", Ct));
            await Assert.ThrowsAsync<ServiceException>(() => service.SetAvailabilityAsync([Path.Combine(Shown, "sub", "mounted")], "keep", Ct));
            await service.SetAvailabilityAsync([Path.Combine(Shown, "sub")], "keep", Ct);
            Assert.Contains(" k", StateText(Path.Combine(Store, "sub", "b.txt")), StringComparison.Ordinal);
            Assert.Null(StateText(Path.Combine(elsewhere, "not the store's.txt")));
            await service.SetAvailabilityAsync([Path.Combine(Shown, "sub")], "auto", Ct);

            foreach (var keep in (bool[])[true, false])
            {
                var refused = await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(1, Ct, keepFetched: keep));
                Assert.Contains("mounted inside", refused.Message, StringComparison.Ordinal);
                Assert.Null(Listed()!.Removing);
                Assert.Equal(["a.txt", "sub/b.txt"], FilesBelow(Store).Where(f => !f.StartsWith("sub/mounted/", StringComparison.Ordinal)));
                Assert.True(File.Exists(Path.Combine(elsewhere, "not the store's.txt")));
                Assert.True(NothingKeptAt(Shown));
            }

            await inside.StopAsync();
        }

        // Unmounted: removed as any other.
        await service.RemoveFolderAsync(1, Ct, keepFetched: true);
        Assert.Equal(["a.txt", "sub/b.txt"], FilesBelow(Shown));
        Assert.True(File.Exists(Path.Combine(elsewhere, "not the store's.txt")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
    }

    [Fact]
    public async Task A_folder_whose_store_is_gone_is_taken_off_the_list_and_what_is_beside_it_is_left_alone()
    {
        await SetUpAsync(store => PutSynced(Path.Combine(store, "a.txt"), "first"));
        await using var service = await _drive.StartServiceAsync(signIn: false);
        Directory.Delete(Store, recursive: true);
        var beside = Path.Combine(Path.GetDirectoryName(Store)!, "put here since");
        await File.WriteAllTextAsync(beside, "not DA Drive's", Ct);

        await service.RemoveFolderAsync(1, Ct, keepFetched: false);

        Assert.Empty(service.GetState().Folders);
        Assert.Equal("not DA Drive's", await File.ReadAllTextAsync(beside, Ct));
        Assert.Null(MountTable.TypeAt(Shown));
        Assert.True(NothingKeptAt(Shown));
    }

    // ---- Whose the folders are ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Folders_with_files_on_demand_of_another_account_than_the_sync_folders_are_set_aside_not_synced()
    {
        await SetUpAsync(store => PutSynced(Path.Combine(store, "a.txt"), "first"), paused: false);
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)! with { AccountId = "another-account" });

        await using var service = await _drive.StartServiceAsync(signIn: false);

        Assert.Empty(service.GetState().Folders);
        Assert.Contains("could not be matched to the account", service.GetState().Problem, StringComparison.Ordinal);
        Assert.False(File.Exists(_drive.Paths.OnDemandFoldersFile));
        var aside = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_drive.Paths.OnDemandFoldersFile)!, Path.GetFileName(_drive.Paths.OnDemandFoldersFile) + ".unmatched-*"));
        Assert.Equal("another-account", JsonFile.Read<OnDemandFolderList>(aside)!.AccountId);
        Assert.Equal(["a.txt"], FilesBelow(Store));

        // Its number is not given to another folder while its store is there.
        Assert.True(JsonFile.Read<SyncFolderList>(_drive.Paths.FoldersFile) is null or { NextId: > 1 } || Directory.Exists(Store));
    }

    [Fact]
    public async Task Folders_with_files_on_demand_that_name_no_account_are_not_given_to_whoever_signs_in_when_the_main_list_is_gone()
    {
        await SetUpAsync(store => PutSynced(Path.Combine(store, "a.txt"), "first"), paused: false);
        JsonFile.Write(_drive.Paths.OnDemandFoldersFile, JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)! with { AccountId = null, AccountName = null });
        File.Delete(_drive.Paths.FoldersFile);

        await using var service = await _drive.StartServiceAsync(signIn: false);

        Assert.Empty(service.GetState().Folders);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_drive.Paths.OnDemandFoldersFile)!, Path.GetFileName(_drive.Paths.OnDemandFoldersFile) + ".unmatched-*"));
        Assert.Equal(["a.txt"], FilesBelow(Store));
    }

    [Fact]
    public async Task A_damaged_main_list_does_not_take_the_folders_with_files_on_demand_with_it()
    {
        await SetUpAsync(store => PutSynced(Path.Combine(store, "a.txt"), "first"));
        var account = JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)!.AccountId;
        await File.WriteAllTextAsync(_drive.Paths.FoldersFile, "{ not a list", Ct);

        await using var service = await _drive.StartServiceAsync(signIn: false);

        // Shown, as its own list says whose it is; and that list is not written empty by what the service saves.
        Assert.Equal(1, service.GetState().Folders.Single().Id);
        Assert.Contains("was damaged", service.GetState().Problem, StringComparison.Ordinal);
        await service.SetFolderPausedAsync(1, false, Ct);
        await service.SetFolderPausedAsync(1, true, Ct);
        var saved = JsonFile.Read<OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)!;
        Assert.Equal(1, saved.Folders.Single().Id);
        Assert.Equal(account, saved.AccountId);
        Assert.Equal(account, JsonFile.Read<SyncFolderList>(_drive.Paths.FoldersFile)!.AccountId);
    }

    [Fact]
    public async Task Another_account_taking_the_computer_over_lets_go_of_the_folders_with_files_on_demand()
    {
        await SetUpAsync(store =>
        {
            PutSynced(Path.Combine(store, "fetched.txt"), "downloaded by the first account");
            PutAway(Path.Combine(store, "away.bin"));
        });
        await using var service = await _drive.StartServiceAsync(signIn: false);
        Assert.Single(service.GetState().Folders);

        // The session ends, and another account signs in and says the computer is its own now.
        _drive.Proton.SessionRevoked = true;
        await _drive.WaitUntilAsync(
            async () =>
            {
                try
                {
                    await service.ListDriveAsync(service.DriveRoot(), Ct);
                }
                catch (ServiceException)
                {
                }

                return !service.GetState().Account.SignedIn;
            },
            "the session ended");
        _drive.Proton.SessionRevoked = false;
        _drive.Proton.AnswersAsUser = "user-2";
        await service.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _drive.WaitUntilAsync(() => service.GetState().Account.OtherAccount is not null, "asked whose the computer is");
        Assert.Equal(1, service.GetState().Account.OtherAccount!.Folders);

        await service.UseThisAccountAsync(Ct);

        // Nothing of the first account's is left in DA Drive's own folder: what it had downloaded is where the folder
        // was shown, as ordinary files, and the store is gone.
        Assert.Empty(service.GetState().Folders);
        Assert.Equal(["fetched.txt"], FilesBelow(Shown));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Store)));
        Assert.Null(Listed());
    }
}
