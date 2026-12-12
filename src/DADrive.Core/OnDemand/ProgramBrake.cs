// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.OnDemand;

/// <summary>A program held by the brake: its opens wait for the user's answer.</summary>
/// <param name="Program">Its name, as the kernel keeps it (15 characters at most).</param>
/// <param name="Folder">The folder it opened files of when it was held (where the user sees it).</param>
public sealed record HeldProgram(string Program, string Folder, int Opened, DateTime SinceUtc);

/// <summary>
/// The brake on programs that open many files of folders with files on demand: a program that has more than
/// <see cref="MostPerMinute"/> files fetched within a minute (an indexer or backup program DA Drive does not know of,
/// most likely, which would download the whole Drive) is held. Its opens wait, as a mass removal waits, until the user
/// says to allow it (it is then never held again) or to block it (its opens are refused from then on); unanswered,
/// within <see cref="AnswerLimit"/>, they are refused. Known thumbnailers and indexers never get here: the mount refuses
/// them by itself.
/// </summary>
internal sealed class ProgramBrake(Func<IReadOnlyCollection<string>> allowed, Func<IReadOnlyCollection<string>> blocked, Action changed, TimeProvider? time = null)
{
    public const int MostPerMinute = 20;

    /// <summary>How long an open waits for the user's answer before it is refused.</summary>
    public static readonly TimeSpan AnswerLimit = TimeSpan.FromMinutes(10);

    /// <summary>What a program the user blocked is told, in the log only (the program is told "permission denied").</summary>
    public const string BlockedText = "blocked";

    public const string UnansweredText = "not answered";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<DateTime>> _recent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (HeldProgram Held, TaskCompletionSource<bool> Answer)> _held = new(StringComparer.Ordinal);

    public IReadOnlyList<HeldProgram> Held
    {
        get
        {
            lock (_lock)
            {
                return [.. _held.Values.Select(h => h.Held).OrderBy(h => h.SinceUtc)];
            }
        }
    }

    /// <summary>Whether a program may have a file fetched: null if so, else why not. Waits while the program is held.</summary>
    public async Task<string?> RefuseAsync(MountOpen open, string folder, CancellationToken cancellationToken)
    {
        var program = open.Program;
        if (blocked().Contains(program, StringComparer.Ordinal))
        {
            return BlockedText;
        }

        if (allowed().Contains(program, StringComparer.Ordinal))
        {
            return null;
        }

        Task<bool> answer;
        var newlyHeld = false;
        lock (_lock)
        {
            if (!_held.TryGetValue(program, out var held))
            {
                var now = _time.GetUtcNow().UtcDateTime;
                if (!_recent.TryGetValue(program, out var times))
                {
                    _recent[program] = times = new Queue<DateTime>();
                }

                while (times.Count > 0 && now - times.Peek() > TimeSpan.FromMinutes(1))
                {
                    times.Dequeue();
                }

                times.Enqueue(now);
                if (times.Count <= MostPerMinute)
                {
                    return null;
                }

                held = (new HeldProgram(program, folder, times.Count, now), new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                _held[program] = held;
                newlyHeld = true;
            }
            else
            {
                _held[program] = held with { Held = held.Held with { Opened = held.Held.Opened + 1 } };
            }

            answer = held.Answer.Task;
        }

        if (newlyHeld)
        {
            changed();
        }

        try
        {
            return await answer.WaitAsync(AnswerLimit, _time, cancellationToken).ConfigureAwait(false) ? null : BlockedText;
        }
        catch (TimeoutException)
        {
            return UnansweredText;
        }
    }

    /// <summary>The user's answer for a program held: its opens go on (allowed) or are refused (blocked).</summary>
    public bool Answer(string program, bool allow)
    {
        TaskCompletionSource<bool>? answer = null;
        lock (_lock)
        {
            if (_held.Remove(program, out var held))
            {
                answer = held.Answer;
                _recent.Remove(program);
            }
        }

        answer?.TrySetResult(allow);
        if (answer is not null)
        {
            changed();
        }

        return answer is not null;
    }
}
