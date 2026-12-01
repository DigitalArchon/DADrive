// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Integrity;

namespace DADrive.Core.Tests;

/// <summary>Records written whole are saved less often as they grow, so that a large tree does not mean a large write every half minute.</summary>
public sealed class RecordSavesTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(49_999, 0)]
    [InlineData(50_000, 30)]
    [InlineData(120_000, 60)]
    [InlineData(600_000, 360)]
    public void The_delay_before_a_save_grows_with_the_record(int entries, int addedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(addedSeconds), RecordSaves.Growth(entries));
    }
}
