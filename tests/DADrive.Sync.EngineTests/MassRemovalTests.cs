// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Safety;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// The mass-removal brake, through the real engine. With the threshold at 10, removing more than ten files
/// in a short time must stop at ten, in either direction, until the user lets it go ahead.
/// </summary>
/// <remarks>
/// The engine acts on a removal only after it has looked at the folder again to confirm it, which it does
/// at most once a minute; so each step here can take a minute or so.
/// </remarks>
internal static class MassRemoval
{
    public static readonly RemovalBrakeOptions Brake = new()
    {
        Threshold = 10,
        Window = TimeSpan.FromMinutes(10),
    };

    public static void Photos(EngineHarness x, int count)
    {
        Directory.CreateDirectory(x.Local("photos"));
        for (var i = 0; i < count; i++)
        {
            x.WriteLocal($"photos/img{i:D2}.jpg", $"image {i}");
        }
    }
}

/// <summary>Removals the engine makes on the Drive, because things were removed locally.</summary>
public class MassRemovalToDriveTests : EngineScenario
{
    [Fact]
    public async Task Files_removed_locally_one_by_one_stop_at_the_threshold_until_the_user_says_go()
    {
        await using var h = await StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();

        for (var i = 0; i < 25; i++)
        {
            File.Delete(h.Local("photos", $"img{i:D2}.jpg"));
        }

        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        Assert.Equal(10, h.Drive.TrashSnapshot().Count);
        Assert.Equal(1 + 20, h.Drive.Snapshot().Count);
        var held = Assert.Single(h.Gate.HeldMassRemovals);
        Assert.Equal(RemovalDirection.ToDrive, held.Direction);

        h.ConfirmHeld(RemovalDirection.ToDrive);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(25, h.Drive.TrashSnapshot().Count);
        Assert.Empty(h.Gate.HeldMassRemovals);
    }

    [Fact]
    public async Task A_few_removals_go_through_without_asking()
    {
        await using var h = await StartAsync(
            x =>
            {
                MassRemoval.Photos(x, 5);
                Directory.CreateDirectory(x.Local("small"));
                x.WriteLocal("small/a.txt", "a");
                x.WriteLocal("small/b.txt", "b");
            },
            MassRemoval.Brake);
        await h.ConvergeAsync();

        File.Delete(h.Local("photos", "img00.jpg"));
        File.Delete(h.Local("photos", "img01.jpg"));
        Directory.Delete(h.Local("small"), recursive: true);
        await h.ConvergeAsync();

        Assert.Equal(["img00.jpg", "img01.jpg", "small"], h.Drive.TrashSnapshot().Keys);
        Assert.Empty(h.Gate.HeldMassRemovals);
    }
}

/// <summary><see cref="MassRemovalToDriveTests"/> in a folder with files on demand.</summary>
public sealed class MassRemovalToDriveOnDemandTests : MassRemovalToDriveTests
{
    protected override bool OnDemand => true;
}

/// <summary>A whole folder removed locally: counted by what is in it.</summary>
public class LargeFolderRemovalToDriveTests : EngineScenario
{
    [Fact]
    public async Task A_large_folder_removed_locally_is_held_even_though_the_removal_was_seen()
    {
        await using var h = await StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();
        var before = h.Drive.Snapshot();

        // Move the entire folder out in one operation, as a file manager does when moving it
        // to the Trash. A recursive unlink can report individual files first; the separate
        // file-removal test covers the threshold for that sequence.
        Directory.Move(h.Local("photos"), Path.Combine(Path.GetDirectoryName(h.LocalRoot)!, "removed photos"));
        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        Assert.Equal(before, h.Drive.Snapshot());
        Assert.Empty(h.Gate.HeldFolderRemovals);
        Assert.Equal(RemovalDirection.ToDrive, Assert.Single(h.Gate.HeldMassRemovals).Direction);

        h.ConfirmHeld(RemovalDirection.ToDrive);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(["photos"], h.Drive.TrashSnapshot().Keys);
    }
}

/// <summary><see cref="LargeFolderRemovalToDriveTests"/> in a folder with files on demand.</summary>
public sealed class LargeFolderRemovalToDriveOnDemandTests : LargeFolderRemovalToDriveTests
{
    protected override bool OnDemand => true;
}

/// <summary>A whole folder deleted with rm -r: a class of its own, so that it runs beside the one above (each takes minutes).</summary>
public class RecursiveFolderRemovalToDriveTests : EngineScenario
{
    [Fact]
    public async Task A_large_folder_deleted_with_rm_r_is_stopped_at_the_threshold_in_whatever_order_it_is_seen()
    {
        // Found by the review of rc.10: the test above moved from rm -r to one move, and nothing tested a recursive
        // delete any more, though it is a common way to remove a folder. Its removals may be seen file by file or as
        // the folder: what must hold either way is that no more than the threshold reaches the Drive before the user
        // says so, and that all of it goes once they do.
        await using var h = await StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();

        Directory.Delete(h.Local("photos"), recursive: true);
        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        Assert.DoesNotContain("photos", h.Drive.TrashSnapshot().Keys);
        Assert.InRange(h.Drive.TrashSnapshot().Count, 0, MassRemoval.Brake.Threshold);
        Assert.InRange(h.Drive.Snapshot().Keys.Count(k => k.StartsWith("photos/", StringComparison.Ordinal)), 30 - MassRemoval.Brake.Threshold, 30);
        Assert.Equal(RemovalDirection.ToDrive, Assert.Single(h.Gate.HeldMassRemovals).Direction);

        h.ConfirmHeld(RemovalDirection.ToDrive);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.DoesNotContain(h.Drive.Snapshot().Keys, k => k == "photos" || k.StartsWith("photos/", StringComparison.Ordinal));
    }
}

/// <summary><see cref="RecursiveFolderRemovalToDriveTests"/> in a folder with files on demand.</summary>
public sealed class RecursiveFolderRemovalToDriveOnDemandTests : RecursiveFolderRemovalToDriveTests
{
    protected override bool OnDemand => true;
}

/// <summary>Files given new versions on the Drive, because they were changed locally.</summary>
public class MassReplacementToDriveTests : EngineScenario
{
    [Fact]
    public async Task Files_changed_locally_all_at_once_stop_at_the_threshold_until_the_user_says_go()
    {
        await using var h = await StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();

        // As a program scrambling files would: every file rewritten.
        for (var i = 0; i < 25; i++)
        {
            h.WriteLocal($"photos/img{i:D2}.jpg", $"scrambled {i}");
        }

        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        int NewVersions() => Enumerable.Range(0, 30).Count(i => h.Drive.RevisionCountOf($"photos/img{i:D2}.jpg") > 1);
        Assert.Equal(10, NewVersions());
        var held = Assert.Single(h.Gate.HeldMassRemovals);
        Assert.Equal(RemovalDirection.ToDrive, held.Direction);
        Assert.Equal(held.ItemsHeld, held.Replaced);

        h.ConfirmHeld(RemovalDirection.ToDrive);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(25, NewVersions());
    }
}

/// <summary><see cref="MassReplacementToDriveTests"/> in a folder with files on demand.</summary>
public sealed class MassReplacementToDriveOnDemandTests : MassReplacementToDriveTests
{
    protected override bool OnDemand => true;
}

/// <summary>Removals the engine makes locally, because things were removed on the Drive.</summary>
public class MassRemovalToLocalTests : EngineScenario
{
    [Fact]
    public async Task Files_removed_on_the_drive_stop_at_the_threshold_locally_until_the_user_says_go()
    {
        await using var h = await StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();
        h.Drive.EngineActions.Clear();

        for (var i = 0; i < 25; i++)
        {
            h.Drive.Trash($"photos/img{i:D2}.jpg");
        }

        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        Assert.Equal(10, Directory.GetFiles(Path.Combine(h.TrashPath, "files")).Length);
        Assert.Equal(1 + 20, h.LocalSnapshot().Count);
        Assert.Equal(RemovalDirection.ToLocal, Assert.Single(h.Gate.HeldMassRemovals).Direction);

        // Nothing held locally was sent back up to the Drive in the meantime.
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));

        h.ConfirmHeld(RemovalDirection.ToLocal);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(25, Directory.GetFiles(Path.Combine(h.TrashPath, "files")).Length);
    }
}

/// <summary><see cref="MassRemovalToLocalTests"/> in a folder with files on demand.</summary>
public sealed class MassRemovalToLocalOnDemandTests : MassRemovalToLocalTests
{
    protected override bool OnDemand => true;
}

/// <summary>Files replaced locally, because they were given new versions on the Drive.</summary>
public class MassReplacementToLocalTests : EngineScenario
{
    [Fact]
    public async Task Files_replaced_on_the_drive_stop_at_the_threshold_locally_and_the_old_versions_go_to_the_Trash()
    {
        await using var h = await StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();

        // As a server replaying other versions would, or another device scrambling files: every file given new content.
        for (var i = 0; i < 25; i++)
        {
            h.Drive.PutFile($"photos/img{i:D2}.jpg", $"replaced {i}");
        }

        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        int Replaced() => Enumerable.Range(0, 30).Count(i => File.ReadAllText(h.Local("photos", $"img{i:D2}.jpg")) != $"image {i}");
        Assert.Equal(10, Replaced());
        var held = Assert.Single(h.Gate.HeldMassRemovals);
        Assert.Equal(RemovalDirection.ToLocal, held.Direction);
        Assert.Equal(held.ItemsHeld, held.Replaced);

        // Each version replaced is in the Trash, not gone.
        var trashed = Directory.GetFiles(Path.Combine(h.TrashPath, "files"));
        Assert.Equal(10, trashed.Length);
        Assert.All(trashed, f => Assert.StartsWith("image ", File.ReadAllText(f), StringComparison.Ordinal));

        h.ConfirmHeld(RemovalDirection.ToLocal);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(25, Replaced());
        Assert.Equal(25, Directory.GetFiles(Path.Combine(h.TrashPath, "files")).Length);
    }
}

/// <summary><see cref="MassReplacementToLocalTests"/> in a folder with files on demand.</summary>
public sealed class MassReplacementToLocalOnDemandTests : MassReplacementToLocalTests
{
    protected override bool OnDemand => true;
}

/// <summary>A whole folder removed on the Drive: counted by what is in it.</summary>
public class LargeFolderRemovalToLocalTests : EngineScenario
{
    [Fact]
    public async Task A_large_folder_removed_on_the_drive_is_held_locally()
    {
        await using var h = await StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();

        h.Drive.Trash("photos");
        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        Assert.Equal(31, h.LocalSnapshot().Count);
        Assert.Equal(RemovalDirection.ToLocal, Assert.Single(h.Gate.HeldMassRemovals).Direction);

        h.ConfirmHeld(RemovalDirection.ToLocal);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(30, Directory.GetFiles(Path.Combine(h.TrashPath, "files", "photos")).Length);
    }
}

/// <summary><see cref="LargeFolderRemovalToLocalTests"/> in a folder with files on demand.</summary>
public sealed class LargeFolderRemovalToLocalOnDemandTests : LargeFolderRemovalToLocalTests
{
    protected override bool OnDemand => true;
}
