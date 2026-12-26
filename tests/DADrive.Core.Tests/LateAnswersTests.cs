// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Records;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Tests;

/// <summary>What became of a change whose answer was not heard: asked, and only what the Drive says it has is recorded.</summary>
public sealed class LateAnswersTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(5);

    private int _asked;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LateAnswers Late(Func<int, string?> answer, TimeSpan? wait = null) => new(
        (_, _) => Task.FromResult(answer(Interlocked.Increment(ref _asked))),
        wait ?? TimeSpan.FromSeconds(30),
        Soon,
        logger: null,
        Ct);

    private static async Task<bool> WithinAsync(Task task) => await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20), Ct)) == task;

    [Fact]
    public async Task A_version_that_gets_there_a_little_later_is_recorded_once()
    {
        var recorded = new TaskCompletionSource();
        var times = 0;

        // Still the version before it at first; then no answer at all; then it is there.
        Late(n => n switch { 1 => "v1", 2 => throw new HttpRequestException("no network"), _ => "v2" })
            .Ask("file", "v2", () => true, () => { Interlocked.Increment(ref times); recorded.TrySetResult(); });

        Assert.True(await WithinAsync(recorded.Task), "never recorded");
        Assert.Equal((1, 3), (times, _asked));
    }

    [Fact]
    public async Task One_the_Drive_does_not_have_is_not_recorded_and_not_asked_about_for_good()
    {
        var enough = new TaskCompletionSource();
        Late(n =>
        {
            if (n == LateAnswers.AskedTimes)
            {
                enough.TrySetResult();
            }

            return null;
        }).Ask("file", "v2", () => true, () => Assert.Fail("recorded, though it is not there"));

        Assert.True(await WithinAsync(enough.Task), "not asked often enough");

        // The next would come four times as long after the last: well within this.
        await Task.Delay(Soon * 4 * 4 * 4 * 4 * 2, Ct);
        Assert.Equal(LateAnswers.AskedTimes, _asked);
    }

    [Fact]
    public async Task Nothing_is_recorded_once_something_newer_was()
    {
        var wanted = true;
        var answered = new TaskCompletionSource();
        Late(_ =>
        {
            // Recorded by something else while the Drive was being asked.
            Volatile.Write(ref wanted, false);
            answered.TrySetResult();

            return "v2";
        }).Ask("file", "v2", () => Volatile.Read(ref wanted), () => Assert.Fail("recorded over what is newer"));

        Assert.True(await WithinAsync(answered.Task), "never asked");
        await Task.Delay(100, Ct);
        Assert.Equal(1, _asked);
    }

    [Fact]
    public async Task A_short_request_stopped_on_its_way_is_heard_out_for_a_moment_and_no_longer()
    {
        using var stop = new CancellationTokenSource();
        var answer = new TaskCompletionSource<string>();

        // Its answer comes after the stop.
        var heard = Late(_ => null).HearOutAsync(token => answer.Task.WaitAsync(token), stop.Token);
        await stop.CancelAsync();
        Assert.False(heard.IsCompleted);
        answer.SetResult("made");
        Assert.Equal("made", await heard);

        // One that does not come: the stop holds, a moment later, and is said as the caller's own.
        using var again = new CancellationTokenSource();
        var never = Late(_ => null, TimeSpan.FromMilliseconds(50)).HearOutAsync(async token => { await Task.Delay(Timeout.Infinite, token); return 0; }, again.Token);
        await again.CancelAsync();
        Assert.True(await WithinAsync(never), "went on after the stop");
        Assert.Equal(again.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => never)).CancellationToken);

        // Stopped before it began: not begun.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Late(_ => null).HearOutAsync<int>(_ => throw new InvalidOperationException("begun"), again.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)] // Taken: should the upload be cut off right after, its answer is not known above.
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.UnprocessableEntity, true)] // Also the answer for a version taken before.
    [InlineData(HttpStatusCode.GatewayTimeout, true)]
    [InlineData(null, true)] // Cut off.
    public async Task Whether_Proton_may_have_taken_an_uploads_last_request_is_told_from_its_answer(HttpStatusCode? answer, bool perhaps)
    {
        using var client = new HttpClient(new CommitGateHandler(new CommitGate()) { InnerHandler = new Answers(answer) });
        var last = LastRequest.Follow();
        using var other = new HttpRequestMessage(HttpMethod.Get, "https://drive.example/drive/v2/volumes/v/files/link/revisions/revision");
        using (answer is null ? null : await client.SendAsync(other, Ct))
        {
            Assert.Null(last.PerhapsTaken);
        }

        using var request = new HttpRequestMessage(HttpMethod.Put, "https://drive.example/drive/v2/volumes/v/files/link/revisions/revision");
        if (answer is null)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, Ct));
        }
        else
        {
            using var response = await client.SendAsync(request, Ct);
        }

        Assert.Equal(perhaps ? ("link", "revision") : null, last.PerhapsTaken);
    }

    [Fact]
    public async Task What_an_upload_sets_off_beside_itself_is_not_taken_for_it()
    {
        var last = LastRequest.Follow();

        await RecordFileAsync();
        Assert.Null(last.PerhapsTaken);

        LastRequest.Current!.Sending("file", "v1");
        Assert.Equal(("file", "v1"), last.PerhapsTaken);

        // As the upload of a record file begun from inside the user's upload.
        static async Task RecordFileAsync()
        {
            LastRequest.FollowNone();
            await Task.Yield();
            LastRequest.Current?.Sending("record file", "v9");
        }
    }

    /// <summary>
    /// Proton has answered the last request, and the upload is given up before it is finished here (a pause, the file saved
    /// again, at just that moment): it was in no record and in no question.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_upload_given_up_between_the_answer_and_its_end_is_asked_about(bool finished)
    {
        var records = new ChangeRecords(Encryption.DADriveCode.New(), Guid.NewGuid(), "this computer");
        var client = new RecordingFileSystemClient(Uploads.Client(), () => records, Late(_ => "v1"));
        await using (var revision = await client.CreateFileAsync(NodeInfo<string>.File().WithParentId("root").WithName("a.txt"), null, null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream([1, 2, 3]), new FileContentChecksum(), Ct);
            Assert.False(records.Knows(IdKey.Of("file")));
            if (finished)
            {
                await revision.FinishAsync(new FileContentChecksum(), Ct);
                Assert.True(records.Knows(IdKey.Of("file")));
            }
        }

        for (var i = 0; i < 2000 && !records.Knows(IdKey.Of("file")); i++)
        {
            await Task.Delay(5, Ct);
        }

        Assert.True(records.Knows(IdKey.Of("file")));
        Assert.Equal(finished ? 0 : 1, _asked);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3]), records.ExpectedContent(IdKey.Of("file"), IdKey.Of("v1")).Sha256);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_folder_taken_for_one_made_here_is_not_one_that_was_known_before()
    {
        var records = new ChangeRecords(Encryption.DADriveCode.New(), Guid.NewGuid(), "this computer");
        var client = new RecordingFileSystemClient(Uploads.Client(), () => records, late: null);
        records.RecordPresent("old", "root", "Day 1", isFolder: true, null, null);
        records.RecordPresent("in it", "old", "secret.txt", isFolder: false, "v1", null);
        records.RecordRemoved("old");
        var before = records.ChangeCount;

        // The answer to "make Day 1" was not heard, and the server offers the one the user had moved to the trash.
        await client.MadeHereAsync(NodeInfo<string>.Directory().WithId("old").WithParentId("root").WithName("Day 1"), Ct);
        Assert.Equal(before, records.ChangeCount);

        await client.MadeHereAsync(NodeInfo<string>.Directory().WithId("new").WithParentId("root").WithName("Day 1"), Ct);
        Assert.True(records.Knows(IdKey.Of("new")));

        // What the user puts back from the trash is recorded, known or not.
        await client.RestoredAsync(NodeInfo<string>.Directory().WithId("old").WithParentId("root").WithName("Day 1"), Ct);
        Assert.Equal(before + 2, records.ChangeCount);
    }

    /// <summary>A Drive that takes any upload as "file", version "v1", its last request sent and answered.</summary>
    private class Uploads : System.Reflection.DispatchProxy, IDestinationRevision<string>
    {
        public NodeInfo<string> FileInfo => NodeInfo<string>.File();

        public NodeInfo<string> BackupInfo { get; set; } = NodeInfo<string>.Empty();

        public bool ImmediateHydrationRequired => false;

        public bool ChecksumVerificationEnabled => false;

        public bool CanGetContentStream => false;

        public static IFileSystemClient<string> Client() => Create<IFileSystemClient<string>, Uploads>();

        public Stream GetContentStream() => throw new NotSupportedException();

        public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            await source.CopyToAsync(Stream.Null, cancellationToken);
            LastRequest.Current!.Sending("file", "v1");
        }

        public Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) =>
            Task.FromResult(NodeInfo<string>.File().WithId("file").WithRevisionId("v1"));

        public ValueTask DisposeAsync() => default;

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IFileSystemClient<string>.CreateFileAsync) ? Task.FromResult<IDestinationRevision<string>>(this) : throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class Answers(HttpStatusCode? status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            status is { } given ? Task.FromResult(new HttpResponseMessage(given)) : throw new HttpRequestException("cut off");
    }
}
