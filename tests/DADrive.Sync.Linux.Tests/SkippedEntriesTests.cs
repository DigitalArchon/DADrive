// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Sync.Linux.Tests;

public sealed class SkippedEntriesTests
{
    private const string Root = "/sync";

    /// <summary>
    /// What should be synced and is not is told before what is left out on purpose. A folder's rules can exclude
    /// something in each of many folders, and each such folder was kept track of up to the limit, so a folder that
    /// cannot be read, listed after them, went unsaid (review of 16 December).
    /// </summary>
    [Fact]
    public void A_folder_that_cannot_be_read_is_told_after_the_room_has_filled_with_what_rules_exclude()
    {
        var skipped = new SkippedEntries(Root);
        for (var i = 0; i < SkippedEntries.FoldersKept; i++)
        {
            skipped.Listed($"{Root}/ruled{i}", [], 0, excluded: 1);
        }

        skipped.Listed($"{Root}/late", ["locked"], 0);
        skipped.Listed($"{Root}/odd", [], 2);
        skipped.Listed($"{Root}/mounted", [], 0, ["disk"]);
        skipped.Listed($"{Root}/ruled-after", [], 0, excluded: 1);

        Assert.True(skipped.HasUnreadable);
        var said = skipped.Describe();
        Assert.Contains("A folder here cannot be read, so it is not synced: late/locked.", said, StringComparison.Ordinal);
        Assert.Contains("2 names here are not valid text (UTF-8), so they are not synced; one is in odd.", said, StringComparison.Ordinal);
        Assert.Contains("A folder here is another disk or a btrfs subvolume of its own, so it is not synced: mounted/disk.", said, StringComparison.Ordinal);
        Assert.Contains($"Your rules exclude {SkippedEntries.FoldersKept - 3:N0} local items from sync.", said, StringComparison.Ordinal);
    }

    /// <summary>With the room full of what should be synced and is not, nothing of it is forgotten for another such folder.</summary>
    [Fact]
    public void A_full_room_of_folders_that_cannot_be_read_is_kept_as_it_is()
    {
        var skipped = new SkippedEntries(Root);
        for (var i = 0; i < SkippedEntries.FoldersKept; i++)
        {
            skipped.Listed($"{Root}/locked{i:D4}", ["inner"], 0);
        }

        skipped.Listed($"{Root}/later", ["inner"], 0);

        Assert.Contains($"{SkippedEntries.FoldersKept} folders here cannot be read, so they are not synced, locked0000/inner among them.", skipped.Describe(), StringComparison.Ordinal);
    }
}
