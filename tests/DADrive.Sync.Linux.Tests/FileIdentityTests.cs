// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging.Abstractions;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;

namespace DADrive.Sync.Linux.Tests;

public sealed class FileIdentityTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly LinuxFileSystemIdentityProvider _identity = new(NullLogger<LinuxFileSystemIdentityProvider>.Instance);
    private readonly LinuxVolumeInfoProvider _volume = new(NullLogger<LinuxVolumeInfoProvider>.Instance);

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void An_id_stays_with_its_file_through_edits_renames_and_moves()
    {
        var path = _folder.Combine("a.txt");
        File.WriteAllText(path, "x");
        Directory.CreateDirectory(_folder.Combine("sub"));
        Assert.True(_identity.TryGetIdFromPath(path, out var id));
        Assert.True(id > 0);

        File.AppendAllText(path, "more");
        File.Move(path, _folder.Combine("sub", "b.txt"));

        Assert.True(_identity.TryGetIdFromPath(_folder.Combine("sub", "b.txt"), out var after));
        Assert.Equal(id, after);
    }

    [Fact]
    public void An_id_is_never_given_to_a_later_file()
    {
        // On ext4 a new file usually gets the inode number of the one just deleted; the ID must differ anyway.
        var path = _folder.Combine("reused");
        var seen = new HashSet<long>();

        for (var i = 0; i < 500; i++)
        {
            File.WriteAllText(path, "x");
            Assert.True(_identity.TryGetIdFromPath(path, out var id));
            Assert.True(seen.Add(id), $"ID {id} was handed out twice (round {i})");
            File.Delete(path);
        }
    }

    [Fact]
    public void Files_and_folders_have_ids_and_links_and_missing_paths_do_not()
    {
        File.WriteAllText(_folder.Combine("f"), "x");
        File.CreateSymbolicLink(_folder.Combine("link"), _folder.Combine("f"));

        Assert.True(_identity.TryGetIdFromPath(_folder.Path, out var folderId));
        Assert.True(_identity.TryGetIdFromPath(_folder.Combine("f"), out var fileId));
        Assert.NotEqual(folderId, fileId);
        Assert.False(_identity.TryGetIdFromPath(_folder.Combine("link"), out _));
        Assert.False(_identity.TryGetIdFromPath(_folder.Combine("missing"), out _));
    }

    [Fact]
    public void Only_ext4_and_btrfs_are_accepted_for_sync_folders()
    {
        Assert.True(_volume.IsNtfsFileSystem(_folder.Path));
        Assert.Equal(DriveType.Fixed, _volume.GetDriveType(_folder.Path));
        Assert.True(_volume.GetAvailableFreeSpace(_folder.Path) > 0);

        // What the engine checks a download against is what may be written less what every download leaves free.
        var drive = new DriveInfo(_folder.Path);
        Assert.InRange(
            _volume.GetAvailableFreeSpace(_folder.Path)!.Value,
            drive.AvailableFreeSpace - DiskReserve.LeftFree(drive.TotalSize) - (64L * 1024 * 1024),
            drive.AvailableFreeSpace - DiskReserve.LeftFree(drive.TotalSize) + (64L * 1024 * 1024));

        Assert.False(_volume.IsNtfsFileSystem("/proc"));
        Assert.False(_volume.IsNtfsFileSystem("/sys"));
        Assert.False(_volume.IsNtfsFileSystem(_folder.Combine("missing")));
        Assert.Null(_volume.GetAvailableFreeSpace(_folder.Combine("missing")));
    }

    [Theory]
    [InlineData("report.pdf", true)]
    [InlineData(".hidden", true)]
    [InlineData("name with spaces and ünïcödé 日本語", true)]
    [InlineData("back\\slash", true)]
    [InlineData("trailing.", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("/abs", false)]
    [InlineData("a\0b", false)]
    public void Names_are_valid_exactly_when_they_can_be_one_entry_of_a_folder(string name, bool valid)
    {
        Assert.Equal(valid, NameValidator.IsValid(name));
    }

    [Fact]
    public void A_name_with_half_a_character_cannot_be_stored_and_is_refused()
    {
        // Built at run time: a lone surrogate cannot be written into test data.
        Assert.False(NameValidator.IsValid("a" + (char)0xD800 + "b"));
    }

    [Fact]
    public void File_times_convert_both_ways_without_drift()
    {
        var time = new DateTime(2031, 7, 4, 23, 59, 58, DateTimeKind.Utc).AddTicks(1234567);
        var spec = LinuxFs.ToTimespec(time);

        Assert.Equal(time, LinuxFs.ToDateTime(spec.Seconds, (uint)spec.Nanoseconds));
        Assert.Equal(new DateTime(1969, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(5), LinuxFs.ToDateTime(-1, 599));
        Assert.Equal(-1, LinuxFs.ToTimespec(new DateTime(1969, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(5)).Seconds);
    }
}
