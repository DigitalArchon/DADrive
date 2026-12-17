// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using System.Runtime.InteropServices;

namespace DADrive.Core.Tests;

public sealed class ArchiveSafetyTests : EncryptedFolderSyncBase
{
    private static FolderInfo Card(DADriveService a) => a.GetState().Archives!.Single();

    private async Task<string> MakeAsync()
    {
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "private-document.txt"), "old");
        return local;
    }

    private async Task<FolderInfo> RunAsync(DADriveService a, string local, ArchiveEncryption how = ArchiveEncryption.None, string? code = null)
    {
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", how, code, KeepKey: false), Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true, Archive.DoneUtc: not null } && (how != ArchiveEncryption.OwnCode || !Card(a).Archive!.KeyHere), "archived and locked");
        return Card(a);
    }

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetXAttr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, int flags);

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetXAttr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size);

    private async Task CheckReadOnlyAsync(DADriveService a, string local, string path, string attribute, byte[] marker)
    {
        var before = File.GetLastWriteTimeUtc(path);
        var contents = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(0, SetXAttr(path, attribute, marker, (nuint)marker.Length, 0));
        Assert.Null((await a.PreviewArchiveAsync(local, "Box", ArchiveEncryption.None, Ct)).Problem);
        Unchanged();
        var card = await RunAsync(a, local);
        Unchanged();
        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(() => Card(a).Paused && Card(a).Archive!.DoneUtc > card.Archive!.DoneUtc, "updated");
        Unchanged();

        void Unchanged()
        {
            Assert.Equal(contents, File.ReadAllBytes(path));
            Assert.Equal(before, File.GetLastWriteTimeUtc(path));
            var actual = new byte[marker.Length];
            Assert.Equal((nint)marker.Length, GetXAttr(path, attribute, actual, (nuint)actual.Length));
            Assert.Equal(marker, actual);
        }
    }

    [Fact]
    public async Task Archive_does_not_remove_prior_partial()
    {
        await using var a = await A.StartServiceAsync();
        var local = await MakeAsync();
        var partial = Path.Combine(local, ".~report-Temp-abc123.tmp");
        await ProtonDriveHarness.WriteOldAsync(partial, "partial");
        await CheckReadOnlyAsync(a, local, partial, "user.dadrive.download-in-progress", [49]);
    }

    [Fact]
    public async Task Preview_does_not_modify_a_placeholder()
    {
        await using var a = await A.StartServiceAsync();
        var local = await MakeAsync();
        var path = Path.Combine(local, "report.protondoc");
        await ProtonDriveHarness.WriteOldAsync(path, DocumentPlaceholders.Note);
        var stamp = BitConverter.GetBytes(File.GetLastWriteTimeUtc(path).AddDays(-1).Ticks);
        await CheckReadOnlyAsync(a, local, path, "user.dadrive.placeholder-time", stamp);
    }

    [Fact]
    public async Task Archive_warns_about_omissions()
    {
        await using var a = await A.StartServiceAsync();
        var local = await MakeAsync();
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "research.tmp"), "kept for reference");
        File.CreateSymbolicLink(Path.Combine(local, "linked"), "private-document.txt");
        var preview = await a.PreviewArchiveAsync(local, "Box", ArchiveEncryption.None, Ct);
        Assert.NotNull(preview.Omitted);
        var card = await RunAsync(a, local);
        var files = await a.ListDriveAsync(card.RemoteFolderId, Ct);
        Assert.Equal("private-document.txt", Assert.Single(files).Name);
        Assert.Contains("1 temporary", card.NotSynced, StringComparison.Ordinal);
        Assert.Contains("1 link", card.NotSynced, StringComparison.Ordinal);
        var into = Directory.CreateDirectory(A.Folder.Combine("Downloads")).FullName;
        var transfer = a.StartDownloadFolder(card.RemoteFolderId, "Box", into);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == transfer).Status == ActivityStatus.Done, "downloaded");
        var downloaded = Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(into, "Box")));
        Assert.Equal("private-document.txt", Path.GetFileName(downloaded));
        Assert.Equal("old", await File.ReadAllTextAsync(downloaded, Ct));
    }

    [Fact]
    public async Task Locked_archive_keeps_its_names_out_of_Overview()
    {
        await using var a = await A.StartServiceAsync();
        await RunAsync(a, await MakeAsync(), ArchiveEncryption.OwnCode, DADriveCode.New().ToString());
        var s = a.GetState();
        Assert.DoesNotContain(s.Activity, t => t.Name == "private-document.txt");
    }

    [Fact]
    public async Task Locked_archive_does_not_disrupt_records()
    {
        await using var a = await A.StartServiceAsync();
        await a.CreateCodeAsync(Ct);
        await RunAsync(a, await MakeAsync(), ArchiveEncryption.OwnCode, DADriveCode.New().ToString());
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records!.Problem != null || a.GetState().Records is { On: true, Busy: false, Progress: null }, "records ready");
        Assert.Null(a.GetState().Records!.Problem);
    }

    [Fact]
    public async Task Drive_code_archive_recovers_after_signout()
    {
        await using var a = await A.StartServiceAsync();
        var code = await a.CreateCodeAsync(Ct);
        var card = await RunAsync(a, await MakeAsync(), ArchiveEncryption.DriveCode);
        await a.SignOutAsync(Ct);
        await a.BeginSignInAsync();
        await A.WaitUntilAsync(() => a.GetState().Account.SignInUrl is not null, "URL");
        A.Proton.SignInInBrowser(a.GetState().Account.SignInUrl!);
        await A.WaitUntilAsync(() => a.GetState().Account.SignedIn, "signed in again");
        await a.EnterCodeAsync(code, Ct);
        var items = await a.ListDriveAsync(card.RemoteFolderId, Ct);
        Assert.Contains(items, f => f.Name == "private-document.txt");
        Assert.Contains(a.ShowRecoverySheet().Folders, f => f.Name == "Box");
        Assert.True(Card(a).Paused);
        Assert.Equal(card.Archive!.DoneUtc, Card(a).Archive!.DoneUtc);
    }

    /// <summary>
    /// Its own key gone from the keyring (an item that cannot be read gives the same) while the DA Drive code is here: the
    /// archive is not shown as needing the code, which pasting again would not change; it opens, downloads and updates
    /// with the code, and the update keeps its key again.
    /// </summary>
    [Fact]
    public async Task Drive_code_archive_without_its_key_item_opens_with_the_code_here()
    {
        var a = await A.StartServiceAsync();
        await a.CreateCodeAsync(Ct);
        var local = await MakeAsync();
        var card = await RunAsync(a, local, ArchiveEncryption.DriveCode);
        await a.DisposeAsync();
        foreach (var item in Directory.EnumerateFiles(A.Paths.VaultDirectory, "archive-key-*"))
        {
            File.Delete(item);
        }

        a = await A.StartServiceAsync(signIn: false);
        await using var _a = a;
        await A.WaitUntilAsync(() => a.GetState().Archives is [_] && a.GetState().Code?.Held == true, "started again with the code");
        Assert.True(Card(a).Archive!.KeyHere);
        Assert.Contains(await a.ListDriveAsync(card.RemoteFolderId, Ct), f => f.Name == "private-document.txt");

        var into = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        var transfer = a.StartDownloadFolder(card.RemoteFolderId, "Box", into);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == transfer).Status == ActivityStatus.Done, "downloaded with the code");
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(into, "Box", "private-document.txt"), Ct));

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.txt"), "later");
        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true, Archive.DoneUtc: { } done } && done > card.Archive!.DoneUtc, "updated with the code");
        Assert.Single(Directory.EnumerateFiles(A.Paths.VaultDirectory, "archive-key-*"));
    }

    [Fact]
    public async Task A_failed_save_after_the_archive_stops_keeps_the_previous_date_and_shows_the_failure()
    {
        var local = await MakeAsync();
        var blocked = A.Paths.ArchivesFile + ".new";
        FolderInfo card;
        await using (var first = await A.StartServiceAsync())
        {
            card = await RunAsync(first, local);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "added.txt"), "added");
            // Update has saved the running state. Fail the next atomic save after the upload is committed.
            A.Proton.HoldAnswer = request =>
            {
                if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(blocked);
                }
                return null;
            };
            await first.UpdateArchiveAsync(card.Id, null, false, Ct);
            await A.WaitUntilAsync(() => Card(first).Status == FolderStatus.Failed || Card(first).Paused, "archive save attempted");
            Assert.Equal(FolderStatus.Failed, Card(first).Status);
            Assert.Contains("could not save", Card(first).Problem, StringComparison.Ordinal);
            Assert.Equal(card.Archive!.DoneUtc, Card(first).Archive!.DoneUtc);
            A.Proton.HoldAnswer = null;
            Directory.Delete(blocked);
        }

        await using var resumed = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => Card(resumed).Paused && Card(resumed).Archive!.DoneUtc > card.Archive!.DoneUtc,
            "archive confirmed after restart");
        Assert.Contains(await resumed.ListDriveAsync(card.RemoteFolderId, Ct), item => item.Name == "added.txt");
    }

    [Fact]
    public async Task Plain_preview_disallows_whole_drive_sync()
    {
        await using var a = await A.StartServiceAsync();
        var whole = Directory.CreateDirectory(A.Folder.Combine("My Drive")).FullName;
        await a.AddFolderAsync(whole, a.DriveRoot(), "My files", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "whole drive ready");
        var local = await MakeAsync();
        var preview = await a.PreviewArchiveAsync(local, "Box", ArchiveEncryption.None, Ct);
        var err = await Record.ExceptionAsync(() => a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", ArchiveEncryption.None), Ct));
        Assert.NotNull(preview.Problem);
        Assert.IsType<ServiceException>(err);
        Assert.DoesNotContain(await a.ListDriveAsync(a.DriveRoot(), Ct), f => f.Name == DADriveService.ArchivesFolderName);
    }

    [Fact]
    public async Task Locked_drive_code_folder_can_be_opened_with_code()
    {
        await using var a = await A.StartServiceAsync();
        var code = await a.CreateCodeAsync(Ct);
        var card = await RunAsync(a, await MakeAsync(), ArchiveEncryption.DriveCode);
        await a.SignOutAsync(Ct);
        await a.BeginSignInAsync();
        await A.WaitUntilAsync(() => a.GetState().Account.SignInUrl is not null, "URL");
        A.Proton.SignInInBrowser(a.GetState().Account.SignInUrl!);
        await A.WaitUntilAsync(() => a.GetState().Account.SignedIn, "signed in again");
        var folder = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(f => f.Name == "Box");
        Assert.True(folder.Locked);
        await a.UnlockDriveFolderAsync(card.RemoteFolderId, code, false, Ct);
        Assert.Contains(await a.ListDriveAsync(card.RemoteFolderId, Ct), item => item.Name == "private-document.txt");
        Assert.True(Card(a).Paused);
    }

    [Theory]
    [InlineData(ArchiveEncryption.None, true)]
    [InlineData(ArchiveEncryption.DriveCode, true)]
    [InlineData(ArchiveEncryption.None, false)]
    public async Task Archive_update_downloads_the_new_contents_even_with_the_original_size_and_time(ArchiveEncryption mode, bool resetTime)
    {
        A.Integrity = new DADrive.Core.Integrity.IntegrityCheckOptions();
        await using var a = await A.StartServiceAsync();
        if (mode == ArchiveEncryption.DriveCode) await a.CreateCodeAsync(Ct);
        var local = await MakeAsync();
        var card = await RunAsync(a, local, mode);
        var path = Path.Combine(local, "private-document.txt");
        var time = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, "new", Ct);
        File.SetLastWriteTimeUtc(path, resetTime ? time : time.AddSeconds(12));
        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(() => Card(a).Paused && Card(a).Archive!.DoneUtc > card.Archive!.DoneUtc, "updated");
        var into = Directory.CreateDirectory(A.Folder.Combine("Downloads")).FullName;
        var transfer = a.StartDownloadFolder(card.RemoteFolderId, "Box", into);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == transfer).Status == ActivityStatus.Done, "downloaded");
        var downloaded = Path.Combine(into, "Box", "private-document.txt");
        Assert.Equal("new", await File.ReadAllTextAsync(downloaded, Ct));
        Assert.Equal("new", await File.ReadAllTextAsync(path, Ct));
        Assert.Equal(resetTime ? time : time.AddSeconds(12), File.GetLastWriteTimeUtc(path));
        Assert.Null(Card(a).NotSynced);
        Assert.Equal(0, a.GetState().DamagedFileCount);
    }

    [Fact]
    public async Task An_update_that_cannot_check_the_previous_file_keeps_the_previous_completion_date()
    {
        await using var a = await A.StartServiceAsync();
        var local = await MakeAsync();
        var card = await RunAsync(a, local);
        var path = Path.Combine(local, "private-document.txt");
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            await a.UpdateArchiveAsync(card.Id, null, false, Ct);
            await A.WaitUntilAsync(() => Card(a).Paused || Card(a).Status is FolderStatus.Failed or FolderStatus.Incomplete,
                () => $"the unreadable file held the update, now {Card(a)}");
            Assert.False(Card(a).Paused);
            Assert.Equal(card.Archive!.DoneUtc, Card(a).Archive!.DoneUtc);
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }
    }
}
