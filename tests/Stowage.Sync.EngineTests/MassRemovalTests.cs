// SPDX-License-Identifier: GPL-3.0-or-later

using Stowage.Sync.Safety;

namespace Stowage.Sync.EngineTests;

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
        QuietPeriod = TimeSpan.FromMinutes(2),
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
public sealed class MassRemovalToDriveTests
{
    [Fact]
    public async Task Files_removed_locally_one_by_one_stop_at_the_threshold_until_the_user_says_go()
    {
        await using var h = await EngineHarness.StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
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

        h.Gate.ConfirmMassRemoval(RemovalDirection.ToDrive);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(25, h.Drive.TrashSnapshot().Count);
        Assert.Empty(h.Gate.HeldMassRemovals);
    }

    [Fact]
    public async Task A_large_folder_removed_locally_is_held_even_though_the_removal_was_seen()
    {
        await using var h = await EngineHarness.StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();
        var before = h.Drive.Snapshot();

        Directory.Delete(h.Local("photos"), recursive: true);
        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        Assert.Equal(before, h.Drive.Snapshot());
        Assert.Empty(h.Gate.HeldFolderRemovals);
        Assert.Equal(RemovalDirection.ToDrive, Assert.Single(h.Gate.HeldMassRemovals).Direction);

        h.Gate.ConfirmMassRemoval(RemovalDirection.ToDrive);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(["photos"], h.Drive.TrashSnapshot().Keys);
    }

    [Fact]
    public async Task A_few_removals_go_through_without_asking()
    {
        await using var h = await EngineHarness.StartAsync(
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

/// <summary>Removals the engine makes locally, because things were removed on the Drive.</summary>
public sealed class MassRemovalToLocalTests
{
    [Fact]
    public async Task Files_removed_on_the_drive_stop_at_the_threshold_locally_until_the_user_says_go()
    {
        await using var h = await EngineHarness.StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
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

        h.Gate.ConfirmMassRemoval(RemovalDirection.ToLocal);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(25, Directory.GetFiles(Path.Combine(h.TrashPath, "files")).Length);
    }

    [Fact]
    public async Task A_large_folder_removed_on_the_drive_is_held_locally()
    {
        await using var h = await EngineHarness.StartAsync(x => MassRemoval.Photos(x, 30), MassRemoval.Brake);
        await h.ConvergeAsync();

        h.Drive.Trash("photos");
        await h.WaitUntilAsync(() => h.Gate.HeldMassRemovals.Count > 0, "the brake to engage");
        await h.SettleAsync();

        Assert.Equal(31, h.LocalSnapshot().Count);
        Assert.Equal(RemovalDirection.ToLocal, Assert.Single(h.Gate.HeldMassRemovals).Direction);

        h.Gate.ConfirmMassRemoval(RemovalDirection.ToLocal);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.Equal(30, Directory.GetFiles(Path.Combine(h.TrashPath, "files", "photos")).Length);
    }
}
