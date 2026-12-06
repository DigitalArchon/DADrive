// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.Collections.Generic;
using Proton.Drive.Shared.Threading;

namespace DADrive.Sync.EngineTests;

public sealed class ScheduledTraversalTests
{
    [Fact]
    public async Task A_tree_is_opened_read_and_closed_inside_its_database_scheduler()
    {
        var scheduler = new CheckingScheduler();
        var closed = false;
        var traversal = new ScheduledEnumerable<int>(scheduler, OpenTree);
        await foreach (var item in traversal)
        {
            Assert.Equal(1, item);
            break;
        }

        Assert.True(closed);

        IEnumerable<int> OpenTree()
        {
            Assert.True(scheduler.Running);
            return ReadRows();
        }

        IEnumerable<int> ReadRows()
        {
            try
            {
                Assert.True(scheduler.Running);
                yield return 1;
            }
            finally
            {
                Assert.True(scheduler.Running);
                closed = true;
            }
        }
    }

    private sealed class CheckingScheduler : IScheduler
    {
        public bool Running { get; private set; }

        public async Task<T> Schedule<T>(Func<Task<T>> function)
        {
            Running = true;
            try
            {
                return await function();
            }
            finally
            {
                Running = false;
            }
        }

        public ISchedulerTimer CreateTimer() => throw new NotSupportedException();
    }
}
