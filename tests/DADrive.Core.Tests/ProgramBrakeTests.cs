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

    [Fact]
    public async Task Old_program_names_expire_and_the_limit_never_bypasses_the_brake()
    {
        var clock = new Clock();
        var brake = new ProgramBrake(() => [], () => [], () => { }, clock);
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
        var brake = new ProgramBrake(() => [], () => [], () => { }, new Clock());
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
        Assert.True(brake.Answer("tool", false));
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
        var brake = new ProgramBrake(() => allowed, () => [], () => { }, clock);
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
        Assert.True(brake.Answer("nightly", allow: true));
        Assert.Empty(brake.Held);
    }

    [Fact]
    public async Task A_program_that_opens_many_files_in_a_minute_waits_for_the_users_answer()
    {
        var clock = new Clock();
        var allowed = new List<string>();
        var changes = 0;
        var brake = new ProgramBrake(() => allowed, () => [], () => changes++, clock);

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

        Assert.True(brake.Answer("backup-tool", allow: true));
        Assert.Null(await held.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Empty(brake.Held);
    }

    [Fact]
    public async Task Opens_spread_over_minutes_are_not_held_and_a_blocked_program_is_refused()
    {
        var clock = new Clock();
        var blocked = new List<string>();
        var brake = new ProgramBrake(() => [], () => blocked, () => { }, clock);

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
        var brake = new ProgramBrake(() => [], () => [], () => { }, new Clock());
        for (var i = 0; i < ProgramBrake.MostPerMinute; i++)
        {
            await brake.RefuseAsync(Open("indexer", i), "/d", TestContext.Current.CancellationToken);
        }

        var first = brake.RefuseAsync(Open("indexer", 100), "/d", TestContext.Current.CancellationToken);
        var second = brake.RefuseAsync(Open("indexer", 101), "/d", TestContext.Current.CancellationToken);
        Assert.Equal(22, Assert.Single(brake.Held).Opened);

        brake.Answer("indexer", allow: false);
        Assert.Equal(ProgramBrake.BlockedText, await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(ProgramBrake.BlockedText, await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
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
