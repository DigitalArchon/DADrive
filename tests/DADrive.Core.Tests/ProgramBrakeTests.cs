// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.OnDemand;

namespace DADrive.Core.Tests;

/// <summary>The brake on programs that have many files of folders with files on demand downloaded at once.</summary>
public sealed class ProgramBrakeTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static MountOpen Open(string program, int n = 0) => new($"file {n}", 1234, program);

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
