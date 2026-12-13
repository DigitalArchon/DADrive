// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Configuration;
using DADrive.Encryption;
using DADrive.Ipc;
using DADrive.Secrets;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

public sealed class ArchiveDiscoveryTests : EncryptedFolderSyncBase
{
    private static FolderInfo Card(DADriveService a) => a.GetState().Archives!.Single();

    private async Task<FolderInfo> MakeAsync(DADriveService a)
    {
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "file.txt"), "saved");
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", ArchiveEncryption.OwnCode, DADriveCode.New().ToString(), KeepKey: true), Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true, Archive.DoneUtc: not null }, "archived");
        return Card(a);
    }

    [Fact]
    public async Task A_pre_release_archive_is_moved_out_of_the_list_and_engine_directory_seen_by_earlier_releases()
    {
        FolderInfo card;
        await using (var first = await A.StartServiceAsync())
        {
            card = await MakeAsync(first);
        }

        var normal = JsonFile.Read<SyncFolderList>(A.Paths.FoldersFile)!;
        var archive = Assert.Single(JsonFile.Read<SyncFolderList>(A.Paths.ArchivesFile)!.Folders);
        Assert.Empty(normal.Folders);
        Assert.True(normal.NextId > archive.Id);
        var previous = Path.Combine(A.Paths.EngineStateDirectory, card.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(Directory.Exists(previous));

        // Simulate the layout in the first development build with archives.
        Directory.Move(A.Paths.ArchiveEngineOf(card.Id), previous);
        JsonFile.Write(A.Paths.FoldersFile, normal with { Folders = [archive] });
        File.Delete(A.Paths.ArchivesFile);
        var vault = await SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, NullLogger.Instance, Ct);
        var suffix = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(card.RemoteFolderId)))[..32];
        var key = Assert.IsType<byte[]>(vault.Read("archive-key-" + suffix));
        vault.Write("encrypted-" + suffix, key);
        vault.Delete("archive-key-" + suffix);
        await using var again = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => again.GetState().Archives is [{ Paused: true, Archive.KeyKept: true }], "migrated with its key");
        Assert.Empty(again.GetState().Folders);
        Assert.Empty(JsonFile.Read<SyncFolderList>(A.Paths.FoldersFile)!.Folders);
        Assert.Equal(card.Id, Assert.Single(JsonFile.Read<SyncFolderList>(A.Paths.ArchivesFile)!.Folders).Id);
        Assert.False(Directory.Exists(previous));
        Assert.True(Directory.Exists(A.Paths.ArchiveEngineOf(card.Id)));
        Assert.Null(vault.Read("encrypted-" + suffix));
        Assert.Equal(key, vault.Read("archive-key-" + suffix));
        Assert.Contains(await again.ListDriveAsync(card.RemoteFolderId, Ct), f => f.Name == "file.txt");
    }

    [Fact]
    public async Task Updating_republishes_missing_archive_pointer()
    {
        await using var a = await A.StartServiceAsync();
        var card = await MakeAsync(a);
        await using var b = await B.StartServiceAsync();
        Assert.Single(await b.ListDriveArchivesAsync(Ct));
        var container = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.ArchivesFolderName);
        var pointer = Assert.Single(await a.ListDriveAsync(container.Id, Ct));
        await a.TrashDriveItemAsync(pointer.Id, Ct);
        Assert.Empty(await b.ListDriveArchivesAsync(Ct));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(card.LocalPath, "more.txt"), "another");
        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true } && Card(a).Archive!.DoneUtc > card.Archive!.DoneUtc, "updated");
        Assert.Contains(await a.ListDriveAsync(card.RemoteFolderId, Ct), item => item.Name == "more.txt");
        Assert.Single(await b.ListDriveArchivesAsync(Ct));
    }

    [Fact]
    public async Task Signing_out_while_the_sync_list_is_unreadable_preserves_the_unopened_archive_list()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        FolderInfo card;
        await using (var first = await A.StartServiceAsync())
        {
            card = await MakeAsync(first);
        }

        File.SetUnixFileMode(A.Paths.FoldersFile, UnixFileMode.None);
        try
        {
            await using var again = await A.StartServiceAsync(signIn: false, before: s => s.ReadRetryDelay = TimeSpan.FromMilliseconds(10));
            await A.WaitUntilAsync(() => again.GetState().Account.SignedIn, "signed in");
            Assert.Empty(again.GetState().Archives ?? []);
            await again.SignOutAsync(forgetSetUp: true, Ct);
            Assert.Equal(card.Id, Assert.Single(JsonFile.Read<SyncFolderList>(A.Paths.ArchivesFile)!.Folders).Id);
        }
        finally
        {
            if (File.Exists(A.Paths.FoldersFile))
            {
                File.SetUnixFileMode(A.Paths.FoldersFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    /// <summary>
    /// An archive list that does not fit the sync list (here it names another account, as one cut off between the two
    /// writes can) sets the archives aside, and only them: the sync folders sync, nothing writes over the archive list,
    /// and no archive is made until a start reads it.
    /// </summary>
    [Fact]
    public async Task A_doubtful_archive_list_sets_aside_the_archives_only()
    {
        var syncLocal = Directory.CreateDirectory(A.Folder.Combine("Synced")).FullName;
        string remote;
        await using (var first = await A.StartServiceAsync())
        {
            await MakeAsync(first);
            remote = await first.CreateDriveFolderAsync(first.DriveRoot(), "Synced", Ct);
            await first.AddFolderAsync(syncLocal, remote, "Synced", Ct);
            await A.WaitUntilAsync(() => first.GetState().Folders is [{ Status: FolderStatus.UpToDate }], "the sync folder up to date");
        }

        var list = JsonFile.Read<SyncFolderList>(A.Paths.ArchivesFile)!;
        JsonFile.Write(A.Paths.ArchivesFile, list with { AccountId = "another-account" });
        var doubtful = await File.ReadAllBytesAsync(A.Paths.ArchivesFile, Ct);

        await using var again = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => again.GetState().Folders is [{ Status: FolderStatus.UpToDate }], "the sync folder syncing after the start");
        Assert.Empty(again.GetState().Archives ?? []);
        Assert.Contains("The list of archives does not fit", again.GetState().Problem, StringComparison.Ordinal);

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(syncLocal, "new.txt"), "written after the start");
        await A.WaitUntilAsync(async () => (await again.ListDriveAsync(remote, Ct)).Any(i => i.Name == "new.txt"), "a new file synced");
        var folder = again.GetState().Folders.Single();
        await again.SetFolderPausedAsync(folder.Id, true, Ct);
        await again.SetFolderPausedAsync(folder.Id, false, Ct);
        Assert.Equal(doubtful, await File.ReadAllBytesAsync(A.Paths.ArchivesFile, Ct));

        var other = Directory.CreateDirectory(A.Folder.Combine("other")).FullName;
        Assert.Contains("write over it", (await Assert.ThrowsAsync<ServiceException>(() => again.ArchiveFolderAsync(new ArchiveRequest(other, "Other", ArchiveEncryption.None), Ct))).Message, StringComparison.Ordinal);
        Assert.Equal(doubtful, await File.ReadAllBytesAsync(A.Paths.ArchivesFile, Ct));
    }

    [Fact]
    public async Task Removing_only_sync_folders_on_signout_preserves_archives()
    {
        await using var a = await A.StartServiceAsync();
        var card = await MakeAsync(a);
        await a.SignOutAsync(forgetSetUp: true, Ct);
        await a.BeginSignInAsync();
        await A.WaitUntilAsync(() => a.GetState().Account.SignInUrl is not null, "URL");
        A.Proton.SignInInBrowser(a.GetState().Account.SignInUrl!);
        await A.WaitUntilAsync(() => a.GetState().Account.SignedIn, "signed in again");
        Assert.Single(await a.ListDriveArchivesAsync(Ct));
        Assert.Contains(a.GetState().Archives ?? [], item => item.Id == card.Id);
    }
}
