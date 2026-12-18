// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of 8daf93c (docs/review-2026-12-18-8daf93c.md): its diagnostic tests, kept as regression tests.

using DADrive.Core.Backend;
using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

public sealed class MatchingParentRenameTests : ReviewedMoveTestsBase
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task Matching_parent_renames(bool noDigest, bool edit) =>
        CheckAsync(Move.Parents, noDigest, edit);
}

public sealed class InterruptedComparisonTests : ReviewedMoveTestsBase
{
    [Theory]
    [InlineData(Move.Both, true)]
    [InlineData(Move.Both, false)]
    [InlineData(Move.Local, true)]
    public Task Interrupted_comparison(Move move, bool failRead) =>
        CheckAsync(move, noDigest: true, edit: move == Move.Both, failRead);
}

public sealed class RemoteRenameSiblingsTests : ReviewedMoveTestsBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_remote_rename_does_not_hold_other_files(bool failRead) =>
        CheckAsync(Move.Remote, noDigest: true, edit: true, failRead);
}

public abstract class ReviewedMoveTestsBase : HostileServerTestsBase
{
    public enum Move { Local, Both, Parents, Remote }

    private protected async Task CheckAsync(Move move, bool noDigest, bool edit, bool failRead = false)
    {
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var before = Path.Combine(local, "Before");
        var path = Path.Combine(before, "notes.txt");
        string remote, parent, link;
        using (var other = new ProtonDriveHarness(Drive.Proton))
        {
            await using var maker = await other.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Sync", Ct);
            parent = await maker.CreateDriveFolderAsync(remote, "Before", Ct);
            var source = other.Folder.Combine("notes.txt");
            await ProtonDriveHarness.WriteOldAsync(source, "old");
            maker.StartUpload(source, parent);
            await other.WaitUntilAsync(() => maker.GetState().Transfers.Any(t => t.Status == ActivityStatus.Done), "old upload");
            link = Assert.Single(await maker.ListDriveAsync(parent, Ct)).Id;
            if (noDigest) Server.Find(link)!.Active!.XAttr = null;
        }
        int folderId;
        await using (var first = await Drive.StartServiceAsync())
        {
            folderId = (await first.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folderId)?.Count == 1, "original sync");
            await first.SetFolderPausedAsync(folderId, true, Ct);
            await first.WipeDamageRecordsAsync(Ct);
        }

        var originalId = TestFolder.IdOf(path);
        var originalTime = File.GetLastWriteTimeUtc(path);
        var expected = edit ? "xyz" : "old";
        if (edit)
        {
            File.WriteAllText(path, expected);
            File.SetLastWriteTimeUtc(path, originalTime);
        }

        await using var web = await Drive.SignInAsync();
        var directoryName = move == Move.Parents ? "After" : "Before";
        var fileName = move == Move.Parents ? "notes.txt" : "renamed.txt";
        var finalPath = Path.Combine(local, directoryName, fileName);
        const int siblings = 12;
        if (move == Move.Remote)
        {
            await web.Browser.RenameAsync(link, fileName, Ct);
            for (var i = 0; i < siblings; i++)
                await ProtonDriveHarness.WriteOldAsync(Path.Combine(before, $"other-{i}.txt"), "also new");
        }
        else if (move == Move.Parents)
        {
            Directory.Move(before, Path.Combine(local, "After"));
            await web.Browser.RenameAsync(parent, "After", Ct);
        }
        else
        {
            File.Move(path, finalPath);
            if (move == Move.Both) await web.Browser.RenameAsync(link, fileName, Ct);
        }
        await Drive.WaitUntilAsync(() => DateTime.UtcNow - originalTime > TimeSpan.FromSeconds(1), "past the upload delay");

        var blobs = Server.Find(link)!.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        int reads = 0, lookups = 0, refused = 0;
        var start = Drive.Log.Lines.Count;
        Drive.Proton.AnswerWith = request =>
        {
            if (request.Method != HttpMethod.Get) return null;
            if (blobs.Contains(request.RequestUri!.AbsolutePath)) Interlocked.Increment(ref reads);
            if (!request.RequestUri.AbsolutePath.EndsWith("/links/" + link, StringComparison.Ordinal)) return null;
            var attempt = Interlocked.Increment(ref lookups);
            if (!failRead || (move != Move.Remote && attempt != (move == Move.Local ? 2 : 1))) return null;
            Interlocked.Increment(ref refused);
            return new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"Code":2000,"Error":"not now"}""", System.Text.Encoding.UTF8, "application/json"),
            };
        };
        string result;
        await using (var resumed = await Drive.StartServiceAsync(signIn: false))
        {
            await resumed.SetFolderPausedAsync(folderId, false, Ct);
            if (move == Move.Remote && failRead)
            {
                // The moved file's link cannot be looked up: the rest of its folder syncs all the same, and the file is
                // named as not compared yet, the folder not up to date. Refused, the listing of the folder stopped at it
                // and none of the twelve went up (review of 8daf93c).
                await Drive.WaitUntilAsync(async () =>
                    (await web.Browser.ListAsync(parent, Ct)).Count(i => i.Name.StartsWith("other-", StringComparison.Ordinal)) == siblings
                    && resumed.GetState().Folders.Single().NotSynced?.Contains("not been compared with the Drive yet", StringComparison.Ordinal) == true,
                    () => $"the others up, the file named (the folder says: {resumed.GetState().Folders.Single().Status}, {resumed.GetState().Folders.Single().NotSynced})");
                Assert.NotEqual(FolderStatus.UpToDate, resumed.GetState().Folders.Single().Status);
                Assert.Single(Server.Find(link)!.Revisions, r => r.State != FakeDrive.RevisionState.Draft);

                // Answered again: the next look compares it, by itself, and the edit goes up.
                Drive.Proton.AnswerWith = null;
            }

            await Drive.WaitUntilAsync(async () => resumed.GetState().Status == OverallStatus.UpToDate &&
                (await web.Browser.ListAsync(remote, Ct)).Any(i => i.Id == parent && i.Name == directoryName) &&
                (await web.Browser.ListAsync(parent, Ct)).Any(i => i.Id == link && i.Name == fileName), "the rename and sync");
            Drive.Proton.AnswerWith = null;
            if (failRead && move != Move.Remote)
            {
                Assert.Equal(1, refused);
                Assert.Contains(Drive.Log.Lines.Skip(start), l => l.Contains("Whether a file here is the same as the Drive", StringComparison.Ordinal));
            }
            Assert.Equal(originalId, TestFolder.IdOf(finalPath));
            Assert.Equal(expected, File.ReadAllText(finalPath));
            var initial = await DownloadAsync(web, link);
            var records = resumed.ContentRecordsOf(folderId)!;
            var previous = records.LastPassFinishedUtc;
            resumed.CheckForDamageNow(folderId);
            await Drive.WaitUntilAsync(() => records.LastPassFinishedUtc != previous, "damage check finished");
            var earlier = Drive.Log.Lines.Count(l => l.Contains("compared with the Drive in", StringComparison.Ordinal));
            resumed.CompareWithDrive(folderId);
            await Drive.WaitUntilAsync(() => Drive.Log.Lines.Count(l => l.Contains("compared with the Drive in", StringComparison.Ordinal)) > earlier
                && !resumed.GetState().Folders.Single().ComparingWithDrive, "comparison finished");
            var state = resumed.GetState();
            var card = state.Folders.Single();
            var after = await DownloadAsync(web, link);
            var baseline = records.TryGet(originalId, out var seen) ? (seen.Verified ? "verified" : "local") : "missing";
            result = $"lookups={lookups} refused={refused} reads={reads} local={expected} initialDrive={initial} afterChecks={after} status={state.Status}/{card.Status} damaged={state.DamagedFileCount} notice={card.NotSynced} record={baseline}";
        }
        await using var again = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => again.GetState().Status == OverallStatus.UpToDate || again.GetState().DamagedFileCount > 0, "restart");
        var restarted = await DownloadAsync(web, link);
        var versions = Server.Find(link)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
        Assert.True(versions == (edit ? 2 : 1) && restarted == expected && File.ReadAllText(finalPath) == expected,
            $"{result} restart={restarted} versions={versions} status={again.GetState().Status} local={File.ReadAllText(finalPath)}");
    }

    private async Task<string> DownloadAsync(IDriveBackend web, string id)
    {
        var copy = Drive.Folder.Combine("copy-" + Guid.NewGuid().ToString("N"));
        await web.Browser.DownloadAsync(id, copy, null, Ct);
        return File.ReadAllText(copy);
    }
}
