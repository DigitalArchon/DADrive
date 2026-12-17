// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of ec1169c (docs/review-2026-12-17-ec1169c.md): its diagnostic tests, kept as regression tests.

using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

public sealed class DigestlessPeerMoveTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plain_rename_keeps_the_other_computers_copy(bool noDigest)
    {
        string remote, link;
        using (var maker = new ProtonDriveHarness(Drive.Proton))
        {
            await using var a = await maker.StartServiceAsync();
            remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Sync", Ct);
            var source = maker.Folder.Combine("source.txt");
            await ProtonDriveHarness.WriteOldAsync(source, "old");
            a.StartUpload(source, remote);
            await maker.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Status == ActivityStatus.Done), "uploaded");
            link = Assert.Single(await a.ListDriveAsync(remote, Ct)).Id;
            if (noDigest) Server.Find(link)!.Active!.XAttr = null;
        }
        using var other = new ProtonDriveHarness(Drive.Proton);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var peer = Directory.CreateDirectory(other.Folder.Combine("Sync")).FullName;
        long before;
        await using (var a = await Drive.StartServiceAsync())
        {
            var folder = await a.AddFolderAsync(local, remote, "Sync", Ct);
            await Drive.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate &&
                a.ContentRecordsOf(folder.Id)?.Count == 1, "first computer");
            await a.SetFolderPausedAsync(folder.Id, true, Ct);
            await a.WipeDamageRecordsAsync(Ct);
        }
        await using (var b = await other.StartServiceAsync())
        {
            var folder = await b.AddFolderAsync(peer, remote, "Sync", Ct);
            await other.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate &&
                b.ContentRecordsOf(folder.Id)?.Count == 1, "second computer");
            before = TestFolder.IdOf(Path.Combine(peer, "source.txt"));
        }
        File.Move(Path.Combine(local, "source.txt"), Path.Combine(local, "renamed.txt"));
        await using (var resumed = await Drive.StartServiceAsync(signIn: false))
        {
            await resumed.SetFolderPausedAsync(resumed.GetState().Folders.Single().Id, false, Ct);
            await Drive.WaitUntilAsync(async () => resumed.GetState().Status == OverallStatus.UpToDate &&
                (await resumed.ListDriveAsync(remote, Ct)).Any(i => i.Id == link && i.Name == "renamed.txt"), "renamed on Drive");
        }
        int versions = Server.Find(link)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
        var blobs = Server.Find(link)!.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        int reads = 0;
        Drive.Proton.AnswerWith = request =>
        {
            if (request.Method == HttpMethod.Get && blobs.Contains(request.RequestUri!.AbsolutePath)) Interlocked.Increment(ref reads);
            return null;
        };
        var renamed = Path.Combine(peer, "renamed.txt");
        await using var next = await other.StartServiceAsync(signIn: false);
        await other.WaitUntilAsync(() => File.Exists(renamed) && next.GetState().Status == OverallStatus.UpToDate, "rename reached second computer");
        Assert.Equal("old", File.ReadAllText(renamed));
        var after = TestFolder.IdOf(renamed);
        Assert.True(versions == 1 && reads == 0 && before == after, $"versions={versions} peer block reads={reads} file ID changed={before != after}");
    }
}
