// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An archive's folder put back from a btrfs snapshot (security review of 18 December, finding 4): at its next Update
/// the archive waits for the choice an earlier copy of a sync folder is given, and "bring it up to date from the Drive"
/// moved files of the folder to the Trash, and "keep both" threw away the archive's records, where DA Drive never
/// changes an archive's folder. Only putting the archive back as the folder is, which its Update does anyway, is taken.
/// </summary>
/// <remarks>Needs the test folder on btrfs, with the btrfs tool: elsewhere it says it was skipped.</remarks>
public sealed class ArchiveEarlierCopyTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private static FolderInfo Card(DADriveService service) => service.GetState().Archives!.Single();

    [Fact]
    public async Task An_archives_folder_put_back_from_a_snapshot_is_never_changed_by_the_choice()
    {
        var local = _drive.Folder.Combine("Box here");
        Assert.SkipUnless(Btrfs("subvolume", "create", local), "The folder could not be made a btrfs subvolume here: the test needs btrfs and its tool.");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "a, as in the snapshot");
        await using var service = await _drive.StartServiceAsync();
        await service.ArchiveFolderAsync(new ArchiveRequest(local, "Box", ArchiveEncryption.None), Ct);
        await _drive.WaitUntilAsync(() => Card(service) is { Paused: true, Archive.DoneUtc: not null }, "archived");
        var id = Card(service).Id;

        // A snapshot of the folder put in its place.
        var snapshot = _drive.Folder.Combine("snapshot");
        Assert.True(Btrfs("subvolume", "snapshot", local, snapshot));
        Directory.Move(local, local + ".before rollback");
        Directory.Move(snapshot, local);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "b.txt"), "b, only in the copy put back");

        await service.UpdateArchiveAsync(id, null, false, Ct);
        await _drive.WaitUntilAsync(
            () => Card(service) is { EarlierCopy: { Working: false } },
            () => "the earlier copy told apart: " + System.Text.Json.JsonSerializer.Serialize(Card(service)));

        foreach (var choice in new[] { EarlierCopyChoice.FromDrive, EarlierCopyChoice.KeepBoth })
        {
            var refused = await Assert.ThrowsAsync<ServiceException>(() => service.AnswerEarlierCopyAsync(id, choice, null, Ct));
            Assert.Contains("never changed by DA Drive", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal(["a.txt", "b.txt"], Directory.GetFiles(local).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var trashFiles = Path.Combine(_drive.TrashPath, "files");
        var trashed = Directory.Exists(trashFiles) ? Directory.GetFileSystemEntries(trashFiles, "*", SearchOption.AllDirectories) : [];
        Assert.True(trashed.Length == 0, "in the Trash: " + string.Join(", ", trashed.Select(f => Path.GetRelativePath(_drive.TrashPath, f))));

        // Put back as the folder is: the archive goes on from the copy, and holds what it holds.
        await service.AnswerEarlierCopyAsync(id, EarlierCopyChoice.ToDrive, null, Ct);
        await _drive.WaitUntilAsync(() => Card(service) is { EarlierCopy: null, Problem: null }, () => "the archive going on: " + System.Text.Json.JsonSerializer.Serialize(Card(service)));
        await service.UpdateArchiveAsync(id, null, false, Ct);
        await _drive.WaitUntilAsync(
            async () => Card(service) is { Paused: true } && (await service.ListDriveAsync(Card(service).RemoteFolderId, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal).SequenceEqual(["a.txt", "b.txt"]),
            "the archive as the folder is");
        Assert.Equal("a, as in the snapshot", await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct));
    }

    private static bool Btrfs(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("btrfs") { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill();

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
