// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Records;

/// <summary>
/// The last request of one upload, which makes its file, or its version, the one on the Drive: whether it was sent, and
/// for which file and version. Told by what sends it (<see cref="Backend.ProtonAccount.CommitGateHandler"/>), at the
/// bottom of Proton's code, to who follows the upload at the top of it.
/// </summary>
internal sealed class LastRequest
{
    private static readonly AsyncLocal<LastRequest?> Followed = new();

    private readonly Lock _lock = new();
    private (string Id, string RevisionId)? _sent;
    private int _open;

    /// <summary>Of the upload this flow of work belongs to; null where nobody follows it.</summary>
    public static LastRequest? Current => Followed.Value;

    /// <summary>
    /// The file and version it was sent for, where Proton may have taken it: it was sent, and not every sending of it was
    /// refused. Only of use for an upload that did not end well: one that did has its answer.
    /// </summary>
    public (string Id, string RevisionId)? PerhapsTaken
    {
        get
        {
            lock (_lock)
            {
                return _open > 0 ? _sent : null;
            }
        }
    }

    /// <summary>Follows the upload that the calling method, and what it calls from here on, is about.</summary>
    public static LastRequest Follow() => Followed.Value = new LastRequest();

    /// <summary>
    /// What the calling method does from here on is no part of an upload followed. Work begun from inside one (looking
    /// for changes again as the Drive is back, say) carries on with it, and what that uploads itself would be taken for it.
    /// </summary>
    public static void FollowNone() => Followed.Value = null;

    /// <summary>It is sent now.</summary>
    public void Sending(string id, string revisionId)
    {
        lock (_lock)
        {
            _sent = (id, revisionId);
            _open++;
        }
    }

    /// <summary>Proton refused what was sent last: that sending of it changed nothing.</summary>
    public void Refused()
    {
        lock (_lock)
        {
            _open--;
        }
    }
}

/// <summary>
/// For the change records: what became of a change this computer asked the Drive for, whose answer it did not hear. A
/// change is recorded when the Drive's answer to it is back. One stopped in between (Stop on an upload, a pause, sync
/// paused, a connection lost) was on the Drive and in no record, and so held on every computer, this one too, as a
/// change no DA Drive made (found 26 December 2026).
/// </summary>
/// <remarks>
/// An upload's last request says which file and which version it is for, so the Drive is asked whether it has that very
/// one: at once, and again for a minute and a half, as a request cut off here may still be on its way. While the Drive
/// does not answer it is asked again, for a day at most. What the other requests make has no ID until the answer: that
/// answer is waited for a moment longer than whoever stopped it waits (<see cref="AnswerWait"/>).
/// </remarks>
/// <param name="versionOnDrive">The version a file has on the Drive now, by its ID; null if it has none, or is not there.</param>
/// <param name="answerWait">How long after a stop the answer to a short request is still waited for.</param>
/// <param name="firstAsked">How long after an upload ended without its answer the Drive is first asked.</param>
/// <param name="stopping">DA Drive is stopping.</param>
internal sealed class LateAnswers(Func<string, CancellationToken, Task<string?>> versionOnDrive, TimeSpan answerWait, TimeSpan firstAsked, ILogger? logger, CancellationToken stopping)
{
    /// <summary>After this many answers that it is not there, it is taken as never having been taken.</summary>
    internal const int AskedTimes = 4;

    private static readonly TimeSpan OneAnswer = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestBetween = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan GivenUpAfter = TimeSpan.FromDays(1);

    /// <summary>
    /// Runs a short request that changes the Drive. Stopped, it is given a moment for its answer to come, so that what
    /// the Drive did is known, and recorded. One stopped before it began is not begun.
    /// </summary>
    public async Task<T> HearOutAsync<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var heard = new CancellationTokenSource();
        try
        {
            await using (cancellationToken.Register(() => heard.CancelAfter(answerWait)).ConfigureAwait(false))
            {
                return await request(heard.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Said as the caller's own stop, which it is.
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    /// <summary>Asks the Drive, in the background, whether it has that version of that file, and has it recorded if so.</summary>
    /// <param name="wanted">Whether it is still to be recorded: not once records are off, or something newer of the file is recorded.</param>
    public void Ask(string id, string revisionId, Func<bool> wanted, Action record) => _ = Task.Run(() => AskAsync(id, revisionId, wanted, record), CancellationToken.None);

    private async Task AskAsync(string id, string revisionId, Func<bool> wanted, Action record)
    {
        try
        {
            var began = Environment.TickCount64;
            var wait = firstAsked;
            for (var notThere = 0; notThere < AskedTimes && Environment.TickCount64 - began < GivenUpAfter.TotalMilliseconds;)
            {
                await Task.Delay(wait, stopping).ConfigureAwait(false);
                if (!wanted())
                {
                    return;
                }

                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    limit.CancelAfter(OneAnswer);
                    if (await versionOnDrive(id, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false) == revisionId)
                    {
                        if (wanted())
                        {
                            logger?.LogInformation("Change records: an upload that was stopped as it ended is on the Drive, and is recorded");
                            record();
                        }

                        return;
                    }

                    notThere++;
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    // No answer: nothing is known, and it is asked again.
                    logger?.LogDebug("Change records: what became of a stopped upload could not be asked ({ExceptionType})", ex.GetType().Name);
                }

                wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 4, LongestBetween.Ticks));
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Change records: what became of a stopped upload could not be recorded ({ExceptionType})", ex.GetType().Name);
        }
    }
}
