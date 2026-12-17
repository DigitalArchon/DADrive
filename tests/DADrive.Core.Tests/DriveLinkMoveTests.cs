// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of ec1169c (docs/review-2026-12-17-ec1169c.md): its diagnostic tests, kept as regression tests.

using DADrive.Core.Backend;
using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// After Delete checksums, a file whose Drive version has no signed digest, moved here, on the Drive or both alike: an
/// edit with its size and time put back goes up, and one that was only moved goes up nowhere. (One that did not move is
/// not fetched: a known issue.)
/// </summary>
public sealed class DigestlessMoveTests : DriveLinkMoveTestsBase
{
    [Theory]
    [InlineData(Move.Both, true)]
    [InlineData(Move.Local, false)]
    [InlineData(Move.Local, true)]
    [InlineData(Move.Parent, false)]
    [InlineData(Move.Parent, true)]
    [InlineData(Move.Remote, true)]
    public Task File_without_signed_digest(Move move, bool edit) => CheckAsync(move, edit, noDigest: true);
}

/// <summary>Controls of the same checks with a file that has its digest and can be read.</summary>
public sealed class DriveLinkMoveControlTests : DriveLinkMoveTestsBase
{
    [Fact]
    public Task Local_rename_control() => CheckAsync(Move.Local, false);
    [Fact]
    public Task In_place_control() => CheckAsync(Move.None, true);
}

public abstract class DriveLinkMoveTestsBase : HostileServerTestsBase
{
    public enum Move { Local, Parent, Remote, RemoteParent, None, Both }

    private protected async Task CheckAsync(Move move, bool edit, bool noDigest = false, bool unreadable = false)
    {
        if (unreadable && Environment.UserName == "root") Assert.Skip("root reads every file");
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var before = Path.Combine(local, "Before");
        var path = Path.Combine(before, "notes.txt");
        string? remote = null;
        if (noDigest)
        {
            using var other = new ProtonDriveHarness(Drive.Proton);
            await using var maker = await other.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Sync", Ct);
            var made = await maker.CreateDriveFolderAsync(remote, "Before", Ct);
            var source = other.Folder.Combine("notes.txt");
            await ProtonDriveHarness.WriteOldAsync(source, "old");
            maker.StartUpload(source, made);
            await other.WaitUntilAsync(() => maker.GetState().Transfers.Any(t => t.Status == ActivityStatus.Done), "old upload");
            Server.Find((await maker.ListDriveAsync(made, Ct)).Single().Id)!.Active!.XAttr = null;
        }
        else
        {
            Directory.CreateDirectory(before);
            await ProtonDriveHarness.WriteOldAsync(path, "old");
        }
        int folderId;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote ??= await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            folderId = (await first.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folderId)?.Count == 1, "original sync");
            // Keep the automatic restart after deletion from recording the original bytes again.
            await first.SetFolderPausedAsync(folderId, true, Ct);
            await first.WipeDamageRecordsAsync(Ct);
        }
        var originalId = TestFolder.IdOf(path);
        var originalTime = File.GetLastWriteTimeUtc(path);
        if (edit)
        {
            File.WriteAllText(path, "xyz");
            File.SetLastWriteTimeUtc(path, originalTime);
        }
        await using var web = await Drive.SignInAsync();
        var parent = Assert.Single(await web.Browser.ListAsync(remote, Ct));
        var file = Assert.Single(await web.Browser.ListAsync(parent.Id, Ct));
        if (unreadable) File.SetUnixFileMode(path, UnixFileMode.None);
        if (move is Move.Local or Move.Both) File.Move(path, Path.Combine(before, "renamed.txt"));
        if (move is Move.Remote or Move.Both) await web.Browser.RenameAsync(file.Id, "renamed.txt", Ct);
        if (move is Move.Parent) Directory.Move(before, Path.Combine(local, "After"));
        if (move is Move.RemoteParent) await web.Browser.RenameAsync(parent.Id, "After", Ct);
        var directoryName = move is Move.Parent or Move.RemoteParent ? "After" : "Before";
        var fileName = move is Move.Local or Move.Remote or Move.Both ? "renamed.txt" : "notes.txt";
        var finalPath = Path.Combine(local, directoryName, fileName);
        if (move == Move.Local && !noDigest)
        {
            for (var i = 0; i < 12; i++)
                await ProtonDriveHarness.WriteOldAsync(Path.Combine(before, $"other-{i}.txt"), "also new");
        }
        // A download without XAttr gets the time of its arrival. Resume when the test
        // engine can upload an edit immediately, avoiding a minute before its next try.
        if (noDigest) await Drive.WaitUntilAsync(() => DateTime.UtcNow - originalTime > TimeSpan.FromSeconds(1), "past the upload delay");
        string result;
        string after;
        var expected = edit ? "xyz" : "old";
        int versions;
        await using (var resumed = await Drive.StartServiceAsync(signIn: false))
        {
            try
            {
                await resumed.SetFolderPausedAsync(folderId, false, Ct);
                if (move == Move.Local && unreadable)
                {
                    int Failures() => Drive.Log.Lines.Count(l => l.Contains("The moved file could not be verified", StringComparison.Ordinal));
                    await Drive.WaitUntilAsync(() => Failures() > 0 || resumed.GetState().Status == OverallStatus.UpToDate, "first listing");
                    if (Failures() > 0)
                    {
                        var first = System.Diagnostics.Stopwatch.GetTimestamp();
                        var tried = Failures();
                        await Drive.WaitUntilAsync(() =>
                        {
                            if (System.Diagnostics.Stopwatch.GetElapsedTime(first) < TimeSpan.FromSeconds(50)) tried = Failures();
                            return Failures() > tried || resumed.GetState().Status == OverallStatus.UpToDate;
                        }, "engine retry or completion");
                        var remoteNames = (await web.Browser.ListAsync(parent.Id, Ct)).Select(i => i.Name).ToList();
                        var folder = resumed.GetState().Folders.Single();
                        var names = Directory.GetFiles(before).Select(Path.GetFileName);
                        Assert.True(resumed.GetState().Status == OverallStatus.UpToDate && remoteNames.Count == 13 && remoteNames.Contains(fileName), $"Listing failures={Failures()} state={folder.Status} notice={folder.NotSynced} " +
                            $"here={string.Join(",", names)} there={string.Join(",", remoteNames)}");
                    }
                }
                await Drive.WaitUntilAsync(async () => File.Exists(finalPath) &&
                    resumed.GetState().Status == OverallStatus.UpToDate &&
                    (await web.Browser.ListAsync(remote, Ct)).Any(i => i.Id == parent.Id && i.Name == directoryName) &&
                    (await web.Browser.ListAsync(parent.Id, Ct)).Any(i => i.Id == file.Id && i.Name == fileName), "the rename and sync");
                if (move == Move.Local && !noDigest) Assert.Equal(13, (await web.Browser.ListAsync(parent.Id, Ct)).Count);
                Assert.Equal(originalId, TestFolder.IdOf(finalPath));
                if (unreadable) File.SetUnixFileMode(finalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Assert.Equal(expected, File.ReadAllText(finalPath));
                string initial = await DownloadAsync(web, file.Id);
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
                after = await DownloadAsync(web, file.Id);
                versions = Server.Find(file.Id)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
                var baseline = records.TryGet(originalId, out var seen) ? (seen.Verified ? "verified" : "local") : "missing";
                result = $"local={expected} initialDrive={initial} afterChecks={after} versions={versions} status={state.Status}/{card.Status} damaged={state.DamagedFileCount} notice={card.NotSynced} record={baseline}";
            }
            finally
            {
                if (unreadable)
                {
                    foreach (var each in Directory.GetFiles(local, "*", SearchOption.AllDirectories))
                        File.SetUnixFileMode(each, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
        }
        await using var again = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => again.GetState().Status == OverallStatus.UpToDate || again.GetState().DamagedFileCount > 0, "restart");
        var restarted = await DownloadAsync(web, file.Id);
        Assert.True(after == expected && versions == (edit ? 2 : 1) && restarted == expected,
            $"{result} restart={restarted} status={again.GetState().Status} local={File.ReadAllText(finalPath)}");
    }

    private async Task<string> DownloadAsync(IDriveBackend web, string id)
    {
        var copy = Drive.Folder.Combine("copy-" + Guid.NewGuid().ToString("N"));
        await web.Browser.DownloadAsync(id, copy, null, Ct);
        return File.ReadAllText(copy);
    }
}
