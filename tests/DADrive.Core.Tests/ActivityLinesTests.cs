// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;

namespace DADrive.Core.Tests;

/// <summary>Which of the engine's reports become a line in Recent Activity.</summary>
public sealed class ActivityLinesTests
{
    [Fact]
    public void An_operation_put_off_is_not_a_line_it_has_no_name()
    {
        // What the engine sends when it puts an operation off (a name clash, a dirty node or branch, too many
        // requests): the item's id and the kind of operation, nothing else.
        var putOff = new SyncActivityItem<long>
        {
            Id = 2855,
            Source = SyncActivitySource.OperationExecution,
            ActivityType = SyncActivityType.Create,
            Status = SyncActivityItemStatus.Skipped,
        };

        Assert.True(DADriveService.SaysNothing(putOff));
    }

    [Fact]
    public void A_file_held_back_because_it_changed_moments_ago_is_a_line()
    {
        var heldBack = new SyncActivityItem<long>
        {
            Id = 12,
            Replica = Replica.Remote,
            Source = SyncActivitySource.OperationExecution,
            ActivityType = SyncActivityType.Create,
            Status = SyncActivityItemStatus.Skipped,
            ErrorCode = FileSystemErrorCode.LastWriteTimeTooRecent,
            Name = "notes.txt",
            RelativeParentFolderPath = "Papers",
        };

        Assert.False(DADriveService.SaysNothing(heldBack));
    }

    [Theory]
    [InlineData(SyncActivityItemStatus.InProgress)]
    [InlineData(SyncActivityItemStatus.Succeeded)]
    [InlineData(SyncActivityItemStatus.Failed)]
    [InlineData(SyncActivityItemStatus.Cancelled)]
    public void Any_other_report_of_an_item_is_a_line(SyncActivityItemStatus status)
    {
        var item = new SyncActivityItem<long>
        {
            Id = 7,
            Source = SyncActivitySource.OperationExecution,
            ActivityType = SyncActivityType.Download,
            Status = status,
            Name = "two.txt",
            RelativeParentFolderPath = "src",
        };

        Assert.False(DADriveService.SaysNothing(item));
    }

    [Fact]
    public void A_named_item_skipped_for_another_reason_is_still_a_line()
    {
        // Only a report that names nothing is left out: one that names its item says what happened to it.
        var named = new SyncActivityItem<long>
        {
            Id = 3,
            Source = SyncActivitySource.OperationExecution,
            ActivityType = SyncActivityType.Download,
            Status = SyncActivityItemStatus.Skipped,
            Name = "photo.jpg",
        };

        Assert.False(DADriveService.SaysNothing(named));
    }
}
