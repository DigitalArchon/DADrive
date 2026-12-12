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
/// <para>
/// A program whose open went unanswered stays held, and its question stays, until the user answers (or the account
/// is signed out): nobody was there to answer, and the program is as likely to come again (one run every night, say).
/// Were the question to go with the open that waited for it, such a program could never be allowed or blocked, and
/// would be given <see cref="MostPerMinute"/> more files each time it came. A question whose opens were all given up
/// (the program ended, the folder was unmounted) before any of them went unanswered goes with them.
/// </para>
/// </summary>
internal sealed class ProgramBrake(Func<IReadOnlyCollection<string>> allowed, Func<IReadOnlyCollection<string>> blocked, Action changed, TimeProvider? time = null)
{
    public const int MostPerMinute = 20;

    // Never forget an active program just to admit a new one. At capacity refuse unknown
    // programs until space is available in the next minute.
    internal const int MostPrograms = 1024;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private DateTime _nextSweep;

    /// <summary>How long an open waits for the user's answer before it is refused.</summary>
    public static readonly TimeSpan AnswerLimit = TimeSpan.FromMinutes(10);

    /// <summary>What a program the user blocked is told, in the log only (the program is told "permission denied").</summary>
    public const string BlockedText = "blocked";

    public const string UnansweredText = "not answered";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<DateTime>> _recent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (HeldProgram Held, TaskCompletionSource<bool> Answer, int Waiting, bool Unanswered)> _held = new(StringComparer.Ordinal);

    public IReadOnlyList<HeldProgram> Held => Snapshot(MostPrograms);

    public IReadOnlyList<HeldProgram> Snapshot(int limit)
    {
        lock (_lock)
        {
            return _held.Count == 0 ? [] : [.. _held.Values.Select(h => h.Held).OrderBy(h => h.SinceUtc).Take(limit)];
        }
    }

    private static void Expire(Queue<DateTime> times, DateTime now)
    {
        while (times.Count > 0 && now - times.Peek() > Window)
        {
            times.Dequeue();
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
                if (now >= _nextSweep)
                {
                    _nextSweep = now + Window;
                    foreach (var (name, recent) in _recent)
                    {
                        Expire(recent, now);
                        if (recent.Count == 0 && !_held.ContainsKey(name))
                        {
                            _recent.Remove(name);
                        }
                    }
                }

                if (!_recent.TryGetValue(program, out var times))
                {
                    if (_recent.Count >= MostPrograms)
                    {
                        return UnansweredText;
                    }

                    _recent[program] = times = new Queue<DateTime>();
                }

                Expire(times, now);
                if (times.Count > MostPerMinute)
                {
                    // A previous prompt lost its last waiter. Bound the queue on repeated retries.
                    times.Dequeue();
                }

                times.Enqueue(now);
                if (times.Count <= MostPerMinute)
                {
                    return null;
                }

                held = (new HeldProgram(program, folder, times.Count, now), new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously), 1, false);
                _held[program] = held;
                newlyHeld = true;
            }
            else
            {
                _held[program] = held with { Held = held.Held with { Opened = held.Held.Opened + 1 }, Waiting = held.Waiting + 1 };
            }

            answer = held.Answer.Task;
        }

        if (newlyHeld)
        {
            changed();
        }

        var unanswered = false;
        try
        {
            return await answer.WaitAsync(AnswerLimit, _time, cancellationToken).ConfigureAwait(false) ? null : BlockedText;
        }
        catch (TimeoutException)
        {
            unanswered = true;

            return UnansweredText;
        }
        finally
        {
            // A cancellation (including an unmount) can leave nobody to answer: the question goes with its last open.
            // One that went unanswered stays (see the class). Keep the rate history until it expires, and never touch
            // a newer prompt.
            var removed = false;
            lock (_lock)
            {
                if (_held.TryGetValue(program, out var pending) && pending.Answer.Task == answer)
                {
                    pending = pending with { Waiting = pending.Waiting - 1, Unanswered = pending.Unanswered || unanswered };
                    if (pending.Waiting == 0 && !pending.Unanswered)
                    {
                        removed = _held.Remove(program);
                    }
                    else
                    {
                        _held[program] = pending;
                    }
                }
            }

            if (removed)
            {
                changed();
            }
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
