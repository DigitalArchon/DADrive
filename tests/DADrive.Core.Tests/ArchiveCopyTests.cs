// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An archive whose copy leaves the Drive. Nothing runs for an archive between its updates, and nothing noticed: it went
/// on being shown as archived, with a copy that was no more (found on a real account, 26 December 2026).
/// </summary>
public sealed class ArchiveCopyTests : IDisposable
{
    // Asked as often as the test can wait for: the product asks every hour.
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { ArchiveCopyLookEvery = TimeSpan.FromMilliseconds(500) } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private static FolderInfo Archive(DADriveService service) => Assert.Single(service.GetState().Archives ?? []);

    private Task SaysAsync(DADriveService service, ArchiveCopy copy) => _drive.WaitUntilAsync(
        () => service.GetState().Archives is [{ Archive: { } archive }] && archive.Copy == copy, () => $"the archive's copy said to be {copy} (now: {service.GetState().Archives?.SingleOrDefault()})");

    /// <param name="above">The folder it is in is trashed, not the archive itself.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_trashed_or_deleted_on_the_web_is_said_until_it_is_back(bool above)
    {
        var service = await _drive.StartServiceAsync();
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Projects")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "plan.txt"), "the plan");
        await service.ArchiveFolderAsync(new ArchiveRequest(local, "Projects", ArchiveEncryption.None), Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Archives is [{ Paused: true, Archive.DoneUtc: not null }], "archived");
        var done = Archive(service);
        Assert.Equal((ArchiveCopy.There, null, OverallStatus.NotSyncing), (done.Archive!.Copy, done.Problem, service.GetState().Status));
        var trashed = above ? (await service.ListDriveAsync(service.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.ArchivesFolderName).Id : done.RemoteFolderId;

        await using var web = await _drive.SignInAsync();
        await web.Browser.TrashAsync(trashed, Ct);
        await SaysAsync(service, ArchiveCopy.InTrash);
        Assert.Equal((DADriveService.ArchiveInTrashText, OverallStatus.NeedsAttention), (Archive(service).Problem, service.GetState().Status));

        // An update says so, and is not begun: there would be nothing for it to end with.
        Assert.Equal(DADriveService.ArchiveInTrashText, (await Assert.ThrowsAsync<ServiceException>(() => service.UpdateArchiveAsync(done.Id, code: null, passphrase: false, Ct))).Message);
        Assert.True(Archive(service).Paused);

        // Back: as if nothing had been.
        Assert.Empty(await web.Browser.RestoreFromTrashAsync([trashed], Ct));
        await SaysAsync(service, ArchiveCopy.There);
        Assert.Equal((null, OverallStatus.NotSyncing), (Archive(service).Problem, service.GetState().Status));

        // Deleted for good while DA Drive is not running: found at the next start.
        await service.DisposeAsync();
        await web.Browser.TrashAsync(trashed, Ct);
        Assert.Empty(await web.Browser.DeleteFromTrashAsync([trashed], Ct));
        service = await _drive.StartServiceAsync(signIn: false);
        await using var _ = service;
        await SaysAsync(service, ArchiveCopy.Deleted);
        Assert.Equal((DADriveService.ArchiveDeletedText, OverallStatus.NeedsAttention), (Archive(service).Problem, service.GetState().Status));
        Assert.Equal(DADriveService.ArchiveDeletedText, (await Assert.ThrowsAsync<ServiceException>(() => service.UpdateArchiveAsync(done.Id, code: null, passphrase: false, Ct))).Message);

        // Off the list: nothing more to say. The folder here is as it was all along.
        await service.RemoveArchiveAsync(done.Id, Ct);
        Assert.Equal(OverallStatus.NotSyncing, service.GetState().Status);
        Assert.Equal("the plan", await File.ReadAllTextAsync(Path.Combine(local, "plan.txt"), Ct));
    }

    [Fact]
    public async Task A_Drive_that_does_not_answer_says_nothing_of_an_archive()
    {
        await using var service = await _drive.StartServiceAsync();
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Projects")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "plan.txt"), "the plan");
        await service.ArchiveFolderAsync(new ArchiveRequest(local, "Projects", ArchiveEncryption.None), Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Archives is [{ Paused: true, Archive.DoneUtc: not null }], "archived");

        var asked = 0;
        _drive.Proton.FailWith = request =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains(Archive(service).RemoteFolderId, StringComparison.Ordinal))
            {
                return null;
            }

            Interlocked.Increment(ref asked);

            return new HttpRequestException("no network");
        };
        await _drive.WaitUntilAsync(() => Volatile.Read(ref asked) >= 3, "asked, with no answer");
        Assert.Equal((ArchiveCopy.There, null), (Archive(service).Archive!.Copy, Archive(service).Problem));
    }
}
