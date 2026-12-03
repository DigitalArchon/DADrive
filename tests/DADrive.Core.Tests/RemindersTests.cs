// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Tests;

public sealed class RemindersTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Nothing_is_said_for_three_days_then_at_three_days_and_at_each_week()
    {
        static string? Paused(double days) => Reminders.Describe(Now, null, 1, [("Papers", Now.AddDays(-days))]);

        Assert.Null(Paused(0));
        Assert.Null(Paused(2.9));
        Assert.Equal("\"Papers\" has been paused for 3 days: nothing in it is being synced. Resume it on the Folders page.", Paused(3));

        // The same words until a week is up, then once a week: whoever shows each wording once does not nag daily.
        Assert.Equal(Paused(3), Paused(6.9));
        Assert.Contains("for 7 days", Paused(7), StringComparison.Ordinal);
        Assert.Equal(Paused(7), Paused(13.9));
        Assert.Contains("for 14 days", Paused(14), StringComparison.Ordinal);
        Assert.Contains("for 364 days", Paused(366), StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_paused_before_this_was_written_down_and_one_paused_today_say_nothing()
    {
        Assert.Null(Reminders.Describe(Now, null, 2, [("Old", null), ("Today", Now.AddHours(-2))]));
        Assert.Null(Reminders.Describe(Now, null, 2, []));
    }

    [Fact]
    public void Several_paused_folders_are_counted_and_the_longest_named()
    {
        Assert.Equal(
            "2 sync folders have been paused for days (\"Photos\" for 21): nothing in them is being synced. Resume them on the Folders page.",
            Reminders.Describe(Now, null, 3, [("Papers", Now.AddDays(-4)), ("Photos", Now.AddDays(-22)), ("Today", Now)]));
    }

    [Fact]
    public void Signed_out_with_folders_set_up_is_said_and_without_any_is_not()
    {
        Assert.Equal(
            "DA Drive has been signed out for 3 days: the 2 sync folders set up here are not being synced. Sign in to go on.",
            Reminders.Describe(Now, Now.AddDays(-5), 2, [("Papers", Now.AddDays(-30))]));
        Assert.Contains("the sync folder set up here is not", Reminders.Describe(Now, Now.AddDays(-8), 1, []), StringComparison.Ordinal);
        Assert.Null(Reminders.Describe(Now, Now.AddDays(-8), 0, []));
        Assert.Null(Reminders.Describe(Now, Now.AddDays(-1), 2, []));
    }
}
