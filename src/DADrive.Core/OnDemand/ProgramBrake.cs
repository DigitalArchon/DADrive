// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.OnDemand;

/// <summary>A program held by the brake: its opens wait for the user's answer.</summary>
/// <param name="Key">What it is held as: its program file where DA Drive may remember an answer by it, else its name (with its file, where known).</param>
/// <param name="Program">Its name, as the kernel keeps it (15 characters at most).</param>
/// <param name="Executable">Its program file, in full; null where the system does not say.</param>
/// <param name="CanRemember">
/// Whether an answer may be remembered for it, by its program file: not for a program whose file is not known, or
/// runs other programs (an interpreter: see <see cref="ProgramFiles.RunsOthers"/>), whose answer is for that run only.
/// </param>
/// <param name="Folders">Where the user sees the folders it opened files of, the first first.</param>
public sealed record HeldProgram(string Key, string Program, string? Executable, bool CanRemember, IReadOnlyList<string> Folders, int Opened, DateTime SinceUtc);

/// <summary>
/// The brake on programs that open many files of folders with files on demand: a program that has more than
/// <see cref="MostPerMinute"/> files fetched within a minute (an indexer or backup program DA Drive does not know of,
/// most likely, which would download the whole Drive) is held. Its opens wait, as a mass removal waits, until the user
/// answers; unanswered, within <see cref="AnswerLimit"/>, they are refused. Known thumbnailers and indexers never get
/// here: the mount refuses them by itself.
/// <para>
/// The answer is for this run of the program (the processes counted, and what they start, until they end), or, said so,
/// for good: remembered by its program file, in the lists of <c>allowed</c> and <c>blocked</c> programs, which the
/// caller keeps. A program is counted and held by its file, so that two programs of one name are not taken for one; a
/// list's entry without a path is a name, as answers were once kept, and goes for any program of that name.
/// </para>
/// <para>
/// A program whose open went unanswered stays held, and its question stays, until the user answers (or the account
/// is signed out): nobody was there to answer, and the program is as likely to come again (one run every night, say).
/// Were the question to go with the open that waited for it, such a program could never be allowed or blocked, and
/// would be given <see cref="MostPerMinute"/> more files each time it came. A question whose opens were all given up
/// (the program ended, the folder was unmounted) before any of them went unanswered goes with them.
/// </para>
/// </summary>
/// <param name="facts">What the system says of a process (tests: a stand-in); <see cref="ProgramFiles.Of"/> by default.</param>
internal sealed class ProgramBrake(
    Func<IReadOnlyCollection<string>> allowed,
    Func<IReadOnlyCollection<string>> blocked,
    Action changed,
    TimeProvider? time = null,
    Func<int, ProcessFacts?>? facts = null)
{
    public const int MostPerMinute = 20;

    // Never forget an active program just to admit a new one. At capacity refuse unknown
    // programs until space is available in the next minute.
    internal const int MostPrograms = 1024;

    /// <summary>The most runs of programs answered for this run only that are kept (each until it ends).</summary>
    internal const int MostRuns = 1024;

    /// <summary>How far up the processes that started a process the answers for one run are looked for.</summary>
    internal const int StartedFromAtMost = 16;

    /// <summary>The most folders a held program is said to have opened files of.</summary>
    internal const int MostFolders = 10;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private DateTime _nextSweep;

    /// <summary>How long an open waits for the user's answer before it is refused.</summary>
    public static readonly TimeSpan AnswerLimit = TimeSpan.FromMinutes(10);

    /// <summary>What a program the user blocked is told, in the log only (the program is told "permission denied").</summary>
    public const string BlockedText = "blocked";

    public const string UnansweredText = "not answered";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<int, ProcessFacts?> _facts = facts ?? ProgramFiles.Of;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<(DateTime At, Run? Run, string Folder)>> _recent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Question> _held = new(StringComparer.Ordinal);

    /// <summary>The runs of programs answered for that run only: allowed (true) or blocked. Each goes once it has ended.</summary>
    private readonly Dictionary<Run, bool> _runs = [];

    /// <summary>A process: its number, and when it started (a number is used again).</summary>
    private readonly record struct Run(int Process, ulong StartTime);

    private sealed record Question(HeldProgram Held, TaskCompletionSource<bool> Answer, int Waiting, bool Unanswered, HashSet<Run> Runs);

    public IReadOnlyList<HeldProgram> Held => Snapshot(MostPrograms);

    public IReadOnlyList<HeldProgram> Snapshot(int limit)
    {
        lock (_lock)
        {
            return _held.Count == 0 ? [] : [.. _held.Values.Select(h => h.Held).OrderBy(h => h.SinceUtc).Take(limit)];
        }
    }

    /// <summary>
    /// The program held by that key; failing that, the one held of that name, if only one is (an app of an earlier
    /// version answers by the name). Null if none is.
    /// </summary>
    public HeldProgram? Find(string key)
    {
        lock (_lock)
        {
            if (_held.TryGetValue(key, out var held))
            {
                return held.Held;
            }

            var named = _held.Values.Where(h => h.Held.Program == key).Take(2).ToList();

            return named.Count == 1 ? named[0].Held : null;
        }
    }

    private static void Expire(Queue<(DateTime At, Run? Run, string Folder)> times, DateTime now)
    {
        while (times.Count > 0 && now - times.Peek().At > Window)
        {
            times.Dequeue();
        }
    }

    /// <summary>Whether a program may have a file fetched: null if so, else why not. Waits while the program is held.</summary>
    public async Task<string?> RefuseAsync(MountOpen open, string folder, CancellationToken cancellationToken)
    {
        var process = _facts(open.ProcessId);
        var executable = process?.Executable;
        var canRemember = executable is not null && !ProgramFiles.RunsOthers(executable);

        // A list's entry with a path is a program file; one without, a name (see the class).
        bool Listed(IReadOnlyCollection<string> list) =>
            list.Contains(open.Program, StringComparer.Ordinal) || (canRemember && list.Contains(executable!, StringComparer.Ordinal));

        if (Listed(blocked()))
        {
            return BlockedText;
        }

        if (Listed(allowed()))
        {
            return null;
        }

        Run? run = process is { } known ? new Run(open.ProcessId, known.StartTime) : null;
        if (AnsweredForRun(run, process) is { } answered)
        {
            return answered ? null : BlockedText;
        }

        var key = canRemember ? executable! : executable is null ? open.Program : $"{open.Program} ({executable})";
        Task<bool> answer;
        var newlyHeld = false;
        lock (_lock)
        {
            if (!_held.TryGetValue(key, out var held))
            {
                var now = _time.GetUtcNow().UtcDateTime;
                if (now >= _nextSweep)
                {
                    _nextSweep = now + Window;
                    Sweep(now);
                }

                if (!_recent.TryGetValue(key, out var times))
                {
                    if (_recent.Count >= MostPrograms)
                    {
                        return UnansweredText;
                    }

                    _recent[key] = times = new Queue<(DateTime, Run?, string)>();
                }

                Expire(times, now);
                if (times.Count > MostPerMinute)
                {
                    // A previous prompt lost its last waiter. Bound the queue on repeated retries.
                    times.Dequeue();
                }

                times.Enqueue((now, run, folder));
                if (times.Count <= MostPerMinute)
                {
                    return null;
                }

                held = new Question(
                    new HeldProgram(key, open.Program, executable, canRemember, [.. times.Select(t => t.Folder).Distinct(StringComparer.Ordinal).Take(MostFolders)], times.Count, now),
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                    1,
                    false,
                    [.. times.Select(t => t.Run).OfType<Run>()]);
                _held[key] = held;
                newlyHeld = true;
            }
            else
            {
                var folders = held.Held.Folders;
                if (!folders.Contains(folder, StringComparer.Ordinal) && folders.Count < MostFolders)
                {
                    folders = [.. folders, folder];
                    newlyHeld = true;
                }

                if (run is { } waiting && held.Runs.Count < MostRuns)
                {
                    held.Runs.Add(waiting);
                }

                _held[key] = held = held with { Held = held.Held with { Opened = held.Held.Opened + 1, Folders = folders }, Waiting = held.Waiting + 1 };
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
                if (_held.TryGetValue(key, out var pending) && pending.Answer.Task == answer)
                {
                    pending = pending with { Waiting = pending.Waiting - 1, Unanswered = pending.Unanswered || unanswered };
                    if (pending.Waiting == 0 && !pending.Unanswered)
                    {
                        removed = _held.Remove(key);
                    }
                    else
                    {
                        _held[key] = pending;
                    }
                }
            }

            if (removed)
            {
                changed();
            }
        }
    }

    /// <summary>
    /// The answer for this run of a program, or for the run that started it (up to <see cref="StartedFromAtMost"/>
    /// back): a program allowed for a run has what it starts allowed with it. Null for none.
    /// </summary>
    private bool? AnsweredForRun(Run? run, ProcessFacts? process)
    {
        lock (_lock)
        {
            if (_runs.Count == 0)
            {
                return null;
            }
        }

        SweepRuns();
        for (var steps = 0; run is { } current && process is { } known && steps <= StartedFromAtMost; steps++)
        {
            lock (_lock)
            {
                if (_runs.TryGetValue(current, out var allow))
                {
                    return allow;
                }
            }

            if (known.Parent <= 1)
            {
                break;
            }

            process = _facts(known.Parent);
            run = process is { } parent ? new Run(known.Parent, parent.StartTime) : null;
        }

        return null;
    }

    private DateTime _nextRunSweep;

    /// <summary>Lets go of the answers for runs that have ended, once a minute (each is looked up, outside the lock).</summary>
    private void SweepRuns()
    {
        List<Run> runs;
        lock (_lock)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            if (now < _nextRunSweep)
            {
                return;
            }

            _nextRunSweep = now + Window;
            runs = [.. _runs.Keys];
        }

        var ended = runs.Where(run => _facts(run.Process) is not { } facts || facts.StartTime != run.StartTime).ToList();
        lock (_lock)
        {
            foreach (var run in ended)
            {
                _runs.Remove(run);
            }
        }
    }

    /// <summary>Lets go of old counts. Under <see cref="_lock"/>.</summary>
    private void Sweep(DateTime now)
    {
        foreach (var (name, recent) in _recent)
        {
            Expire(recent, now);
            if (recent.Count == 0 && !_held.ContainsKey(name))
            {
                _recent.Remove(name);
            }
        }
    }

    /// <summary>
    /// The user's answer for a program held: its opens go on (allowed) or are refused (blocked). For this run only
    /// (<paramref name="remember"/> false): its processes counted and waiting, and what they start, until they end; else
    /// the caller has put it in its list already.
    /// </summary>
    public bool Answer(string key, bool allow, bool remember)
    {
        TaskCompletionSource<bool>? answer = null;
        lock (_lock)
        {
            if (_held.Remove(key, out var held))
            {
                answer = held.Answer;
                _recent.Remove(key);
                if (!remember)
                {
                    foreach (var run in held.Runs.Where(_ => _runs.Count < MostRuns))
                    {
                        _runs[run] = allow;
                    }
                }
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
