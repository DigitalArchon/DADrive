// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

/// <summary>
/// Counting what a folder holds as sync would take it, for "is it empty" before a folder is added: what sync leaves
/// out does not make a folder hold files, and a folder that cannot be read is never taken for an empty one.
/// </summary>
public sealed class LocalTreeCounterTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose()
    {
        // A folder made unreadable for a test is made readable again (the top first), or it could not be removed.
        const UnixFileMode Open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(_folder.Path, Open);
        foreach (var directory in Directory.EnumerateDirectories(_folder.Path, "*", SearchOption.TopDirectoryOnly))
        {
            File.SetUnixFileMode(directory, Open);
        }

        _folder.Dispose();
    }

    [Fact]
    public void What_sync_leaves_out_does_not_count_as_a_sync_folder_s_files()
    {
        // The desktop Trash at the top, a folder that cannot be read (a fresh disk's lost+found), a temporary file's
        // name, a link: none of them is synced.
        Directory.CreateDirectory(_folder.Combine(".Trash-1000", "files"));
        File.WriteAllText(_folder.Combine(".Trash-1000", "files", "old.txt"), "old");
        var lostFound = Directory.CreateDirectory(_folder.Combine("lost+found")).FullName;
        File.SetUnixFileMode(lostFound, UnixFileMode.None);
        File.WriteAllText(_folder.Combine(".~lock.budget.ods#"), "a lock");
        File.CreateSymbolicLink(_folder.Combine("link"), "/etc/hostname");

        Assert.Equal(0, LocalTreeCounter.Count(_folder.Path, 10, asSyncRoot: true, TestContext.Current.CancellationToken));

        // A hidden file is synced like any other: it counts.
        File.WriteAllText(_folder.Combine(".profile-notes"), "kept");
        Assert.Equal(1, LocalTreeCounter.Count(_folder.Path, 10, asSyncRoot: true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_folder_whose_names_cannot_be_read_is_never_taken_for_an_empty_one()
    {
        File.WriteAllText(_folder.Combine("file.txt"), "content");
        File.SetUnixFileMode(_folder.Path, UnixFileMode.UserExecute);

        Assert.Throws<LinuxIoException>(() => LocalTreeCounter.Count(_folder.Path, 10, asSyncRoot: true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void The_count_inside_a_folder_is_as_it_was_where_the_question_is_not_a_sync_folder_s()
    {
        // The removal brake counts what is inside a removed folder: the Trash's name means nothing below the top.
        Directory.CreateDirectory(_folder.Combine(".Trash-1000"));
        File.WriteAllText(_folder.Combine("a.txt"), "a");

        Assert.Equal(2, LocalTreeCounter.Count(_folder.Path, 10, TestContext.Current.CancellationToken));
    }
}
