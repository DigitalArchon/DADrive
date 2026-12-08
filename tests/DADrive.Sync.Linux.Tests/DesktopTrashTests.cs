// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

/// <summary>Where removed items go when they cannot simply be renamed into a Trash that file managers show.</summary>
public sealed class DesktopTrashTests : IDisposable
{
    private const long BtrfsMagic = 0x9123683E;

    private readonly TestFolder _folder = new();
    private readonly string _shm = Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        _folder.Dispose();
        if (Directory.Exists(_shm))
        {
            Directory.Delete(_shm, recursive: true);
        }
    }

    /// <summary>
    /// The top of a btrfs subvolume made inside another is not a mount, so no file manager shows a Trash there: the
    /// item is copied into the home Trash, whole, and only then removed. Here the home Trash is on another device and
    /// the folder is said not to be a mount, as for such a subvolume.
    /// </summary>
    [Fact]
    public void An_item_whose_own_Trash_no_file_manager_would_show_is_copied_into_the_home_Trash()
    {
        var album = Directory.CreateDirectory(_folder.Combine("album", "inner")).Parent!.FullName;
        File.WriteAllText(Path.Combine(album, "inner", "p.jpg"), "photo");
        File.WriteAllText(Path.Combine(album, "notes.txt"), "notes");
        File.SetUnixFileMode(Path.Combine(album, "notes.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var homeTrash = Path.Combine(_shm, "Trash");
        var trash = new DesktopTrash(homeTrash, _ => false);

        MoveToTrash(trash, album);

        Assert.False(Directory.Exists(album));
        Assert.Equal("photo", File.ReadAllText(Path.Combine(homeTrash, "files", "album", "inner", "p.jpg")));
        Assert.Equal("notes", File.ReadAllText(Path.Combine(homeTrash, "files", "album", "notes.txt")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(Path.Combine(homeTrash, "files", "album", "notes.txt")));
        Assert.Contains($"Path={album}\n", Uri.UnescapeDataString(File.ReadAllText(Path.Combine(homeTrash, "info", "album.trashinfo"))), StringComparison.Ordinal);
    }

    /// <summary>
    /// Found by the public beta review of 7 December: a reflinked file, the new folders' entries and the Trash record were
    /// not written through to the disk before the original was removed, so a power cut could lose both. Everything of the
    /// copy is written through first, whichever way its files were copied (the check is after either).
    /// </summary>
    [Fact]
    public void A_copy_into_the_Trash_is_on_the_disk_before_the_original_is_removed()
    {
        var album = Directory.CreateDirectory(_folder.Combine("album", "inner")).Parent!.FullName;
        File.WriteAllText(Path.Combine(album, "inner", "p.jpg"), "photo");
        File.WriteAllText(Path.Combine(album, "notes.txt"), "notes");
        var homeTrash = Path.Combine(_shm, "Trash");
        var writtenThrough = new List<string>();
        var trash = new DesktopTrash(homeTrash, _ => false)
        {
            WriteThroughFd = fd =>
            {
                writtenThrough.Add(new FileInfo($"/proc/self/fd/{fd}").LinkTarget!);
                return Libc.FSync(fd);
            },
            AfterCopy = () => Assert.True(Directory.Exists(album), "removed before it was written through"),
        };

        MoveToTrash(trash, album);

        Assert.False(Directory.Exists(album));
        var files = Path.Combine(homeTrash, "files");
        Assert.Equal(
            new[]
            {
                Path.Combine(homeTrash, "info", "album.trashinfo"),
                Path.Combine(files, "album", "inner", "p.jpg"),
                Path.Combine(files, "album", "inner"),
                Path.Combine(files, "album", "notes.txt"),
                Path.Combine(files, "album"),
                files,
                Path.Combine(homeTrash, "info"),
                homeTrash,

                // The Trash's own name, and that of the test's folder, made for it.
                _shm,
                Path.GetDirectoryName(_shm)!,
            }.Order(StringComparer.Ordinal),
            writtenThrough.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Second check of the public beta review, 7 December: a home Trash made by this very move has its name in the folder
    /// above it, and so on up for any folder made on the way: those are written through too before the original goes.
    /// </summary>
    [Fact]
    public void A_home_Trash_made_for_the_move_is_on_the_disk_up_to_a_folder_that_was_there()
    {
        var photo = _folder.Combine("photo.jpg");
        File.WriteAllText(photo, "photo");
        var homeTrash = Path.Combine(_shm, "share", "deeper", "Trash");
        var writtenThrough = new List<string>();
        var trash = new DesktopTrash(homeTrash, _ => false)
        {
            WriteThroughFd = fd =>
            {
                writtenThrough.Add(new FileInfo($"/proc/self/fd/{fd}").LinkTarget!);
                return Libc.FSync(fd);
            },
        };

        MoveToTrash(trash, photo);

        Assert.Equal("photo", File.ReadAllText(Path.Combine(homeTrash, "files", "photo.jpg")));
        Assert.Contains(Path.Combine(_shm, "share", "deeper"), writtenThrough);
        Assert.Contains(Path.Combine(_shm, "share"), writtenThrough);
        Assert.Contains(_shm, writtenThrough);
    }

    /// <summary>
    /// Second check of the public beta review, 7 December: written to after it was copied, with its size kept and its
    /// modification time put back, a file looked as copied, and the original with what was written went. Its change
    /// time, which no program can put back, tells.
    /// </summary>
    [Fact]
    public void A_file_written_after_it_was_copied_with_its_size_and_time_kept_stays_where_it_is()
    {
        var file = _folder.Combine("value.txt");
        File.WriteAllText(file, "value A");
        var time = File.GetLastWriteTimeUtc(file);
        var homeTrash = Path.Combine(_shm, "Trash");
        var trash = new DesktopTrash(homeTrash, _ => false)
        {
            AfterCopy = () =>
            {
                File.WriteAllText(file, "value B");
                File.SetLastWriteTimeUtc(file, time);
            },
        };

        Assert.Throws<LinuxIoException>(() => MoveToTrash(trash, file));

        Assert.Equal("value B", File.ReadAllText(file));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(homeTrash, "files")));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(homeTrash, "info")));
    }

    /// <summary>Second check of the public beta review, 7 December: a copy into the Trash lost the file's user attributes.</summary>
    [Fact]
    public void The_users_extended_attributes_go_to_the_Trash_with_a_copied_item()
    {
        var album = Directory.CreateDirectory(_folder.Combine("album")).FullName;
        var file = Path.Combine(album, "notes.txt");
        File.WriteAllText(file, "notes");
        if (!SetAttribute(file, "user.review", "approved") || !SetAttribute(album, "user.colour", "green"))
        {
            Assert.Skip("The test folder's file system keeps no user attributes");
        }

        var homeTrash = Path.Combine(_shm, "Trash");
        MoveToTrash(new DesktopTrash(homeTrash, _ => false), album);

        Assert.False(Directory.Exists(album));
        Assert.Equal("approved", GetAttribute(Path.Combine(homeTrash, "files", "album", "notes.txt"), "user.review"));
        Assert.Equal("green", GetAttribute(Path.Combine(homeTrash, "files", "album"), "user.colour"));
    }

    private static bool SetAttribute(string path, string name, string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);

        return SetXAttr(path, name, bytes, (nuint)bytes.Length, 0) == 0;
    }

    private static string? GetAttribute(string path, string name)
    {
        var buffer = new byte[256];
        var read = GetXAttr(path, name, buffer, (nuint)buffer.Length);

        return read < 0 ? null : System.Text.Encoding.UTF8.GetString(buffer, 0, (int)read);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetXAttr([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, int flags);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetXAttr([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size);

    [Fact]
    public void A_copy_into_the_Trash_that_cannot_be_written_through_is_taken_back_and_the_original_stays()
    {
        var homeTrash = Path.Combine(_shm, "Trash");
        for (var failing = 0; failing < 9; failing++)
        {
            var album = Directory.CreateDirectory(_folder.Combine("album", "inner")).Parent!.FullName;
            File.WriteAllText(Path.Combine(album, "inner", "p.jpg"), "photo");
            File.WriteAllText(Path.Combine(album, "notes.txt"), "notes");
            var calls = 0;
            var trash = new DesktopTrash(homeTrash, _ => false)
            {
                WriteThroughFd = fd =>
                {
                    if (calls++ == failing)
                    {
                        System.Runtime.InteropServices.Marshal.SetLastPInvokeError(Libc.EIO);
                        return -1;
                    }

                    return Libc.FSync(fd);
                },
            };

            var ex = Assert.Throws<LinuxIoException>(() => MoveToTrash(trash, album));

            Assert.Equal(Libc.EIO, ex.Errno);
            Assert.Equal("photo", File.ReadAllText(Path.Combine(album, "inner", "p.jpg")));
            Assert.Equal("notes", File.ReadAllText(Path.Combine(album, "notes.txt")));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(homeTrash, "files")));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(homeTrash, "info")));
            Directory.Delete(album, recursive: true);
        }
    }

    [Fact]
    public void A_folder_that_changes_while_it_is_copied_into_the_Trash_is_left_whole_and_nothing_of_it_is_removed()
    {
        var homeTrash = Path.Combine(_shm, "Trash");
        foreach (var change in new Action<string>[]
        {
            album => File.WriteAllText(Path.Combine(album, "inner", "new.jpg"), "made meanwhile"),
            album => File.AppendAllText(Path.Combine(album, "notes.txt"), ", and more"),
            album => File.Move(Path.Combine(album, "notes.txt"), Path.Combine(album, "renamed.txt")),
            album =>
            {
                // Saved the way editors save: another file under the same name.
                File.WriteAllText(Path.Combine(album, "notes.txt.new"), "notes");
                File.Move(Path.Combine(album, "notes.txt.new"), Path.Combine(album, "notes.txt"), overwrite: true);
            },
        })
        {
            var album = Directory.CreateDirectory(_folder.Combine("album", "inner")).Parent!.FullName;
            File.WriteAllText(Path.Combine(album, "inner", "p.jpg"), "photo");
            File.WriteAllText(Path.Combine(album, "notes.txt"), "notes");
            var before = Directory.GetFileSystemEntries(album, "*", SearchOption.AllDirectories).Length;

            // Something writes into the folder after it was copied and before it is removed: what it wrote is in no copy.
            var trash = new DesktopTrash(homeTrash, _ => false) { AfterCopy = () => change(album) };
            Assert.Throws<LinuxIoException>(() => MoveToTrash(trash, album));

            // Nothing was removed, the change is there, and the Trash holds no half of it.
            Assert.True(File.Exists(Path.Combine(album, "inner", "p.jpg")));
            Assert.True(Directory.GetFileSystemEntries(album, "*", SearchOption.AllDirectories).Length >= before);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(homeTrash, "files")));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(homeTrash, "info")));

            // Left alone, it goes to the Trash whole the next time.
            trash.AfterCopy = null;
            MoveToTrash(trash, album);
            Assert.False(Directory.Exists(album));
            Assert.Equal("photo", File.ReadAllText(Path.Combine(homeTrash, "files", "album", "inner", "p.jpg")));
            Directory.Delete(homeTrash, recursive: true);
        }
    }

    /// <summary>
    /// Copied into the Trash (a btrfs subvolume inside another), under a name something in files/ already has without its
    /// record: that older item stays as it is, and the new one goes in under the next name. The copy's failure removed
    /// whatever was under the name, the only copy left of something trashed before (review of 2026-12-05).
    /// </summary>
    [Fact]
    public void Copied_into_the_Trash_under_a_name_an_older_item_has_without_its_record_the_older_one_stays_whole()
    {
        var homeTrash = Path.Combine(_shm, "Trash");
        var olderFolder = Directory.CreateDirectory(Path.Combine(homeTrash, "files", "album", "older")).FullName;
        File.WriteAllText(Path.Combine(olderFolder, "kept.jpg"), "trashed long ago");
        File.WriteAllText(Path.Combine(homeTrash, "files", "photo"), "an older photo");
        Directory.CreateDirectory(Path.Combine(homeTrash, "info"));
        var trash = new DesktopTrash(homeTrash, _ => false);

        var photo = _folder.Combine("photo");
        File.WriteAllText(photo, "the new photo");
        var album = Directory.CreateDirectory(_folder.Combine("album")).FullName;
        File.WriteAllText(Path.Combine(album, "new.jpg"), "new in the album");
        MoveToTrash(trash, photo);
        MoveToTrash(trash, album);

        Assert.False(File.Exists(photo));
        Assert.False(Directory.Exists(album));
        Assert.Equal("an older photo", File.ReadAllText(Path.Combine(homeTrash, "files", "photo")));
        Assert.Equal("trashed long ago", File.ReadAllText(Path.Combine(olderFolder, "kept.jpg")));
        Assert.Equal(["kept.jpg"], Directory.GetFileSystemEntries(olderFolder).Select(Path.GetFileName));
        Assert.Equal("the new photo", File.ReadAllText(Path.Combine(homeTrash, "files", "photo.2")));
        Assert.Equal("new in the album", File.ReadAllText(Path.Combine(homeTrash, "files", "album.2", "new.jpg")));
        Assert.Equal(["album.2.trashinfo", "photo.2.trashinfo"], Directory.GetFiles(Path.Combine(homeTrash, "info")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_item_in_a_real_btrfs_subvolume_inside_another_goes_to_the_home_Trash()
    {
        using (var root = LinuxFs.OpenDirectory(Libc.AT_FDCWD, _folder.Path))
        {
            if (LinuxFs.GetFileSystemType(root, out _) != BtrfsMagic || !File.Exists("/usr/bin/btrfs"))
            {
                Assert.Skip("Needs a btrfs file system and the btrfs tool");
            }
        }

        var subvolume = _folder.Combine("Photos");
        using (var create = Programs.Start(new ProcessStartInfo("btrfs", ["subvolume", "create", subvolume]) { RedirectStandardOutput = true }))
        {
            Assert.True(create.WaitForExit(10_000));
            Assert.Equal(0, create.ExitCode);
        }

        var file = Path.Combine(subvolume, "beach.jpg");
        File.WriteAllText(file, "photo");
        var homeTrash = _folder.Combine("home", "Trash");

        MoveToTrash(new DesktopTrash(homeTrash), file);

        Assert.False(File.Exists(file));
        Assert.Equal("photo", File.ReadAllText(Path.Combine(homeTrash, "files", "beach.jpg")));
        Assert.False(Directory.Exists(Path.Combine(subvolume, $".Trash-{Libc.GetUid()}")));
    }

    [Fact]
    public void A_name_can_go_to_the_Trash_any_number_of_times()
    {
        // Each old version of a file that changes often goes to the Trash under its name: the names never run out.
        var homeTrash = _folder.Combine("Trash");
        var trash = new DesktopTrash(homeTrash);
        var path = _folder.Combine("report.pdf");
        for (var i = 0; i < 30; i++)
        {
            File.WriteAllText(path, $"version {i}");
            MoveToTrash(trash, path);
        }

        var names = Directory.GetFiles(Path.Combine(homeTrash, "files")).Select(Path.GetFileName).ToList();
        Assert.Equal(30, names.Count);
        Assert.Contains("report.pdf", names);
        Assert.Contains("report.10.pdf", names);
        Assert.Equal(20, names.Count(n => System.Text.RegularExpressions.Regex.IsMatch(n!, @"^report\.[0-9a-f]{8}\.pdf$")));
        Assert.Equal(30, Directory.GetFiles(Path.Combine(homeTrash, "info"), "*.trashinfo").Length);
    }

    [Fact]
    public void A_folder_whose_Trash_can_be_used_checks_out_and_the_check_leaves_nothing_behind()
    {
        var homeTrash = _folder.Combine("Trash");
        var folder = Directory.CreateDirectory(_folder.Combine("Sync here")).FullName;

        Assert.Null(new DesktopTrash(homeTrash).Check(folder));
        Assert.Empty(Directory.GetFiles(Path.Combine(homeTrash, "info")));

        Assert.NotNull(new DesktopTrash(homeTrash).Check(_folder.Combine("not there")));
    }

    private static void MoveToTrash(DesktopTrash trash, string path)
    {
        using var parent = LinuxFs.OpenDirectory(Libc.AT_FDCWD, Path.GetDirectoryName(path)!);
        Assert.True(LinuxFs.TryDescribeAt(parent.Value, Path.GetFileName(path), out var stat));
        trash.MoveToTrash(parent, Path.GetFileName(path), path, stat.Device);
    }

    /// <summary>
    /// Found by the sync-failure review of 6 December: a Trash at the top of a disk that was there already was used
    /// whoever had made it. On a disk others use too, someone else could make ".Trash-1000" first, writable by all, and
    /// get what sync removes. Here /tmp stands for it: another's (root's), and writable by all.
    /// </summary>
    [Fact]
    public void A_Trash_at_the_top_of_a_disk_that_someone_else_made_is_not_used()
    {
        Assert.SkipWhen(Libc.GetUid() == 0, "Run as root, every folder is the user's own.");
        var made = new[] { "/tmp/files", "/tmp/info" }.Where(d => !Directory.Exists(d)).ToList();
        try
        {
            var refused = Assert.Throws<LinuxIoException>(() => DesktopTrash.EnsureTrashLayout(Libc.AT_FDCWD, "/tmp", mustBeOwn: true).Dispose());
            Assert.Equal(Libc.EACCES, refused.Errno);
        }
        finally
        {
            // Had it been taken for a Trash, nothing of the test is left behind there.
            foreach (var folder in made.Where(Directory.Exists))
            {
                Directory.Delete(folder);
            }
        }

        // The user's own is used, as before.
        var own = _folder.Combine(".Trash-" + Libc.GetUid());
        DesktopTrash.EnsureTrashLayout(Libc.AT_FDCWD, own, mustBeOwn: true).Dispose();
        Assert.True(Directory.Exists(Path.Combine(own, "files")));
    }
}
