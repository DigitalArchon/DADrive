// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Sync.Linux.Tests;

/// <summary>Where a folder lies on its disk, whatever path it is reached by: what tells a bind mount of a folder from a stranger.</summary>
public sealed class DiskPlaceTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly List<string> _mounts = [];

    public void Dispose()
    {
        foreach (var mountPoint in Enumerable.Reverse(_mounts))
        {
            Run("umount", "-l", mountPoint);
        }

        _folder.Dispose();
    }

    private static DiskPlace Place(string path)
    {
        Assert.True(DiskPlace.TryFind(path, out var place), path);

        return place;
    }

    [Fact]
    public void A_folder_lies_in_the_folders_above_it_and_not_beside_or_below()
    {
        var outer = Directory.CreateDirectory(_folder.Combine("outer", "inner")).Parent!.FullName;
        Directory.CreateDirectory(_folder.Combine("outer2"));

        var inner = Place(Path.Combine(outer, "inner"));
        Assert.True(inner.IsSameOrInside(Place(outer)));
        Assert.True(inner.IsSameOrInside(Place(_folder.Path)));
        Assert.True(inner.IsSameOrInside(inner));
        Assert.False(Place(outer).IsSameOrInside(inner));

        // "outer2" begins with "outer" but is beside it.
        Assert.False(Place(_folder.Combine("outer2")).IsSameOrInside(Place(outer)));

        // Reached through a link: the same place.
        Directory.CreateSymbolicLink(_folder.Combine("link"), outer);
        Assert.Equal(Place(outer), Place(_folder.Combine("link")));
        Assert.Equal(Place(Path.Combine(outer, "inner")), Place(_folder.Combine("link", "inner")));

        Assert.False(DiskPlace.TryFind(_folder.Combine("none"), out _));
    }

    [Fact]
    public void A_bind_mount_is_placed_where_the_folder_it_shows_is_and_an_unrelated_one_apart()
    {
        var synced = Directory.CreateDirectory(_folder.Combine("data", "synced", "work", "reports")).Parent!.Parent!.FullName;
        var beside = Directory.CreateDirectory(_folder.Combine("data", "beside")).FullName;
        var work = Directory.CreateDirectory(_folder.Combine("mnt", "work")).FullName;
        var all = Directory.CreateDirectory(_folder.Combine("mnt", "all")).FullName;
        var other = Directory.CreateDirectory(_folder.Combine("mnt", "other")).FullName;
        Assert.SkipUnless(Run("mount", "--bind", Path.Combine(synced, "work"), work), "A bind mount could not be made here: run inside a user namespace (unshare -rm) or as root.");
        _mounts.Add(work);
        Assert.True(Run("mount", "--bind", _folder.Combine("data"), all));
        _mounts.Add(all);
        Assert.True(Run("mount", "--bind", beside, other));
        _mounts.Add(other);

        // A folder from inside the synced one, shown elsewhere, and what is below it: inside the synced one.
        Assert.Equal(Place(Path.Combine(synced, "work")), Place(work));
        Assert.True(Place(work).IsSameOrInside(Place(synced)));
        Assert.True(Place(Path.Combine(work, "reports")).IsSameOrInside(Place(synced)));

        // The folder that holds the synced one, shown elsewhere: the synced one lies in it.
        Assert.True(Place(synced).IsSameOrInside(Place(all)));
        Assert.True(Place(Path.Combine(all, "synced", "work")).IsSameOrInside(Place(synced)));

        // A folder beside it, shown elsewhere: apart, either way.
        Assert.False(Place(other).IsSameOrInside(Place(synced)));
        Assert.False(Place(synced).IsSameOrInside(Place(other)));

        // Its file ID and file system are those of the folder it shows, so neither told it from that folder: the
        // folders above the second place are where it looks, and none of them is the synced one.
        Assert.True(LinuxRootInspector.TryIdentify(work, out var shown));
        Assert.True(LinuxRootInspector.TryIdentify(Path.Combine(synced, "work"), out var real));
        Assert.Equal((real.FolderId, real.FileSystemId), (shown.FolderId, shown.FileSystemId));
    }

    [Theory]
    [InlineData("/", "/home/me/Sync", "/home/me/Sync")]
    [InlineData("/home", "/home/me/Sync", "/@home/me/Sync")]
    [InlineData("/mnt/work", "/mnt/work", "/data/synced/work")]
    [InlineData("/mnt/work", "/mnt/work/reports", "/data/synced/work/reports")]
    [InlineData("/mnt/my disk", "/mnt/my disk/a b", "/a b")]
    public void What_mountinfo_says_of_a_mount_places_a_folder_below_it(string mountPoint, string path, string onDisk)
    {
        const string MountInfo = """
            45 1 0:36 / / rw,relatime shared:1 - ext4 /dev/vda3 rw
            43 45 0:37 /@home /home rw,relatime shared:122 - btrfs /dev/vda4 rw,subvolid=257,subvol=/@home
            50 45 0:36 /data/synced/work /mnt/work rw,relatime shared:1 - ext4 /dev/vda3 rw
            51 45 8:17 / /mnt/my\040disk rw,relatime shared:9 - ext4 /dev/sdb1 rw
            52 45 0:36 /gone//deleted /mnt/gone rw,relatime - ext4 /dev/vda3 rw
            """;
        var id = mountPoint switch { "/" => 45ul, "/home" => 43ul, "/mnt/work" => 50ul, _ => 51ul };

        Assert.True(DiskPlace.TryPlace(MountInfo, id, path, out var place));
        Assert.Equal(onDisk, place.PathOnDisk);
        Assert.False(DiskPlace.TryPlace(MountInfo, 52, "/mnt/gone", out _));
        Assert.False(DiskPlace.TryPlace(MountInfo, 50, "/elsewhere", out _));
        Assert.False(DiskPlace.TryPlace(MountInfo, 99, path, out _));
    }

    private static bool Run(string program, params string[] arguments)
    {
        try
        {
            using var process = Programs.Start(new ProcessStartInfo(program, arguments) { RedirectStandardError = true, RedirectStandardOutput = true });
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill();

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
