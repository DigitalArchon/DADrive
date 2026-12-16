// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// The cases where a sync client can lose data: both sides changed, one side removed what the other
/// changed, the local folder vanished, the remote side is failing. The assertion is always the same
/// in spirit: nothing that anyone wrote is gone for good.
/// </summary>
public class ConflictTests : EngineScenario
{
    [Fact]
    public async Task When_both_sides_edit_a_file_both_versions_are_kept()
    {
        await using var h = await StartAsync(x => x.WriteLocal("report.txt", "original"));
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        h.WriteLocal("report.txt", "edited on this computer");
        h.Drive.PutFile("report.txt", "edited on another device");

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        var local = await h.LocalContentAsync();
        Assert.Equal(2, local.Count);
        Assert.Contains("edited on this computer", local.Values);
        Assert.Contains("edited on another device", local.Values);
        Assert.DoesNotContain("edited on this computer", h.Drive.TrashSnapshot().Values);

        // Listed as kept, from what the engine did (review of 16 December, B4): this computer's version, beside the Drive's.
        var kept = local.Single(f => f.Value == "edited on this computer").Key;
        Assert.Contains((kept, KeptCopyWhy.EditConflict), h.KeptCopies);
        Assert.DoesNotContain(h.KeptCopies, k => k.Path == "report.txt");
    }

    /// <summary>
    /// Sync-failure review of 6 December, item 78: the engine cut the names it makes (here a name clash's) at 255
    /// characters, while Linux allows 255 bytes. A long name in a script of three bytes a character gave a name that
    /// could not be used: the clash never resolved, and the Drive's file never came down. (An edit conflict's copy was
    /// shortened already, by the file layer, as the backup it is made as.)
    /// </summary>
    [Fact]
    public async Task A_name_clash_on_a_long_name_of_many_bytes_keeps_both_files()
    {
        var name = string.Concat(Enumerable.Repeat("報告書", 24)) + ".txt";
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name), 212, 230);
        await using var h = await StartAsync();
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        // Made on both sides while this computer was not syncing.
        h.WriteLocal(name, "made on this computer");
        h.Drive.PutFile(name, "made on another device");

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        var local = await h.LocalContentAsync();
        Assert.Equal(2, local.Count);
        Assert.Contains("made on this computer", local.Values);
        Assert.Contains("made on another device", local.Values);
        Assert.All(local.Keys, key => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(key), 1, 255));

        // Listed as kept, from what the engine did (review of 16 December, B4): the one renamed, and only it.
        Assert.Equal([(local.Keys.Single(k => k != name), KeptCopyWhy.NameClash)], h.KeptCopies.Distinct());
    }

    [Fact]
    public async Task A_file_edited_locally_survives_being_removed_on_the_drive()
    {
        await using var h = await StartAsync(x => x.WriteLocal("draft.txt", "original"));
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        h.WriteLocal("draft.txt", "hours of local work");
        h.Drive.Trash("draft.txt");

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Contains("hours of local work", h.LocalSnapshot().Values);
        Assert.Contains("hours of local work", h.Drive.Snapshot().Values);
    }

    [Fact]
    public async Task A_file_edited_on_the_drive_survives_being_removed_locally()
    {
        await using var h = await StartAsync(x => x.WriteLocal("draft.txt", "original"));
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        File.Delete(h.Local("draft.txt"));
        h.Drive.PutFile("draft.txt", "work from another device");

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Contains("work from another device", (await h.LocalContentAsync()).Values);
        Assert.Contains("work from another device", h.Drive.Snapshot().Values);
    }

    [Fact]
    public async Task While_the_drive_refuses_changes_nothing_is_lost_and_sync_catches_up_afterwards()
    {
        await using var h = await StartAsync(x => x.WriteLocal("a.txt", "a"));
        await h.ConvergeAsync();

        h.Drive.FailWritesWith = FileSystemErrorCode.ServerError;
        h.WriteLocal("b.txt", "written while the drive was failing");
        File.Delete(h.Local("a.txt"));
        await h.SettleAsync();

        Assert.Equal(["a.txt"], h.Drive.Snapshot().Keys);
        Assert.Equal(["b.txt"], h.LocalSnapshot().Keys);

        h.Drive.FailWritesWith = null;
        await h.ConvergeAsync(timeoutSeconds: 150);

        Assert.Equal("written while the drive was failing", h.Drive.Snapshot()["b.txt"]);
    }
}

/// <summary><see cref="ConflictTests"/> in a folder with files on demand.</summary>
public sealed class ConflictOnDemandTests : ConflictTests
{
    protected override bool OnDemand => true;
}

/// <summary>
/// What happens when the local sync folder itself is not what it was. A vanished folder must never be
/// read as "the user deleted everything".
/// </summary>
public class MissingFolderTests : EngineScenario
{
    [Fact]
    public async Task Deleting_the_whole_sync_folder_does_not_empty_the_drive()
    {
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();
        var before = h.Drive.Snapshot();

        Directory.Delete(h.LocalRoot, recursive: true);
        await h.SettleAsync();
        await h.SettleAsync();

        Assert.Equal(before, h.Drive.Snapshot());
        Assert.Empty(h.Drive.TrashSnapshot());
    }

    [Fact]
    public async Task Renaming_the_sync_folder_away_does_not_empty_the_drive()
    {
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();
        var before = h.Drive.Snapshot();

        Directory.Move(h.LocalRoot, h.LocalRoot + "-moved");
        Directory.CreateDirectory(h.LocalRoot);
        await h.SettleAsync();
        await h.SettleAsync();

        Assert.Equal(before, h.Drive.Snapshot());
        Assert.Empty(h.Drive.TrashSnapshot());
    }

    [Fact]
    public async Task Starting_with_the_sync_folder_gone_does_not_empty_the_drive()
    {
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();
        await h.StopAgentAsync();
        var before = h.Drive.Snapshot();

        Directory.Delete(h.LocalRoot, recursive: true);

        try
        {
            await h.StartAgentAsync();
            await h.SettleAsync();
            await h.SettleAsync();
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            // Refusing to start is a fine answer too.
        }

        Assert.Equal(before, h.Drive.Snapshot());
        Assert.Empty(h.Drive.TrashSnapshot());
    }

    [Fact]
    public async Task Starting_with_an_empty_folder_in_place_of_the_sync_folder_does_not_empty_the_drive()
    {
        // What an unmounted disk looks like: the path is there, but it is another, empty folder.
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();
        await h.StopAgentAsync();
        var before = h.Drive.Snapshot();

        Directory.Move(h.LocalRoot, h.LocalRoot + "-the-real-one");
        Directory.CreateDirectory(h.LocalRoot);

        try
        {
            await h.StartAgentAsync();
            await h.SettleAsync();
            await h.SettleAsync();
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
        }

        Assert.Equal(before, h.Drive.Snapshot());
        Assert.Empty(h.Drive.TrashSnapshot());
        Assert.Empty(Directory.EnumerateFileSystemEntries(h.LocalRoot));
    }
}

/// <summary><see cref="MissingFolderTests"/> in a folder with files on demand.</summary>
public sealed class MissingFolderOnDemandTests : MissingFolderTests
{
    protected override bool OnDemand => true;
}

/// <summary>A folder, or files, found missing when DA Drive starts, rather than seen being removed.</summary>
public class FolderMissingAtStartupTests : EngineScenario
{
    [Fact]
    public async Task A_folder_found_missing_at_startup_stays_on_the_drive_until_the_user_confirms()
    {
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();
        await h.StopAgentAsync();
        var before = h.Drive.Snapshot();

        // Not seen happening: the app was not running. One small folder is enough to ask.
        Directory.Delete(h.Local("docs"), recursive: true);

        await h.StartAgentAsync();
        await h.SettleAsync();
        await h.SettleAsync();

        Assert.Equal(before, h.Drive.Snapshot());
        Assert.Empty(h.Drive.TrashSnapshot());
        var held = Assert.Single(h.Gate.HeldFolderRemovals);
        Assert.Equal((h.Drive.IdOf("docs"), "docs"), (held.RemoteFolderId, held.Name));

        // The user says: yes, I removed it; remove it from the Drive as well.
        h.Gate.ConfirmRemoval(held.RemoteFolderId);
        await h.ConvergeAsync(timeoutSeconds: 180);

        Assert.DoesNotContain("docs", h.Drive.Snapshot().Keys);
        Assert.Contains("docs", h.Drive.TrashSnapshot().Keys);
        Assert.Empty(h.Gate.HeldFolderRemovals);
    }

    /// <summary>
    /// Seen on a real account (2026-12-02): a held removal let go ahead after the question had stood for ten minutes
    /// was carried out five minutes later. The engine tries an operation that was refused again less and less often
    /// (up to half an hour apart), and went on waiting after the answer.
    /// </summary>
    [Fact]
    public async Task An_answer_to_a_held_removal_takes_effect_at_once_however_long_the_question_stood()
    {
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();
        await h.StopAgentAsync();
        Directory.Delete(h.Local("docs"), recursive: true);
        await h.StartAgentAsync();

        // The question stands: the engine asks for the removal again and again, and is refused each time.
        await h.WaitUntilAsync(() => h.LogLines("Executing Delete Directory") >= 2, "the removal refused twice", timeoutSeconds: 240);

        // The engine logs a refusal before it notes it and puts the next try off, so the pass it was refused in is let
        // end first: the answer then comes after the note, as a user's does. (Given the moment the line was logged,
        // the answer could come in between: the note was then made after the delays were forgotten, the next try was
        // ten seconds off and the pass after it a minute, and this failed on one loaded machine in five.)
        await h.WaitUntilAsync(() => h.Status == Proton.Drive.Sdk.Sync.Shared.SyncActivity.SyncStatus.Idle, "the pass the removal was refused in to end");
        var held = Assert.Single(h.Gate.HeldFolderRemovals);
        Assert.Contains("docs", h.Drive.Snapshot().Keys);

        // The user's answer, as the service passes it on. The second refusal put the next try ten seconds off, and the
        // pass after that one a minute off.
        h.Gate.ConfirmRemoval(held.RemoteFolderId);
        h.SyncNow();
        await h.WaitUntilAsync(() => !h.Drive.Snapshot().ContainsKey("docs"), "removed from the Drive after the answer", timeoutSeconds: 12);
        Assert.Contains("docs", h.Drive.TrashSnapshot().Keys);
    }

    [Fact]
    public async Task Files_found_missing_at_startup_are_removed_from_the_drive_into_its_trash()
    {
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        File.Delete(h.Local("top.txt"));
        File.Delete(h.Local("docs", "doc0.txt"));

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Equal(["doc0.txt", "top.txt"], h.Drive.TrashSnapshot().Keys);
        Assert.Empty(h.Gate.HeldFolderRemovals);
    }
}

/// <summary><see cref="FolderMissingAtStartupTests"/> in a folder with files on demand.</summary>
public sealed class FolderMissingAtStartupOnDemandTests : FolderMissingAtStartupTests
{
    protected override bool OnDemand => true;
}

/// <summary>A folder seen being removed while DA Drive runs.</summary>
public class FolderRemovalSeenTests : EngineScenario
{
    [Fact]
    public async Task A_folder_removed_while_the_app_is_watching_is_removed_from_the_drive_without_asking()
    {
        await using var h = await StartAsync(MissingFolders.Fill);
        await h.ConvergeAsync();

        Directory.Delete(h.Local("photos"), recursive: true);
        await h.ConvergeAsync();

        Assert.DoesNotContain("photos", h.Drive.Snapshot().Keys);
        Assert.Empty(h.Gate.HeldFolderRemovals);

        // Moving a folder out of the sync folder is the same to the Drive, and equally deliberate.
        Directory.Move(h.Local("docs"), Path.Combine(Path.GetDirectoryName(h.LocalRoot)!, "docs-taken-out"));
        await h.ConvergeAsync();

        Assert.Equal(["top.txt"], h.Drive.Snapshot().Keys);
        Assert.Empty(h.Gate.HeldFolderRemovals);
    }
}

/// <summary><see cref="FolderRemovalSeenTests"/> in a folder with files on demand.</summary>
public sealed class FolderRemovalSeenOnDemandTests : FolderRemovalSeenTests
{
    protected override bool OnDemand => true;
}

/// <summary>A sync folder with something in it to lose.</summary>
internal static class MissingFolders
{
    public static void Fill(EngineHarness x)
    {
        Directory.CreateDirectory(x.Local("photos", "2024"));
        Directory.CreateDirectory(x.Local("docs"));
        for (var i = 0; i < 5; i++)
        {
            x.WriteLocal($"photos/2024/img{i}.jpg", $"image {i}");
            x.WriteLocal($"docs/doc{i}.txt", $"document {i}");
        }

        x.WriteLocal("top.txt", "top");
    }
}
