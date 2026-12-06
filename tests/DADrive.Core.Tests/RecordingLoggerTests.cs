// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace DADrive.Core.Tests;

public sealed class RecordingLoggerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_scale_logger_keeps_a_tail_and_the_default_logger_keeps_the_whole_history(bool recent)
    {
        var log = new RecordingLogger(keepOnlyRecent: recent);
        var limit = RecordingLogger.RecentLineLimit;
        log.LogWarning("first diagnostic");
        Parallel.For(0, limit * 2, i => log.LogInformation("item {Id}", i));
        log.LogWarning("final diagnostic");

        Assert.Equal(recent ? limit : limit * 2 + 2, log.Lines.Count);
        Assert.Equal(!recent, log.Lines.Any(line => line.EndsWith("first diagnostic", StringComparison.Ordinal)));
        Assert.EndsWith("final diagnostic", log.Lines.Last());
    }
}
