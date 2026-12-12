// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Restore;
using DADrive.Sync.Journal;

namespace DADrive.Core.Tests;

/// <summary>What a copy of a sync folder as it was holds, and which version of each file it is given, on made-up histories.</summary>
public sealed class CopyPlannerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTime Now = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    private const string Root = "root";

    private static JournalView View(IEnumerable<JournalNode> nodes, IEnumerable<string>? known = null, IReadOnlyDictionary<string, string>? same = null, Dictionary<string, IReadOnlyList<(string, DateTime)>>? versions = null) =>
        new(Now.AddDays(-1), Now.AddDays(-30), nodes.ToDictionary(n => n.Id), (known ?? [Root]).ToHashSet(), new Dictionary<string, (DateTime, string?)>(), [], same, versions);

    private static JournalNode Folder(string id, string parent, string name) => new(id, parent, name, true, null, null, null);

    private static JournalNode File(string id, string parent, string name, string? revision, long? size = 10) => new(id, parent, name, false, revision, size, Now.AddDays(-2));

    [Fact]
    public void The_working_name_fits_even_when_one_grapheme_fills_the_source_name()
    {
        var name = "a" + new string('\u0301', 127);
        var folder = new Configuration.SyncFolder(1, "/home/test/" + name, 1, Root, name);
        var working = FolderDownload.WorkingName(DADriveService.CopyName(folder, Now));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(working), 1, 255);
        Assert.StartsWith("Sync folder", working, StringComparison.Ordinal);
    }

    [Fact]
    public void The_copy_holds_every_folder_before_what_is_in_it_and_every_file_at_its_version_then()
    {
        var view = View(
            [Folder("d", Root, "Docs"), Folder("e", "d", "Old"), File("a", "e", "a.txt", "ra"), File("b", Root, "b.txt", "rb", 5)],
            known: [Root, "d", "e"]);

        var plan = CopyPlanner.Plan(view, Root, cancellationToken: Ct);

        Assert.Equal(["Docs", "Docs/Old"], plan.Folders);
        Assert.Equal([("Docs/Old/a.txt", "ra"), ("b.txt", "rb")], plan.Files.OrderBy(f => f.Relative, StringComparer.Ordinal).Select(f => (f.Relative, f.RevisionId)));
        Assert.Equal(15, plan.Bytes);
        Assert.Empty(plan.LeftOut);
        Assert.True(plan.Complete);
    }

    [Fact]
    public void What_cannot_be_copied_is_left_out_and_said_and_what_is_DA_Drives_own_is_not_copied_at_all()
    {
        var tooLong = new string('x', 300);
        var view = View(
        [
            File("h", Root, DADrive.Encryption.FolderHeader.FileName, "rh"),
            Folder("r", Root, "DA Drive records"),
            File("rr", "r", "record", "r1"),
            File("n", Root, tooLong, "rn"),
            File("u", Root, "unseen.txt", null),
            File("t1", Root, "twice.txt", "r1"),
            File("t2", Root, "twice.txt", "r2"),
            File("ok", Root, "ok.txt", "rok"),
        ]);

        var plan = CopyPlanner.Plan(view, Root, (id, _, _) => id == "r", Ct);

        Assert.Equal(["ok.txt"], plan.Files.Select(f => f.Relative));
        Assert.Empty(plan.Folders);
        Assert.Equal(["twice.txt", "twice.txt", "unseen.txt", tooLong], plan.LeftOut.Select(l => l.Path).Order(StringComparer.Ordinal));
        Assert.False(plan.Complete);
    }

    /// <summary>
    /// Review of the changes since 1.0.0-beta.3, finding 2: the plan did not say where it is not all there was, and a
    /// copy taken up again took everything it no longer had for gone.
    /// </summary>
    [Fact]
    public void The_plan_says_in_which_folders_what_it_does_not_have_is_not_known_to_have_been_absent()
    {
        // All known, nothing left out: what the plan does not have was not there.
        Assert.Empty(CopyPlanner.Plan(View([Folder("d", Root, "Docs"), File("a", "d", "a.txt", "ra")], known: [Root, "d"]), Root, cancellationToken: Ct).NotWhole);

        // Two items of one name at the top (as when a name becomes doubtful after a first run): the top is not whole.
        var doubtful = CopyPlanner.Plan(View([File("a1", Root, "a.txt", "r1"), File("a2", Root, "a.txt", "r2"), File("b", Root, "b.txt", "rb")]), Root, cancellationToken: Ct);
        Assert.Equal(["b.txt"], doubtful.Files.Select(f => f.Relative));
        Assert.Equal([string.Empty], doubtful.NotWhole);

        // A folder never listed, and one in which something is left out; the top itself is whole.
        var view = View(
            [Folder("d", Root, "Docs"), Folder("l", Root, "Loose"), File("u", "d", "unseen.txt", null), File("ok", Root, "ok.txt", "rok")],
            known: [Root, "d"]);
        Assert.Equal(["Docs", "Loose"], CopyPlanner.Plan(view, Root, cancellationToken: Ct).NotWhole.Order(StringComparer.Ordinal));

        // The folder itself never listed.
        Assert.Equal([string.Empty], CopyPlanner.Plan(View([File("a", Root, "a.txt", "ra")], known: []), Root, cancellationToken: Ct).NotWhole);
    }

    [Fact]
    public void Folders_deeper_than_a_hundred_are_left_out_with_what_is_in_them()
    {
        var nodes = new List<JournalNode>();
        var parent = Root;
        for (var i = 0; i < CopyPlanner.Deepest + 2; i++)
        {
            nodes.Add(Folder($"f{i}", parent, $"level {i}"));
            parent = $"f{i}";
        }

        nodes.Add(File("deep", parent, "deep.txt", "r"));

        var plan = CopyPlanner.Plan(View(nodes, known: [Root, .. nodes.Select(n => n.Id)]), Root, cancellationToken: Ct);

        Assert.Equal(CopyPlanner.Deepest, plan.Folders.Count);
        Assert.Empty(plan.Files);
        Assert.Single(plan.LeftOut);
    }

    /// <summary>
    /// A copy takes as many items as a folder downloaded from the Drive page does, and its plan is not worked out for
    /// a look that was stopped (review of the changes since 1.0.0-beta.3, performance finding 3).
    /// </summary>
    [Fact]
    public void A_plan_is_counted_as_a_download_is_and_not_worked_out_once_stopped()
    {
        var nodes = Enumerable.Range(0, DADrive.Core.Backend.FolderDownload.MostItems + 1).Select(i => File($"f{i}", Root, $"{i}.txt", "r")).ToList();
        var view = View(nodes, known: [Root]);

        Assert.Contains("too many to copy in one go", Assert.Throws<DADrive.Ipc.ServiceException>(() => CopyPlanner.Plan(view, Root, cancellationToken: Ct)).Message, StringComparison.Ordinal);

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => CopyPlanner.Plan(View([File("a", Root, "a.txt", "r")], known: [Root]), Root, null, stopped.Token));
    }

    [Fact]
    public void The_version_from_then_is_brought_whether_or_not_the_file_has_it_now()
    {
        var view = View([]);
        DriveVersion[] kept = [new("v3", Now.AddDays(-1), 10, Current: true), new("then", Now.AddDays(-5), 10, false)];

        Assert.Equal(new ChosenVersion(VersionChoice.Then, "then", Now.AddDays(-5)), RestorePlanner.ChooseCopyVersion(view, "f", "then", kept, oldestIfGone: false));
        Assert.Equal(new ChosenVersion(VersionChoice.Then, "v3", Now.AddDays(-1)), RestorePlanner.ChooseCopyVersion(view, "f", "v3", kept, oldestIfGone: false));

        // Listed by none (a Drive that keeps no versions): asked for as it is.
        Assert.Equal(new ChosenVersion(VersionChoice.Then, "then"), RestorePlanner.ChooseCopyVersion(view, "f", "then", null, oldestIfGone: false));
    }

    [Fact]
    public void A_copy_put_back_since_holds_the_version_from_then_and_is_brought_in_its_place()
    {
        var view = View([], same: new Dictionary<string, string> { ["copy"] = "then" });
        DriveVersion[] kept = [new("copy", Now.AddDays(-1), 10, Current: true), new("v2", Now.AddDays(-3), 10, false)];

        Assert.Equal(new ChosenVersion(VersionChoice.Then, "copy", Now.AddDays(-1)), RestorePlanner.ChooseCopyVersion(view, "f", "then", kept, oldestIfGone: false));
    }

    [Fact]
    public void A_version_from_then_that_is_gone_is_left_out_or_on_the_users_word_the_oldest_kept_is_brought()
    {
        var view = View([]);
        DriveVersion[] kept = [new("v3", Now.AddDays(-1), 10, Current: true), new("v2", Now.AddDays(-3), 10, false)];

        Assert.Equal(VersionChoice.Gone, RestorePlanner.ChooseCopyVersion(view, "f", "then", kept, oldestIfGone: false).Choice);
        Assert.Equal(new ChosenVersion(VersionChoice.Oldest, "v2", Now.AddDays(-3)), RestorePlanner.ChooseCopyVersion(view, "f", "then", kept, oldestIfGone: true));

        // Only the one it has now: that is the oldest kept.
        Assert.Equal("v3", RestorePlanner.ChooseCopyVersion(view, "f", "then", [kept[0]], oldestIfGone: true).RevisionId);
        Assert.Equal(VersionChoice.Gone, RestorePlanner.ChooseCopyVersion(view, "f", "then", [], oldestIfGone: true).Choice);
        Assert.Equal(VersionChoice.NoTimes, RestorePlanner.ChooseCopyVersion(view, "f", "then", [kept[0], new("v1", null, 10, false)], oldestIfGone: true).Choice);
    }

    /// <summary>
    /// A list of versions that is not known to be whole (cut short, or with entries that could not be read) says nothing
    /// of a version it does not hold: that one is neither taken for gone nor replaced by the oldest of what happens to
    /// be listed (review of the changes since 1.0.0-beta.3, finding 4). One it does hold is brought as ever.
    /// </summary>
    [Fact]
    public void A_version_missing_from_a_list_that_is_not_whole_is_not_taken_for_gone()
    {
        var view = View([]);
        DriveVersion[] kept = [new("v3", Now.AddDays(-1), 10, Current: true), new("v2", Now.AddDays(-3), 10, false)];

        foreach (var oldestIfGone in new[] { false, true })
        {
            Assert.Equal(new ChosenVersion(VersionChoice.ListNotWhole), RestorePlanner.ChooseCopyVersion(view, "f", "then", kept, oldestIfGone, whole: false));
            Assert.Equal(new ChosenVersion(VersionChoice.ListNotWhole), RestorePlanner.ChooseCopyVersion(view, "f", "then", [], oldestIfGone, whole: false));
            Assert.Equal(new ChosenVersion(VersionChoice.Then, "v2", Now.AddDays(-3)), RestorePlanner.ChooseCopyVersion(view, "f", "v2", kept, oldestIfGone, whole: false));

            // Putting back in place: the same, once the file is known not to have been saved since.
            Assert.Equal(new ChosenVersion(VersionChoice.ListNotWhole), RestorePlanner.ChooseVersion(view, "f", "then", "v3", kept, oldestIfGone, whole: false));
            Assert.Equal(new ChosenVersion(VersionChoice.ListNotWhole), RestorePlanner.ChooseVersion(view, "f", "then", "v3", [kept[0]], oldestIfGone, whole: false));
            Assert.Equal(new ChosenVersion(VersionChoice.Then, "v2", Now.AddDays(-3)), RestorePlanner.ChooseVersion(view, "f", "v2", "v3", kept, oldestIfGone, whole: false));
            Assert.Equal(VersionChoice.Changed, RestorePlanner.ChooseVersion(view, "f", "then", "v2", kept, oldestIfGone, whole: false).Choice);
        }
    }
}
