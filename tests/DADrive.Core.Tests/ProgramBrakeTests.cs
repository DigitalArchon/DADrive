// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.OnDemand;

namespace DADrive.Core.Tests;

/// <summary>The brake on programs that have many files of folders with files on demand downloaded at once.</summary>
public sealed class ProgramBrakeTests
{
    private sealed class Clock : TimeProvider
    {
        private readonly List<Timer> _timers = [];

        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        /// <summary>How many waits have a limit running: a wait has begun once its timer is made.</summary>
        public int Waiting
        {
            get
            {
                lock (_timers)
                {
                    return _timers.Count(t => !t.Ended);
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(callback, state);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        /// <summary>Every limit that is running runs out, as after <see cref="ProgramBrake.AnswerLimit"/>.</summary>
        public void RunOut()
        {
            Now += ProgramBrake.AnswerLimit + TimeSpan.FromSeconds(1);
            Timer[] due;
            lock (_timers)
            {
                due = [.. _timers.Where(t => !t.Ended)];
                _timers.Clear();
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class Timer(TimerCallback callback, object? state) : ITimer
        {
            public bool Ended { get; private set; }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => !Ended;

            public void Dispose() => Ended = true;

            public ValueTask DisposeAsync()
            {
                Ended = true;

                return ValueTask.CompletedTask;
            }
        }
    }

    private static MountOpen Open(string program, int n = 0) => new($"file {n}", 1234, program);

    /// <summary>The system says nothing of any process (it ended at once): each program is known by its name alone.</summary>
    private static ProcessFacts? NoFacts(int process) => null;

    [Fact]
    public async Task Old_program_names_expire_and_the_limit_never_bypasses_the_brake()
    {
        var clock = new Clock();
        var brake = new ProgramBrake(() => [], () => [], () => { }, clock, NoFacts);
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < ProgramBrake.MostPrograms; i++)
        {
            Assert.Null(await brake.RefuseAsync(Open($"tool{i}"), "/d", ct));
        }

        Assert.Equal(ProgramBrake.UnansweredText, await brake.RefuseAsync(Open("new"), "/d", ct));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Null(await brake.RefuseAsync(Open("new"), "/d", ct));
    }

    [Fact]
    public async Task A_prompt_goes_with_its_last_cancelled_waiter_but_the_rate_limit_stays()
    {
        var brake = new ProgramBrake(() => [], () => [], () => { }, new Clock(), NoFacts);
        using var one = new CancellationTokenSource();
        using var two = new CancellationTokenSource();
        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            Assert.Null(await brake.RefuseAsync(Open("tool"), "/d", one.Token));
        }

        var first = brake.RefuseAsync(Open("tool"), "/d", one.Token);
        var second = brake.RefuseAsync(Open("tool"), "/d", two.Token);
        one.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Single(brake.Held);
        two.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Empty(brake.Held);
        var again = brake.RefuseAsync(Open("tool"), "/d", TestContext.Current.CancellationToken);
        Assert.False(again.IsCompleted);
        Assert.True(brake.Answer("tool", false, remember: true));
        Assert.Equal(ProgramBrake.BlockedText, await again);
    }

    /// <summary>
    /// A program whose open went unanswered stays held, with its question: the user was away, and the program may come
    /// again. (The question went with the open that waited for it: a program run each night could then never be
    /// allowed or blocked, and was given twenty more files every time it came.)
    /// </summary>
    [Fact]
    public async Task A_program_that_went_unanswered_stays_held_until_the_user_answers()
    {
        var clock = new Clock();
        var allowed = new List<string>();
        var brake = new ProgramBrake(() => allowed, () => [], () => { }, clock, NoFacts);
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            Assert.Null(await brake.RefuseAsync(Open("nightly", i), "/d", ct));
        }

        var first = brake.RefuseAsync(Open("nightly", 20), "/d", ct);
        Assert.False(first.IsCompleted);
        Assert.Equal(1, clock.Waiting);
        clock.RunOut();
        Assert.Equal(ProgramBrake.UnansweredText, await first.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Ten minutes on, with its minute long past: still held, and still asked about.
        Assert.Equal("nightly", Assert.Single(brake.Held).Program);
        var next = brake.RefuseAsync(Open("nightly", 21), "/d", ct);
        Assert.False(next.IsCompleted);
        Assert.Equal(1, clock.Waiting);
        clock.RunOut();
        Assert.Equal(ProgramBrake.UnansweredText, await next.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Single(brake.Held);

        // The next day's sweep of old names leaves it, and the user's answer ends it.
        clock.Now += TimeSpan.FromDays(1);
        Assert.Null(await brake.RefuseAsync(Open("other"), "/d", ct));
        Assert.Single(brake.Held);
        Assert.True(brake.Answer("nightly", allow: true, remember: true));
        Assert.Empty(brake.Held);
    }

    [Fact]
    public async Task A_program_that_opens_many_files_in_a_minute_waits_for_the_users_answer()
    {
        var clock = new Clock();
        var allowed = new List<string>();
        var changes = 0;
        var brake = new ProgramBrake(() => allowed, () => [], () => changes++, clock, NoFacts);

        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            Assert.Null(await brake.RefuseAsync(Open("backup-tool", i), "/home/u/Drive", TestContext.Current.CancellationToken));
        }

        // One more within the minute: held, and said.
        var held = brake.RefuseAsync(Open("backup-tool", 99), "/home/u/Drive", TestContext.Current.CancellationToken);
        Assert.False(held.IsCompleted);
        Assert.Equal("backup-tool", Assert.Single(brake.Held).Program);
        Assert.Equal(1, changes);

        // Another program is not held with it.
        Assert.Null(await brake.RefuseAsync(Open("vlc"), "/home/u/Drive", TestContext.Current.CancellationToken));

        Assert.True(brake.Answer("backup-tool", allow: true, remember: true));
        Assert.Null(await held.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Empty(brake.Held);
    }

    [Fact]
    public async Task Opens_spread_over_minutes_are_not_held_and_a_blocked_program_is_refused()
    {
        var clock = new Clock();
        var blocked = new List<string>();
        var brake = new ProgramBrake(() => [], () => blocked, () => { }, clock, NoFacts);

        for (var i = 0; i < 3 * ProgramBrake.MostPerMinute; i++)
        {
            clock.Now += TimeSpan.FromSeconds(4);
            Assert.Null(await brake.RefuseAsync(Open("photos", i), "/home/u/Drive", TestContext.Current.CancellationToken));
        }

        blocked.Add("photos");
        Assert.Equal(ProgramBrake.BlockedText, await brake.RefuseAsync(Open("photos"), "/home/u/Drive", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_program_blocked_while_held_has_its_waiting_opens_refused()
    {
        var brake = new ProgramBrake(() => [], () => [], () => { }, new Clock(), NoFacts);
        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            await brake.RefuseAsync(Open("indexer", i), "/d", TestContext.Current.CancellationToken);
        }

        var first = brake.RefuseAsync(Open("indexer", 100), "/d", TestContext.Current.CancellationToken);
        var second = brake.RefuseAsync(Open("indexer", 101), "/d", TestContext.Current.CancellationToken);
        Assert.Equal(22, Assert.Single(brake.Held).Opened);

        brake.Answer("indexer", allow: false, remember: true);
        Assert.Equal(ProgramBrake.BlockedText, await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(ProgramBrake.BlockedText, await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    /// <summary>A stand-in for the system's word on processes, by number.</summary>
    private sealed class Processes
    {
        public Dictionary<int, ProcessFacts> Running { get; } = [];

        public ProcessFacts? Of(int process) => Running.TryGetValue(process, out var facts) ? facts : null;

        public void Start(int process, string? executable, int parent = 1, ulong started = 0) =>
            Running[process] = new ProcessFacts(executable, started == 0 ? (ulong)process * 10 : started, parent);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MountOpen OpenBy(int process, string program, int n) => new($"file {n}", process, program);

    /// <summary>What an open that does not wait is told: one that waits fails the test (a fake clock never ends a wait).</summary>
    private static string? AtOnce(Task<string?> refusal)
    {
        Assert.True(refusal.IsCompleted, "The open waits for an answer.");

        return refusal.Result;
    }

    /// <summary>As many opens as go through without a question, within the minute.</summary>
    private static void OpenFreely(ProgramBrake brake, int process, string program)
    {
        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(process, program, i), "/d", Ct)));
        }
    }

    /// <summary>
    /// Review of 16 December, B1: a program was known by its name, which the kernel cuts to 15 characters and which
    /// unrelated programs share: allowing one allowed every program of that name, and two of them were counted as one.
    /// A program is known by its program file, and an answer is remembered by it; an entry of a name, as answers were
    /// kept before, still goes for every program of that name.
    /// </summary>
    [Fact]
    public async Task Programs_of_one_name_are_counted_apart_and_an_answer_is_remembered_by_the_program_file()
    {
        var system = new Processes();
        system.Start(100, "/usr/bin/sync-tool");
        system.Start(200, "/home/u/.local/bin/sync-tool");
        var allowed = new List<string>();
        var brake = new ProgramBrake(() => allowed, () => [], () => { }, new Clock(), system.Of);

        // Twenty each within the minute: neither is held, as one program of forty opens would be.
        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(100, "sync-tool", i), "/d", Ct)));
            Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(200, "sync-tool", i), "/d", Ct)));
        }

        Assert.Empty(brake.Held);

        // One allowed by its file: the other of that name is held all the same.
        allowed.Add("/usr/bin/sync-tool");
        Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(100, "sync-tool", 99), "/d", Ct)));
        var other = brake.RefuseAsync(OpenBy(200, "sync-tool", 99), "/d", Ct);
        Assert.False(other.IsCompleted);
        var held = Assert.Single(brake.Held);
        Assert.Equal(("/home/u/.local/bin/sync-tool", "/home/u/.local/bin/sync-tool", true), (held.Key, held.Executable, held.CanRemember));

        // An entry of the name alone, as answers were kept before: for every program of that name.
        allowed.Add("sync-tool");
        Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(200, "sync-tool", 100), "/d", Ct)));
        Assert.True(brake.Answer(held.Key, allow: true, remember: true));
        Assert.Null(await other.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    /// <summary>
    /// Review of 16 December, B1: every answer was for good. "Allow this time" (and "Block this time") is for this run of
    /// the program: the processes counted and waiting, and what they start, until they end. Another run is asked about.
    /// </summary>
    [Fact]
    public async Task An_answer_for_this_time_is_for_that_run_and_what_it_starts_until_it_ends()
    {
        var clock = new Clock();
        var system = new Processes();
        system.Start(100, "/usr/bin/indexer");
        var allowed = new List<string>();
        var brake = new ProgramBrake(() => allowed, () => [], () => { }, clock, system.Of);
        OpenFreely(brake, 100, "indexer");
        var waiting = brake.RefuseAsync(OpenBy(100, "indexer", 20), "/d", Ct);
        Assert.False(waiting.IsCompleted);

        Assert.True(brake.Answer("/usr/bin/indexer", allow: true, remember: false));
        Assert.Null(await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Empty(allowed);

        // That run goes on, and what it starts with it (here, a worker of another program file).
        system.Start(101, "/usr/lib/indexer/worker", parent: 100);
        for (var i = 0; i < 3 * ProgramBrake.MostPerMinute; i++)
        {
            Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(100, "indexer", 100 + i), "/d", Ct)));
            Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(101, "worker", 100 + i), "/d", Ct)));
        }

        Assert.Empty(brake.Held);

        // Another run of it, meanwhile: counted afresh, held, and blocked for that run.
        system.Start(300, "/usr/bin/indexer");
        OpenFreely(brake, 300, "indexer");
        var next = brake.RefuseAsync(OpenBy(300, "indexer", 20), "/d", Ct);
        Assert.False(next.IsCompleted);
        Assert.True(brake.Answer("/usr/bin/indexer", allow: false, remember: false));
        Assert.Equal(ProgramBrake.BlockedText, await next.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(ProgramBrake.BlockedText, AtOnce(brake.RefuseAsync(OpenBy(300, "indexer", 21), "/d", Ct)));
        Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(100, "indexer", 999), "/d", Ct)));

        // The first run ends, and its number goes to a new run: that one is counted afresh.
        system.Running.Remove(101);
        system.Start(100, "/usr/bin/indexer", started: 5000);
        clock.Now += TimeSpan.FromMinutes(2);
        OpenFreely(brake, 100, "indexer");
        var again = brake.RefuseAsync(OpenBy(100, "indexer", 20), "/d", Ct);
        Assert.False(again.IsCompleted);
        Assert.True(brake.Answer("/usr/bin/indexer", allow: true, remember: false));
        Assert.Null(await again.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    /// <summary>
    /// Review of 16 December, B1: an interpreter's program file is the same for every script it runs, so no answer is
    /// remembered by it, nor for a program whose file the system does not say; such a program is held by its name. The
    /// question names every folder the program opened files of, not only the first.
    /// </summary>
    [Fact]
    public async Task A_script_is_answered_for_its_run_only_and_the_question_names_every_folder()
    {
        var system = new Processes();
        system.Start(100, "/usr/bin/python3.12");
        var brake = new ProgramBrake(() => [], () => [], () => { }, new Clock(), system.Of);
        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            Assert.Null(AtOnce(brake.RefuseAsync(OpenBy(100, "duplicity", i), i % 2 == 0 ? "/home/u/Drive" : "/home/u/Work", Ct)));
        }

        var waiting = brake.RefuseAsync(OpenBy(100, "duplicity", 20), "/home/u/Photos", Ct);
        var held = Assert.Single(brake.Held);
        Assert.Equal(("duplicity (/usr/bin/python3.12)", "/usr/bin/python3.12", false), (held.Key, held.Executable, held.CanRemember));
        Assert.Equal(["/home/u/Drive", "/home/u/Work", "/home/u/Photos"], held.Folders);

        // An app of an earlier version answers by the name.
        Assert.Equal(held, brake.Find("duplicity"));
        Assert.True(brake.Answer(held.Key, allow: false, remember: false));
        Assert.Equal(ProgramBrake.BlockedText, await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        // A program whose file is not said: by its name.
        system.Start(200, executable: null);
        OpenFreely(brake, 200, "hidden");
        var unknown = brake.RefuseAsync(OpenBy(200, "hidden", 20), "/d", Ct);
        Assert.Equal(("hidden", null, false), (Assert.Single(brake.Held).Key, brake.Held[0].Executable, brake.Held[0].CanRemember));
        Assert.True(brake.Answer("hidden", allow: true, remember: false));
        Assert.Null(await unknown.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }
}

/// <summary>GNOME's record of a failed thumbnail, named as GNOME names it.</summary>
public sealed class FailedThumbnailsTests
{
    [Fact]
    public void A_files_uri_is_written_as_GLib_writes_it()
    {
        Assert.Equal("file:///home/u/Drive/a%20b%3Bc%C3%A9.jpg", FailedThumbnails.UriOf("/home/u/Drive/a b;cé.jpg"));
        Assert.Equal("file:///home/u/x-y_z~(1)!.png", FailedThumbnails.UriOf("/home/u/x-y_z~(1)!.png"));
    }

    [Fact]
    public void The_record_is_named_by_the_md5_of_the_uri()
    {
        // md5("file:///tmp/a.png"), as md5sum gives it
        Assert.Equal("/c/thumbnails/fail/gnome-thumbnail-factory/a04bfd79b77efaccf5f6adb271b86f1e.png", FailedThumbnails.RecordOf("/tmp/a.png", "/c"));
    }
}

/// <summary>The program file a process runs, as the brake knows a program by it.</summary>
public sealed class ProgramFilesTests
{
    [Theory]
    [InlineData("/usr/bin/restic", "/usr/bin/restic")]
    [InlineData("/usr/bin/restic (deleted)", "/usr/bin/restic")]
    [InlineData("/tmp/.mount_digiKaXk3Lq9/usr/bin/digikam", "/tmp/.mount_*/usr/bin/digikam")]
    [InlineData("relative/restic", null)]
    [InlineData("/usr/bin/odd\nname", null)]
    [InlineData(null, null)]
    public void A_program_file_is_kept_as_the_same_from_run_to_run(string? link, string? kept) => Assert.Equal(kept, ProgramFiles.Kept(link));

    [Theory]
    [InlineData("/usr/bin/python3.12", true)]
    [InlineData("/usr/bin/python3", true)]
    [InlineData("/usr/bin/bash", true)]
    [InlineData("/usr/bin/node", true)]
    [InlineData("/usr/lib/cargo/bin/coreutils", true)]
    [InlineData("/usr/lib/jvm/java-21-openjdk/bin/java", true)]
    [InlineData("/usr/lib/electron33/electron", true)]
    [InlineData("/usr/bin/guile-3.0", true)]
    [InlineData("/usr/bin/restic", false)]
    [InlineData("/usr/bin/ssh", false)]
    [InlineData("/usr/bin/shotwell", false)]
    [InlineData("/usr/bin/rsync", false)]
    [InlineData("/usr/bin/shellcheck", false)]
    public void An_interpreters_file_runs_others(string executable, bool runsOthers) => Assert.Equal(runsOthers, ProgramFiles.RunsOthers(executable));

    [Fact]
    public void The_system_says_which_file_a_process_runs_who_started_it_and_when()
    {
        var self = ProgramFiles.Of(Environment.ProcessId);
        Assert.NotNull(self);
        Assert.Equal(ProgramFiles.Kept(new FileInfo("/proc/self/exe").LinkTarget), self.Value.Executable);
        Assert.NotNull(self.Value.Executable);

        using var child = DADrive.Sync.Linux.Tests.Programs.Start("sleep", ["30"]);
        try
        {
            // The start returns once the child's exec has begun, but the system can show the program that started it
            // a moment longer (a 7.2 kernel: 4 children in 2,000, with nothing else running; a full run on 18 December
            // read it so). DA Drive asks of a program that is asking for a file, so running its own code by then.
            var limit = System.Diagnostics.Stopwatch.StartNew();
            var started = ProgramFiles.Of(child.Id);
            while (started?.Executable?.EndsWith("/sleep", StringComparison.Ordinal) != true && limit.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(10);
                started = ProgramFiles.Of(child.Id);
            }

            Assert.NotNull(started);
            Assert.EndsWith("/sleep", started.Value.Executable);
            Assert.Equal(Environment.ProcessId, started.Value.Parent);
            Assert.True(started.Value.StartTime >= self.Value.StartTime);
            Assert.Equal(started, ProgramFiles.Of(child.Id));
        }
        finally
        {
            child.Kill();
            child.WaitForExit(5000);
        }

        Assert.Null(ProgramFiles.Of(0));
        Assert.Null(ProgramFiles.Of(int.MaxValue));
    }
}
