// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Sync;

namespace DADrive.Core.Tests;

public sealed class AskedTogetherTests
{
    [Fact]
    public async Task What_is_asked_many_times_in_a_moment_is_done_once_and_what_is_asked_after_is_done_again()
    {
        var done = 0;
        AskedTogether? together = null;
        together = new AskedTogether(TimeSpan.FromMilliseconds(200), () => Interlocked.Increment(ref done));
        for (var i = 0; i < 1000; i++)
        {
            together.Ask();
        }

        var first = together.Pending;
        await first.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, done);
        Assert.True(together.Pending.IsCompleted);

        together.Ask();
        together.Ask();
        await together.Pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, done);
    }

    [Fact]
    public async Task What_is_asked_while_it_is_being_done_is_done_again()
    {
        var done = 0;
        AskedTogether? together = null;
        together = new AskedTogether(TimeSpan.FromMilliseconds(20), () =>
        {
            // Asked from within the doing itself (a file closed while the engine is being asked): not lost.
            if (Interlocked.Increment(ref done) == 1)
            {
                together!.Ask();
            }
        });
        together.Ask();
        await together.Pending.WaitAsync(TestContext.Current.CancellationToken);
        await together.Pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, done);
    }
}
