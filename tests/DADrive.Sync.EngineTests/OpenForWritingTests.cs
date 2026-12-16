// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A program that has a file open for writing, when the Drive brings a newer version of it or removes it. On Windows,
/// where Proton's engine comes from, such a file cannot be replaced or removed, and the engine tries again later; on
/// Linux nothing stopped either, and the program went on writing into the version that went to the Trash: what it saved
/// never reached the Drive, and the folder said it was up to date (found comparing other Linux clients, which lose such
/// writes outright). The file now stays as it is until the program closes it (see <see cref="Writers"/>).
/// </summary>
public class OpenForWritingTests : EngineScenario
{
    private const string ProgramsWork = "the program's own work";

    [Fact]
    public async Task A_newer_version_waits_while_a_program_writes_into_the_file_and_both_versions_are_kept()
    {
        // Made on another computer: the program's save is then this computer's first version of the file, which goes up
        // at once (a second within a minute of its first waits out Proton's pace).
        await using var h = await StartAsync(x => x.Drive.PutFile("db.bin", "version one"));
        await h.ConvergeAsync();
        Assert.Equal("version one", await h.ReadLocalAsync("db.bin"));
        var inode = h.InodeOf("db.bin");

        // A program opens the file to write into it in place (a database, a log), and has not written yet.
        using (var program = File.OpenHandle(h.Local("db.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            h.Drive.PutFile("db.bin", "version two, from another computer");
            await h.WaitUntilAsync(() => h.LogLines(Writers.Logged) > 0, "the newer version refused while the file is open");

            Assert.Equal(inode, h.InodeOf("db.bin"));
            Assert.Equal("version one", File.ReadAllText(h.Local("db.bin")));

            // The program writes, as it meant to all along, and closes the file.
            RandomAccess.Write(program, System.Text.Encoding.UTF8.GetBytes(ProgramsWork), 0);
        }

        // Both are kept, here and on the Drive: the program's save as an edit like any other.
        await h.WaitUntilAsync(
            () => h.LocalSnapshot().Values.Any(v => v?.Contains("version two", StringComparison.Ordinal) == true)
                && h.Drive.Snapshot().Values.Any(v => v?.StartsWith(ProgramsWork, StringComparison.Ordinal) == true),
            "both versions kept, before the engine's own wait (a minute) is over",
            timeoutSeconds: 30);
        Assert.Contains(h.LocalSnapshot().Values, v => v?.StartsWith(ProgramsWork, StringComparison.Ordinal) == true);
        Assert.Contains(h.Drive.Snapshot().Values, v => v?.StartsWith("version two", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_file_removed_on_the_drive_stays_while_a_program_writes_into_it_and_what_it_saved_goes_up_again()
    {
        await using var h = await StartAsync(x => x.WriteLocal("log.txt", "first lines"));
        await h.ConvergeAsync();
        Assert.Equal("first lines", await h.ReadLocalAsync("log.txt"));

        // Removed on the Drive while this computer was not syncing, so that the engine meets the removal at once on its
        // start, rather than at its own pace for removals reported while it runs (a minute).
        await h.StopAgentAsync();
        h.Drive.Trash("log.txt");
        using (var program = File.OpenHandle(h.Local("log.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            await h.StartAgentAsync();
            await h.WaitUntilAsync(() => h.LogLines(Writers.Logged) > 0, "the removal refused while the file is open");

            Assert.True(File.Exists(h.Local("log.txt")));
            RandomAccess.Write(program, System.Text.Encoding.UTF8.GetBytes(ProgramsWork), 0);
        }

        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("log.txt")?.StartsWith(ProgramsWork, StringComparison.Ordinal) == true, "the program's save on the Drive");
        Assert.StartsWith(ProgramsWork, File.ReadAllText(h.Local("log.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_removed_on_the_drive_stays_while_a_program_writes_into_a_file_in_it()
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("project"));
            x.WriteLocal("project/data.db", "rows");
            x.WriteLocal("project/notes.txt", "notes");
        });
        await h.ConvergeAsync();
        Assert.Equal("rows", await h.ReadLocalAsync("project/data.db"));

        await h.StopAgentAsync();
        h.Drive.Trash("project");
        using (var program = File.OpenHandle(h.Local("project", "data.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            await h.StartAgentAsync();
            await h.WaitUntilAsync(() => h.LogLines(Writers.Logged) > 0, "the folder's removal refused while a file in it is open");

            Assert.True(File.Exists(h.Local("project", "data.db")));
            RandomAccess.Write(program, System.Text.Encoding.UTF8.GetBytes(ProgramsWork), 0);
        }

        // Kept, here and on the Drive: the engine takes a file changed in a folder removed on the Drive out of it, to the
        // top of the sync folder, before the folder goes.
        await h.WaitUntilAsync(() => h.Drive.Snapshot().Values.Any(v => v?.StartsWith(ProgramsWork, StringComparison.Ordinal) == true), "the program's save on the Drive");
        Assert.Contains(h.LocalSnapshot().Values, v => v?.StartsWith(ProgramsWork, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Once_the_program_closes_the_file_without_writing_the_drives_change_comes_through()
    {
        await using var h = await StartAsync(x =>
        {
            x.WriteLocal("db.bin", "version one");
            x.WriteLocal("old.txt", "old");
        });
        await h.ConvergeAsync();
        Assert.Equal("version one", await h.ReadLocalAsync("db.bin"));
        Assert.Equal("old", await h.ReadLocalAsync("old.txt"));

        await h.StopAgentAsync();
        h.Drive.PutFile("db.bin", "version two");
        h.Drive.Trash("old.txt");
        using (File.OpenHandle(h.Local("db.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (File.OpenHandle(h.Local("old.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            await h.StartAgentAsync();
            await h.WaitUntilAsync(() => h.LogLines(Writers.Logged) >= 2, "both changes refused while the files are open");
        }

        // Nothing waits for good, nor for the engine's own wait for a failed operation (a minute at first): the close has
        // it tried again at once, and the newer version comes, and the removed file goes to the Trash.
        await h.WaitUntilAsync(() => !File.Exists(h.Local("old.txt")) && File.ReadAllText(h.Local("db.bin")) is var now && (now == "version two" || h.IsOnTheDriveOnly("db.bin")), "the Drive's changes here, before the engine's own wait (a minute) is over", timeoutSeconds: 30);
        Assert.Equal("version two", await h.ReadLocalAsync("db.bin"));
        Assert.Single(h.LocalSnapshot());
        Assert.Equal(["db.bin"], h.Drive.Snapshot().Keys);
    }
}

/// <summary><see cref="OpenForWritingTests"/> in a folder with files on demand, where the mount holds what a program opens.</summary>
public sealed class OpenForWritingOnDemandTests : OpenForWritingTests
{
    protected override bool OnDemand => true;
}
