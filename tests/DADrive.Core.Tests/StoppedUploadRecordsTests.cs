// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An upload stopped just as it ends, with change records on: Proton has taken the file, and the answer never got here.
/// It was in no computer's records then, and held on all of them, this one too, as a file no DA Drive had put there.
/// </summary>
public sealed class StoppedUploadRecordsTests : ChangeRecordsSyncBase
{
    private readonly TaskCompletionSource _letAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IEnumerable<string> Held(DADriveService service) => service.GetState().Records!.HeldChanges.Select(h => $"{h.Name}: {h.Change}");

    private static ActivityStatus StatusOf(DADriveService service, int transfer) => service.GetState().Transfers.Single(t => t.Id == transfer).Status;

    /// <summary>Keeps the answers to the last requests of the user's uploads back: Proton has done what they ask by then.</summary>
    private void HoldLastAnswers() => A.Proton.HoldAnswer = request =>
    {
        if (!EndsAnUpload(request))
        {
            return null;
        }

        _reached.TrySetResult();

        return _letAnswer.Task;
    };

    private async Task StopAtTheEndAsync(DADriveService a, int transfer)
    {
        await _reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        a.CancelTransfer(transfer);
        await A.WaitUntilAsync(() => StatusOf(a, transfer) == ActivityStatus.Cancelled, "the upload stopped");
        await A.WaitUntilAsync(() => !A.Proton.StoppedWhileHeld.IsEmpty, "the last request given up here");
        A.Proton.HoldAnswer = null;
        _letAnswer.TrySetResult();
    }

    private string Source(int files)
    {
        var source = Directory.CreateDirectory(A.Folder.Combine("Trip")).FullName;
        for (var i = 0; i < files; i++)
        {
            File.WriteAllText(Path.Combine(source, $"{i}.txt"), $"text {i}");
        }

        return source;
    }

    [Fact]
    public async Task A_file_whose_upload_was_stopped_as_it_ended_is_recorded_and_reaches_both_computers()
    {
        var (a, localOnA, remote) = await FirstComputerAsync();
        await using var _a = a;
        var (b, localOnB) = await SecondComputerAsync(a, remote);
        await using var _b = b;

        HoldLastAnswers();
        await StopAtTheEndAsync(a, a.StartUpload(Path.Combine(Source(1), "0.txt"), remote));

        await A.WaitUntilAsync(() => File.Exists(Path.Combine(localOnA, "0.txt")), "the file in the sync folder on A");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(localOnB, "0.txt")), "the file in the sync folder on B");
        Assert.Equal("text 0", await File.ReadAllTextAsync(Path.Combine(localOnB, "0.txt"), Ct));
        Assert.Empty(Held(a));
        await A.WaitUntilAsync(() => !Held(b).Any(), "nothing held on B");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");
    }

    [Fact]
    public async Task A_folder_upload_stopped_as_files_ended_leaves_nothing_held_whether_or_not_it_is_resumed()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _a = a;

        HoldLastAnswers();
        var upload = a.StartUploadFolder(Source(5), remote);
        await StopAtTheEndAsync(a, upload);

        // Three go up at once: which of them were at their end is not the same every time.
        var trip = Path.Combine(local, "Trip");
        var folder = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Trip").Id;
        await A.WaitUntilAsync(
            async () => await a.ListDriveAsync(folder, Ct) is { Count: > 0 } up && up.All(i => File.Exists(Path.Combine(trip, i.Name))),
            () => $"what went up in the sync folder; held: {string.Join(", ", Held(a))}");
        Assert.Empty(Held(a));

        var resumed = a.ResumeTransfer(upload);
        await A.WaitUntilAsync(() => StatusOf(a, resumed) == ActivityStatus.Done, "the upload resumed to its end");
        await A.WaitUntilAsync(() => Enumerable.Range(0, 5).All(i => File.Exists(Path.Combine(trip, $"{i}.txt"))), "all of it in the sync folder");
        Assert.Empty(Held(a));
    }

    [Fact]
    public async Task A_new_version_whose_upload_was_stopped_as_it_ended_is_recorded_with_its_content()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _a = a;
        var (b, localOnB) = await SecondComputerAsync(a, remote);
        await using var _b = b;

        // The sync folder's own upload this time, cut off by a pause that did not get the answer in its time.
        HoldLastAnswers();
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "before.txt"), "a later version");
        await _reached.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var folder = a.GetState().Folders.Single().Id;
        await a.SetFolderPausedAsync(folder, true, Ct);
        A.Proton.HoldAnswer = null;
        _letAnswer.TrySetResult();

        await A.WaitUntilAsync(() => File.ReadAllText(Path.Combine(localOnB, "before.txt")) == "a later version", "the version on B");
        Assert.Empty(Held(b));
        await a.SetFolderPausedAsync(folder, false, Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");
        Assert.Empty(Held(a));
        Assert.Equal("a later version", await File.ReadAllTextAsync(Path.Combine(local, "before.txt"), Ct));
    }

    [Fact]
    public async Task A_file_put_there_by_something_else_while_an_upload_is_stopped_is_still_held()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _a = a;

        HoldLastAnswers();
        var upload = a.StartUpload(Path.Combine(Source(1), "0.txt"), remote);
        await _reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using var key = A.Proton.UnlockedAddressKey();
        ServerCrypto.PlantFile(Server, remote, "web.txt", Encoding.UTF8.GetBytes("put there on the web"), key, FakeProton.Email);
        await StopAtTheEndAsync(a, upload);

        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "0.txt")), "the stopped one recorded");
        await A.WaitUntilAsync(() => Held(a).Any(), "the other one held");
        Assert.Equal("web.txt", Assert.Single(a.GetState().Records!.HeldChanges).Name);
        Assert.False(File.Exists(Path.Combine(local, "web.txt")));
    }
}

/// <summary>
/// A folder upload stopped as the Drive makes one of its folders. What it made has no ID until the answer: that is waited
/// for a moment past the stop, and where it did not come the next run finds the folder, and knows it asked for it.
/// </summary>
public sealed class StoppedFolderMakingRecordsTests : ChangeRecordsSyncBase
{
    private readonly TaskCompletionSource _letAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The moment past the stop, for this class: long enough to be answered in, short enough to wait out.</summary>
    private protected override Sync.RecordsTimings Timings => Quick with { AnswerWait = TimeSpan.FromSeconds(1) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_made_as_the_upload_was_stopped_is_recorded(bool answeredInTime)
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var source = Directory.CreateDirectory(A.Folder.Combine("Trip")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "Day 1"));
        await File.WriteAllTextAsync(Path.Combine(source, "Day 1", "notes.txt"), "rain", Ct);

        // The first folder made is the one uploaded; the answer to the next is kept back.
        var made = 0;
        A.Proton.HoldAnswer = request =>
        {
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal) || Interlocked.Increment(ref made) != 2)
            {
                return null;
            }

            _reached.TrySetResult();

            return _letAnswer.Task;
        };
        var upload = a.StartUploadFolder(source, remote);
        await _reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        a.CancelTransfer(upload);
        if (!answeredInTime)
        {
            await A.WaitUntilAsync(() => !A.Proton.StoppedWhileHeld.IsEmpty, "the request given up here");
        }

        _letAnswer.TrySetResult();
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == upload).Status == ActivityStatus.Cancelled, "the upload stopped");
        if (answeredInTime)
        {
            await A.WaitUntilAsync(() => Directory.Exists(Path.Combine(local, "Trip", "Day 1")), "the folder in the sync folder, with no Resume");
        }
        else
        {
            await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges is [{ Name: "Day 1" }], "the folder held: this computer does not know that it made it");
        }

        var resumed = a.ResumeTransfer(upload);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == resumed).Status == ActivityStatus.Done, "the upload resumed to its end");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Trip", "Day 1", "notes.txt")), "all of it in the sync folder");
        Assert.Empty(a.GetState().Records!.HeldChanges);
    }

    /// <summary>
    /// The folder uploaded itself, made by the Drive as the connection was lost: found by Resume, which asks before
    /// anything goes into a folder that is there already, and is recorded once the user has said so. The connection is back
    /// at once here: Proton's code asks again by itself, and is told that the name is taken.
    /// </summary>
    [Fact]
    public async Task The_folder_uploaded_whose_making_was_not_heard_of_is_recorded_once_resumed_into()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var source = Directory.CreateDirectory(A.Folder.Combine("Trip")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "rain", Ct);

        var made = 0;
        A.Proton.HoldAnswer = request =>
            request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal) && Interlocked.Increment(ref made) == 1
                ? Task.FromException(new HttpRequestException("the connection was lost"))
                : null;
        var upload = a.StartUploadFolder(source, remote);
        await EndsAsync(upload, ActivityStatus.Failed);
        A.Proton.HoldAnswer = null;
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges is [{ Name: "Trip" }], "the folder held: this computer does not know that it made it");

        upload = a.ResumeTransfer(upload);
        await EndsAsync(upload, ActivityStatus.Failed);
        Assert.Contains("There is already a folder called \"Trip\"", a.GetState().Transfers.Single(t => t.Id == upload).Error, StringComparison.Ordinal);
        upload = a.ResumeTransfer(upload);
        await EndsAsync(upload, ActivityStatus.Done);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Trip", "notes.txt")), "all of it in the sync folder");
        Assert.Empty(a.GetState().Records!.HeldChanges);

        Task EndsAsync(int id, ActivityStatus how) => A.WaitUntilAsync(
            () => a.GetState().Transfers.Single(t => t.Id == id).Status == how, () => $"the upload {how}: {a.GetState().Transfers.Single(t => t.Id == id)}");
    }
}

/// <summary>
/// DA Drive quitting, or signing out, just as an upload of the Drive page ends. It is not there afterwards to ask what
/// became of it, so it waits for the answer (two seconds at most) before it stops anything.
/// </summary>
public sealed class QuitAsAnUploadEndsRecordsTests : ChangeRecordsSyncBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_upload_that_ends_as_DA_Drive_quits_or_signs_out_is_recorded(bool signOut)
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var first = a;
        var code = a.ShowCode();

        // Nothing but the wait under test may let it through: a sync folder waits for the same as its engine stops.
        await a.SetFolderPausedAsync(a.GetState().Folders.Single().Id, true, Ct);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request =>
        {
            if (!EndsAnUpload(request))
            {
                return null;
            }

            reached.TrySetResult();

            return letAnswer.Task;
        };
        var source = A.Folder.Combine("last.txt");
        await File.WriteAllTextAsync(source, "the last thing uploaded", Ct);
        a.StartUpload(source, remote);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var stopping = signOut ? a.SignOutAsync(Ct) : a.StopAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        A.Proton.HoldAnswer = null;
        letAnswer.TrySetResult();
        await stopping;

        var again = signOut ? a : await A.StartServiceAsync(signIn: false);
        await using var _ = again;
        if (signOut)
        {
            await again.BeginSignInAsync();
            await A.WaitUntilAsync(() => again.GetState().Account.SignInUrl is not null, "the sign-in link");
            A.Proton.SignInInBrowser(again.GetState().Account.SignInUrl!);
            await A.WaitUntilAsync(() => again.GetState().Account.SignedIn, "signed in again");
            await again.EnterCodeAsync(code, Ct);
        }

        await A.WaitUntilAsync(() => again.GetState().Records is { On: true, Busy: false }, "the records on again");
        await again.SetFolderPausedAsync(again.GetState().Folders.Single().Id, false, Ct);
        await A.WaitUntilAsync(
            () => File.Exists(Path.Combine(local, "last.txt")),
            () => $"the file in the sync folder; held: {string.Join(", ", again.GetState().Records!.HeldChanges.Select(h => h.Name))}");
        Assert.Empty(again.GetState().Records!.HeldChanges);
    }
}
