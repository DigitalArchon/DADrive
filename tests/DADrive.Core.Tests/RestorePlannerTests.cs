// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Restore;
using DADrive.Sync.Journal;

namespace DADrive.Core.Tests;

/// <summary>
/// Working out how to put a sync folder back as it was at a moment, on made-up histories. Each plan is carried out on a
/// stand-in Drive that refuses what the real one refuses (two items of one name in a folder, a folder that is not
/// there), and the folder must then be as it was.
/// </summary>
public sealed class RestorePlannerTests
{
    private static readonly DateTime Then = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private const string Root = "root";

    [Fact]
    public void Files_encrypted_and_renamed_in_place_with_a_note_beside_them_are_put_back_and_the_notes_trashed()
    {
        var then = new Tree()
            .Folder("docs", Root, "docs")
            .File("a", "docs", "report.odt", "r1")
            .File("b", Root, "notes.txt", "r1");
        var now = new Tree()
            .Folder("docs", Root, "docs")
            .File("a", "docs", "report.odt.locked", "r2")
            .File("b", Root, "notes.txt.locked", "r2")
            .File("n1", Root, "README_DECRYPT.txt", "r1")
            .File("n2", "docs", "README_DECRYPT.txt", "r1");

        var plan = Plan(then, now, arrived: ["n1", "n2"]);

        Assert.Equal(2, plan.Count(RestoreStepKind.PutBackVersion));
        Assert.Equal(2, plan.Count(RestoreStepKind.Rename));
        Assert.Equal(2, plan.Count(RestoreStepKind.Trash));
        Assert.Empty(plan.LeftAsTheyAre);
        Assert.True(plan.Complete);
        AssertPutsBack(then, now, plan);
    }

    [Fact]
    public void Two_names_swapped_and_two_folders_nested_the_other_way_round_are_put_back_without_a_clash()
    {
        var then = new Tree()
            .File("a", Root, "a.txt", "r")
            .File("b", Root, "b.txt", "r")
            .Folder("outer", Root, "Outer")
            .Folder("inner", "outer", "Inner")
            .File("c", "inner", "c.txt", "r");
        var now = new Tree()
            .File("a", Root, "b.txt", "r")
            .File("b", Root, "a.txt", "r")
            .Folder("inner", Root, "Inner")
            .Folder("outer", "inner", "Outer")
            .File("c", "inner", "c.txt", "r");

        var plan = Plan(then, now);

        Assert.Equal(1, plan.Count(RestoreStepKind.PutAside));
        AssertPutsBack(then, now, plan);
    }

    [Fact]
    public void A_file_moved_into_a_folder_made_since_is_moved_out_before_the_folder_goes_to_the_trash()
    {
        var then = new Tree().File("a", Root, "a.txt", "r");
        var now = new Tree()
            .Folder("new", Root, "New folder")
            .File("a", "new", "a.txt", "r")
            .File("x", "new", "made since.txt", "r");

        var plan = Plan(then, now, arrived: ["new", "x"]);

        Assert.Equal([RestoreStepKind.Move, RestoreStepKind.Trash], plan.Steps.Select(s => s.Kind));
        Assert.Equal("new", plan.Steps[1].Id);
        AssertPutsBack(then, now, plan);
    }

    [Fact]
    public void What_the_history_cannot_vouch_for_is_left_as_it_is_and_so_is_a_folder_holding_it()
    {
        var then = new Tree().File("a", Root, "a.txt", "r");
        var now = new Tree()
            .File("a", Root, "a.txt", "r")
            .Folder("new", Root, "New folder")
            .File("never", "new", "never seen.txt", "r")
            .File("came", Root, "came from elsewhere.txt", "r");

        // "never" was never seen by the history; "came" was elsewhere on the Drive then.
        var plan = Plan(then, now, arrived: ["new"], elsewhereThen: [("came", "other", "came from elsewhere.txt")]);

        Assert.DoesNotContain(plan.Steps, s => s.Kind == RestoreStepKind.Trash);
        Assert.Equal(["New folder", "New folder/never seen.txt", "came from elsewhere.txt"], plan.LeftAsTheyAre.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Found by the sync-failure review of 6 December: kept by path, one of two items under one name took the other's
    /// place unsaid, and a "/" in a name made a path of another item, which could be given back to the Drive as a name.
    /// Neither is made by Proton's apps; what the history says of them is left as it is, and so is what came since.
    /// </summary>
    [Fact]
    public void Two_items_under_one_name_or_a_name_that_is_not_one_are_left_as_they_are_and_so_is_what_came_since()
    {
        var then = new Tree()
            .File("a1", Root, "a.txt", "r")
            .File("a2", Root, "a.txt", "r")
            .File("s", Root, "x/y", "r")
            .File("ok", Root, "ok.txt", "r1");
        var now = new Tree()
            .File("a1", Root, "b.txt", "r")
            .File("a2", Root, "a.txt", "r")
            .File("s", Root, "renamed", "r")
            .File("ok", Root, "ok.txt", "r2")
            .File("n1", Root, "made since.txt", "r");

        var plan = Plan(then, now, arrived: ["n1"]);

        Assert.DoesNotContain(plan.Steps, s => s.Id is "a1" or "a2" or "s" or "n1");
        Assert.Equal([("ok", RestoreStepKind.PutBackVersion)], plan.Steps.Select(s => (s.Id, s.Kind)));
        Assert.False(plan.Complete);
        Assert.Equal(["a.txt", "b.txt", "made since.txt", "renamed"], plan.LeftAsTheyAre.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_folder_that_is_its_own_ancestor_in_the_history_is_followed_once()
    {
        // As a server could say it: the sync folder's own parent is a folder inside it.
        JournalNode[] nodes =
        [
            new(Root, "f", "sync", true, null, null, null),
            new("f", Root, "f", true, null, null, null),
            new("x", "f", "x.txt", false, "r", null, null),
        ];

        var tree = await Task.Run(() => JournalTree.Of(nodes, Root), TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(["f", "f/x.txt"], tree.Keys);
    }

    [Fact]
    public void Where_the_history_did_not_know_the_whole_folder_then_nothing_made_since_is_trashed_but_the_rest_is_put_back()
    {
        var then = new Tree()
            .Folder("docs", Root, "docs")
            .File("a", "docs", "a.txt", "r1");
        var now = new Tree()
            .Folder("docs", Root, "docs")
            .File("a", "docs", "renamed.txt", "r2")
            .File("x", "docs", "made since.txt", "r");

        var plan = Plan(then, now, arrived: ["x"], known: [Root]);

        Assert.False(plan.Complete);
        Assert.DoesNotContain(plan.Steps, s => s.Kind == RestoreStepKind.Trash);
        Assert.Equal(["docs/made since.txt"], plan.LeftAsTheyAre);
        Assert.Equal([RestoreStepKind.Rename, RestoreStepKind.PutBackVersion], plan.Steps.Select(s => s.Kind));
    }

    [Fact]
    public void What_is_in_the_trash_comes_back_first_and_what_is_gone_for_good_is_made_again_or_said_lost()
    {
        var then = new Tree()
            .Folder("photos", Root, "Photos")
            .File("p1", "photos", "1.jpg", "r")
            .Folder("gone", Root, "Gone folder")
            .File("kept", "gone", "kept.txt", "r")
            .File("deleted", Root, "deleted.txt", "r");
        var now = new Tree().File("kept", Root, "kept.txt", "r");
        var trash = new Dictionary<string, Trashed>(StringComparer.Ordinal) { ["photos"] = new("photos", Root, "Photos") };

        var first = Plan(then, now, trash: trash, bringBack: true);
        Assert.Equal([RestoreStepKind.BringBack], first.Steps.Select(s => s.Kind));
        Assert.Equal(1, first.ComesBack);

        // Once it is back (with what was in it), the rest: the folder deleted for good made again, the file still
        // there moved into it, the file deleted for good said lost.
        now.Folder("photos", Root, "Photos").File("p1", "photos", "1.jpg", "r");
        var second = Plan(then, now, trash: [], bringBack: false);
        Assert.Equal([RestoreStepKind.MakeFolder, RestoreStepKind.Move], second.Steps.Select(s => s.Kind));
        Assert.Equal(["deleted.txt"], second.Lost);
        AssertPutsBack(then, now, second, lost: ["deleted"]);

        // One still in the trash after it was to come back could not be.
        var refused = Plan(then, new Tree().File("kept", "gone", "kept.txt", "r"), trash: trash, bringBack: false);
        Assert.Equal(["Photos", "Photos/1.jpg"], refused.NotRestored.Select(item => item.Path));
        Assert.Equal(["deleted.txt"], refused.Lost);
    }

    [Fact]
    public void Held_items_and_the_header_of_an_encrypted_folder_are_never_touched()
    {
        var then = new Tree()
            .File("a", Root, "a.txt", "r1")
            .File("h", Root, DADrive.Encryption.FolderHeader.FileName, "r1");
        var now = new Tree()
            .File("a", Root, "b.txt", "r2", held: true)
            .File("x", Root, "x.txt", "r", held: true);

        var plan = Plan(then, now, arrived: ["x"]);

        Assert.Empty(plan.Steps);
        Assert.Equal(["a.txt", "x.txt"], plan.Held.Order(StringComparer.Ordinal));
        Assert.Empty(plan.Lost);
    }

    /// <summary>
    /// Found by the public beta review of 7 December: a held file that was there then, moved since into a folder made
    /// since, was said to be left alone while that folder went to the trash, and the file with it.
    /// </summary>
    [Fact]
    public void A_held_item_in_a_folder_made_since_stays_where_it_is_and_the_folders_above_it_with_it()
    {
        var then = new Tree()
            .File("h", Root, "held.txt", "r1")
            .Folder("f", Root, "Album")
            .File("a", Root, "a.txt", "r1");
        var now = new Tree()
            .Folder("new", Root, "New folder")
            .Folder("deeper", "new", "Deeper")
            .File("h", "deeper", "held.txt", "r2", held: true)
            .Folder("f", "new", "Album")
            .File("a", "new", "a.txt", "r1")
            .File("x", "new", "made since.txt", "r1");

        var plan = Plan(then, now, arrived: ["new", "deeper", "x"]);

        // What was there then and is not held is moved out; what came since and holds nothing that stays goes.
        Assert.DoesNotContain(plan.Steps, s => s.Id is "h" or "new" or "deeper");
        Assert.Contains(plan.Steps, s => s.Kind == RestoreStepKind.Trash && s.Id == "x");
        Assert.Equal(["held.txt"], plan.Held);
        Assert.Contains("New folder", plan.LeftAsTheyAre);

        // Carried out: the held file and the folders above it are where they are now.
        var drive = Carry(now, plan);
        Assert.Equal(("deeper", "held.txt"), (drive["h"].Parent, drive["h"].Name));
        Assert.Equal(("new", "Deeper"), (drive["deeper"].Parent, drive["deeper"].Name));
        Assert.Equal((Root, "New folder"), (drive["new"].Parent, drive["new"].Name));
        Assert.Equal((Root, "Album"), (drive["f"].Parent, drive["f"].Name));
        Assert.Equal((Root, "a.txt"), (drive["a"].Parent, drive["a"].Name));
        Assert.False(drive.ContainsKey("x"));
    }

    [Fact]
    public void What_DA_Drive_keeps_of_its_own_is_never_touched_nor_said_anything_of()
    {
        var then = new Tree()
            .Folder("records", Root, "DA Drive records")
            .File("old", "records", "a.base", "r1")
            .File("a", Root, "a.txt", "r1");
        var changed = new Tree()
            .Folder("records", Root, "DA Drive records")
            .File("new", "records", "a.recent", "r1")
            .File("a", Root, "a.txt", "r1");
        var gone = new Tree().File("a", Root, "a.txt", "r1");

        foreach (var now in new[] { changed, gone })
        {
            var plan = Plan(then, now, arrived: now.Items.ContainsKey("new") ? ["new"] : [], leaveAlone: (id, _, _) => id == "records");
            Assert.Empty(plan.Steps);
            Assert.Empty(plan.Lost);
            Assert.Empty(plan.LeftAsTheyAre);
        }
    }

    private static RestorePlan Plan(Tree then, Tree now, IReadOnlyList<string>? arrived = null, IReadOnlyList<string>? known = null, IReadOnlyList<(string Id, string Parent, string Name)>? elsewhereThen = null, Dictionary<string, Trashed>? trash = null, bool bringBack = true, Func<string, string?, string, bool>? leaveAlone = null)
    {
        var state = then.Items.ToDictionary(i => i.Key, i => new JournalNode(i.Key, i.Value.Parent, i.Value.Name, i.Value.IsFolder, i.Value.Revision, null, null), StringComparer.Ordinal);
        foreach (var (id, parent, name) in elsewhereThen ?? [])
        {
            state[id] = new JournalNode(id, parent, name, false, "r", null, null);
        }

        var knownFolders = (known ?? [Root, .. then.Items.Where(i => i.Value.IsFolder).Select(i => i.Key)]).ToHashSet(StringComparer.Ordinal);
        var arrivedAt = (arrived ?? []).ToDictionary(id => id, id => (Then.AddHours(1), (string?)now.Items[id].Parent), StringComparer.Ordinal);
        var view = new JournalView(Then, Then.AddDays(-1), state, knownFolders, arrivedAt, []);

        return RestorePlanner.Plan(view, Root, now.ToNow(), trash ?? [], bringBack, leaveAlone);
    }

    /// <summary>Carries the plan out on a stand-in Drive and checks that what was there then is where it was.</summary>
    private static void AssertPutsBack(Tree then, Tree now, RestorePlan plan, IReadOnlyList<string>? lost = null)
    {
        var made = new Dictionary<string, string>(StringComparer.Ordinal);
        var drive = Carry(now, plan, made);
        string Actual(string id) => made.TryGetValue(id, out var m) ? m : id;

        foreach (var (id, item) in then.Items.Where(i => i.Value.Name != DADrive.Encryption.FolderHeader.FileName && !(lost ?? []).Contains(i.Key)))
        {
            Assert.True(drive.TryGetValue(Actual(id), out var there), $"{item.Name} is not there");
            Assert.Equal((Actual(item.Parent), item.Name, item.IsFolder ? null : item.Revision), (there.Parent, there.Name, there.IsFolder ? null : there.Revision));
        }
    }

    /// <summary>Carries the plan out on a stand-in Drive that refuses what the real one refuses; the Drive as it is after.</summary>
    /// <param name="made">Each folder made, by its ID then: filled in.</param>
    private static Dictionary<string, Item> Carry(Tree now, RestorePlan plan, Dictionary<string, string>? made = null)
    {
        var drive = now.Items.ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal);
        made ??= new Dictionary<string, string>(StringComparer.Ordinal);
        string Actual(string id) => made.TryGetValue(id, out var m) ? m : id;

        void Place(string id, string parent, string name)
        {
            Assert.True(parent == Root || (drive.TryGetValue(parent, out var p) && p.IsFolder), $"{name} into a folder that is not there");
            Assert.DoesNotContain(drive, d => d.Key != id && d.Value.Parent == parent && d.Value.Name == name);
        }

        foreach (var step in plan.Steps)
        {
            switch (step.Kind)
            {
                case RestoreStepKind.PutAside or RestoreStepKind.Rename:
                    Place(step.Id, drive[step.Id].Parent, step.Name!);
                    drive[step.Id] = drive[step.Id] with { Name = step.Name! };
                    break;

                case RestoreStepKind.Move:
                    Assert.False(Actual(step.ParentId!) == step.Id || Below(Actual(step.ParentId!), step.Id, drive), $"{drive[step.Id].Name} moved into itself");
                    Place(step.Id, Actual(step.ParentId!), drive[step.Id].Name);
                    drive[step.Id] = drive[step.Id] with { Parent = Actual(step.ParentId!) };
                    break;

                case RestoreStepKind.MakeFolder:
                    var id = "made-" + step.Id;
                    Place(id, Actual(step.ParentId!), step.Name!);
                    drive[id] = new Item(Actual(step.ParentId!), step.Name!, true, null, false);
                    made[step.Id] = id;
                    break;

                case RestoreStepKind.Trash:
                    foreach (var below in drive.Keys.Where(k => k == step.Id || Below(k, step.Id, drive)).ToList())
                    {
                        drive.Remove(below);
                    }

                    break;

                case RestoreStepKind.PutBackVersion:
                    drive[step.Id] = drive[step.Id] with { Revision = step.RevisionId };
                    break;
            }
        }

        return drive;
    }

    private static bool Below(string id, string folder, Dictionary<string, Item> drive)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (drive.TryGetValue(id, out var item) && seen.Add(id))
        {
            if (item.Parent == folder)
            {
                return true;
            }

            id = item.Parent;
        }

        return false;
    }

    private sealed record Item(string Parent, string Name, bool IsFolder, string? Revision, bool Held);

    private sealed class Tree
    {
        public Dictionary<string, Item> Items { get; } = new(StringComparer.Ordinal);

        public Tree Folder(string id, string parent, string name)
        {
            Items[id] = new Item(parent, name, true, null, false);

            return this;
        }

        public Tree File(string id, string parent, string name, string revision, bool held = false)
        {
            Items[id] = new Item(parent, name, false, revision, held);

            return this;
        }

        public Dictionary<string, DriveNow> ToNow() =>
            Items.ToDictionary(i => i.Key, i => new DriveNow(i.Key, i.Value.Parent, i.Value.Name, i.Value.IsFolder, i.Value.Revision, i.Value.Held), StringComparer.Ordinal);
    }
}
