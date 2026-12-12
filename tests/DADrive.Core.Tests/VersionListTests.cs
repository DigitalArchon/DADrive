// SPDX-License-Identifier: GPL-3.0-or-later
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The Drive page's list of a file's versions says whether it is all of them: one Proton sent with an entry DA Drive
/// cannot read, or without the version the file has now, was shown as all there is.
/// </summary>
public sealed class VersionListTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_list_of_versions_says_whether_it_is_whole()
    {
        await using var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Versions", Ct);
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var first = _drive.Folder.Combine("note.txt");
        await File.WriteAllTextAsync(first, "the first version", Ct);
        await web.Browser.UploadAsync(first, folder, null, Ct);
        var note = (await service.ListDriveAsync(folder, Ct)).Single(i => i.Name == "note.txt");
        var second = _drive.Folder.Combine("second.txt");
        await File.WriteAllTextAsync(second, "the second version", Ct);
        await web.Browser.UploadNewVersionAsync(note.Id, second, null, Ct);
        var file = _drive.Proton.Drive.Find(note.Id)!;

        var whole = await service.ListDriveVersionsAsync(note.Id, Ct);
        Assert.True(whole.Complete);
        Assert.Equal(2, whole.Versions.Count);
        Assert.True(whole.Versions[0].Current);

        // An entry that cannot be read is left out, and the list says it is not whole; the one it can read is shown.
        AnswerVersionsWith(note.Id, $"{{\"ID\":\"{file.ActiveRevisionId}\",\"CreateTime\":1700000000,\"Size\":10,\"State\":1}},{{\"ID\":12345,\"CreateTime\":1600000000,\"Size\":10,\"State\":1}}");
        var unreadable = await service.ListDriveVersionsAsync(note.Id, Ct);
        Assert.False(unreadable.Complete);
        Assert.Equal(file.ActiveRevisionId, Assert.Single(unreadable.Versions).Id);

        // Without the version the file has now (as Proton's signed word for the file gives it): not whole either.
        var older = file.Revisions.Single(r => r.Id != file.ActiveRevisionId);
        AnswerVersionsWith(note.Id, $"{{\"ID\":\"{older.Id}\",\"CreateTime\":1600000000,\"Size\":10,\"State\":1}}");
        var withoutNow = await service.ListDriveVersionsAsync(note.Id, Ct);
        Assert.False(withoutNow.Complete);
        Assert.Equal(older.Id, Assert.Single(withoutNow.Versions).Id);

        _drive.Proton.AnswerWith = null;
        Assert.True((await service.ListDriveVersionsAsync(note.Id, Ct)).Complete);
    }

    private void AnswerVersionsWith(string fileId, string entries) => _drive.Proton.AnswerWith = r =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith($"/files/{fileId}/revisions", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent($"{{\"Code\":1000,\"Revisions\":[{entries}]}}", System.Text.Encoding.UTF8, "application/json") }
            : null;
}
