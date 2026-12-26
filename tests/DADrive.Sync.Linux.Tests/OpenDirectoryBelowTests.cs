// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

/// <summary>Going down from an open folder that whoever let go of the work closes meanwhile (a folder upload that was stopped).</summary>
public sealed class OpenDirectoryBelowTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void A_folder_closed_on_the_way_down_is_held_until_the_way_is_gone()
    {
        var inner = Path.Combine(_folder.Path, "one", "two");
        Directory.CreateDirectory(inner);
        using var root = Open(_folder.Path);
        using (var opened = LinuxFs.OpenDirectoryBelow(root, ClosedMeanwhile()))
        {
            Assert.Equal(Inode(inner), LinuxFs.StatRaw(opened).Inode);
        }

        // And no longer than that.
        Assert.True(root.IsClosed);

        IEnumerable<string> ClosedMeanwhile()
        {
            root.Dispose();
            Assert.False(root.IsClosed);
            yield return "one";
            yield return "two";
        }
    }

    [Theory]
    [InlineData]
    [InlineData("one")]
    public void A_folder_that_is_closed_is_an_error_not_whatever_has_its_number_by_now(params string[] names)
    {
        Directory.CreateDirectory(Path.Combine(_folder.Path, "one"));
        var root = Open(_folder.Path);
        root.Dispose();
        using var another = Open(_folder.Path);

        Assert.Equal(Libc.EBADF, Assert.Throws<LinuxIoException>(() => LinuxFs.OpenDirectoryBelow(root, names)).Errno);
    }

    private static SafeFd Open(string path) => LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_PATH | Libc.O_DIRECTORY, "open");

    private static ulong Inode(string path)
    {
        using var folder = Open(path);

        return LinuxFs.StatRaw(folder).Inode;
    }
}
