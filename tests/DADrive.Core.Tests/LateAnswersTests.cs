// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Records;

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

    private sealed class Answers(HttpStatusCode? status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            status is { } given ? Task.FromResult(new HttpResponseMessage(given)) : throw new HttpRequestException("cut off");
    }
}
