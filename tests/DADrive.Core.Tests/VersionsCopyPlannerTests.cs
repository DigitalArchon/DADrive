// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Restore;

namespace DADrive.Core.Tests;

/// <summary>
/// What a copy of a Drive folder as it was at a moment holds, worked out from what the Drive says now and nothing else:
/// each rule by itself, on plain data. What cannot be known is left out and said, never guessed.
/// </summary>
public sealed class VersionsCopyPlannerTests
{
    private static readonly DateTime Moment = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime Before = Moment.AddDays(-5);

    private static readonly DateTime After = Moment.AddDays(2);

    private static ListedNow File(string id, string path, string revision = "r1") => new(id, path, false, revision, 100, Before);

    private static ListedNow Folder(string id, string path) => new(id, path, true);

    private static DriveItemTimes Times(string id, DateTime? made, string? revision = "r1", DateTime? revisionMade = null) => new(id, made, revision, revision is null ? null : revisionMade ?? made);

    private static VersionsCopyPlan Plan(IEnumerable<ListedNow> listed, IEnumerable<DriveItemTimes> times, params TrashedNow[] trashed) =>
        VersionsCopyPlanner.Plan([.. listed], times.ToDictionary(t => t.Id, StringComparer.Ordinal), trashed, Moment, cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public void A_file_whose_version_was_made_by_then_is_copied_at_that_very_version_and_one_changed_since_has_its_versions_looked_at()
    {
        var plan = Plan(
            [File("same", "same.txt"), File("edited", "edited.txt", "r2"), File("edge", "edge.txt")],
            [Times("same", Before), Times("edited", Before, "r2", After), Times("edge", Before, "r1", Moment)]);

        Assert.Equal(("r1", Before), (plan.Files.Single(f => f.Id == "same").RevisionId, plan.Files.Single(f => f.Id == "same").LastWriteTimeUtc));
        Assert.Null(plan.Files.Single(f => f.Id == "edited").RevisionId);
        Assert.Null(plan.Files.Single(f => f.Id == "edited").LastWriteTimeUtc);
        Assert.Equal("r1", plan.Files.Single(f => f.Id == "edge").RevisionId);
        Assert.Equal((2, 1, 0, 0), (plan.Unchanged, plan.Changed, plan.FromTrash, plan.MadeSince));
        Assert.Empty(plan.LeftOut);
    }

    /// <summary>
    /// Review of 14 December: a file with no version from before the moment is not thereby new. It is new only if the
    /// file itself was made since; one made before, whose older versions are gone, is asked about, never dropped as new.
    /// </summary>
    [Fact]
    public void Only_a_file_made_since_is_left_out_as_new_not_one_whose_older_versions_are_gone()
    {
        var plan = Plan(
            [File("new", "README_DECRYPT.txt"), File("old", "report.ods", "r9")],
            [Times("new", After), Times("old", Before, "r9", After)]);

        Assert.Equal(1, plan.MadeSince);
        Assert.Equal(["README_DECRYPT.txt"], plan.MadeSinceExamples);
        var old = Assert.Single(plan.Files);
        Assert.Equal(("old", (string?)null), (old.Id, old.RevisionId));
    }

    [Fact]
    public void What_is_not_known_of_a_file_has_its_versions_looked_at_and_nothing_is_taken_on_trust()
    {
        var plan = Plan(
            [File("untold", "untold.txt"), File("undated", "undated.txt"), File("noversiontime", "nvt.txt"), File("other", "other.txt", "r7"), File("listedblind", "blind.txt") with { RevisionId = null }],
            [Times("undated", null), new DriveItemTimes("noversiontime", Before, "r1", null), Times("other", Before, "r1"), Times("listedblind", Before, "r4")]);

        // No times at all, no time for the file, none for its version, or another version than the listing saw: its
        // versions are looked at. Listed without a version, and its version made by then: that version.
        Assert.All(plan.Files.Where(f => f.Id != "listedblind"), f => Assert.Null(f.RevisionId));
        Assert.Equal("r4", plan.Files.Single(f => f.Id == "listedblind").RevisionId);
        Assert.Equal(0, plan.MadeSince);
    }

    [Fact]
    public void A_file_that_went_to_the_trash_since_is_copied_from_there_if_it_was_as_it_is_by_then()
    {
        var plan = Plan(
            [Folder("d", "Sub")],
            [Times("d", Before, null), Times("t1", Before), Times("t2", Before, "r2", After), Times("t3", After), Times("t4", Before), Times("t6", Before)],
            new TrashedNow("t1", "Sub/gone.txt", "Sub", false, After, 10, Before),
            new TrashedNow("t2", "written-over.txt", string.Empty, false, After),
            new TrashedNow("t3", "made-and-thrown.txt", string.Empty, false, After),
            new TrashedNow("t4", "long-gone.txt", string.Empty, false, Before.AddDays(1)),
            new TrashedNow("t5", "untold.txt", string.Empty, false, After),
            new TrashedNow("t6", "no-trash-time.txt", string.Empty, false, null));

        var copied = Assert.Single(plan.Files);
        Assert.Equal(("t1", "Sub/gone.txt", "r1", true, Before), (copied.Id, copied.Relative, copied.RevisionId, copied.InTrash, copied.LastWriteTimeUtc!.Value));
        Assert.Equal(["Sub"], plan.Folders);
        Assert.Equal(["no-trash-time.txt", "untold.txt", "written-over.txt"], plan.LeftOut.Select(l => l.Path).Order(StringComparer.Ordinal));
        Assert.Equal(VersionsCopyPlanner.ChangedThenTrashed, plan.LeftOut.Single(l => l.Path == "written-over.txt").Why);
        Assert.Contains("Restore it from the trash", plan.LeftOut.Single(l => l.Path == "untold.txt").Why, StringComparison.Ordinal);
        Assert.Contains("when it went there is not known", plan.LeftOut.Single(l => l.Path == "no-trash-time.txt").Why, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_in_the_trash_a_name_that_cannot_be_read_and_two_files_of_one_name_are_each_listed_with_what_to_do()
    {
        var plan = Plan(
            [File("live", "report.ods")],
            [Times("live", Before), Times("f", Before, null), Times("twin", Before), Times("blind", Before)],
            new TrashedNow("f", "Album", string.Empty, true, After),
            new TrashedNow("twin", "report.ods", string.Empty, false, After),
            new TrashedNow("blind", null, string.Empty, false, After));

        Assert.Equal("live", Assert.Single(plan.Files).Id);
        Assert.Equal(3, plan.LeftOut.Count);
        Assert.Contains("what is in a folder cannot be listed while it is there. Restore it from the trash", plan.LeftOut.Single(l => l.Path == "Album").Why, StringComparison.Ordinal);
        Assert.Contains("another file has its name and place in the copy", plan.LeftOut.Single(l => l.Path == "report.ods (the one in the trash)").Why, StringComparison.Ordinal);
        Assert.Contains("its name cannot be read", plan.LeftOut.Single(l => l.Path.EndsWith("cannot be read)", StringComparison.Ordinal)).Why, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of 15 December: a file from the trash was planned at the place of a folder that is there now, and the copy
    /// could then never be finished; an item listed twice (moved while the folder was read) ended the run with an error.
    /// </summary>
    [Fact]
    public void No_file_takes_a_folders_place_no_item_is_planned_twice_and_a_document_in_the_trash_is_listed()
    {
        var plan = Plan(
            [Folder("d", "notes"), File("in", "notes/page.txt"), File("twice", "a/moved.txt"), Folder("a", "a"), Folder("b", "b"), File("twice", "b/moved.txt"), File("back", "back.txt")],
            [Times("d", After, null), Times("in", Before), Times("twice", Before), Times("a", Before, null), Times("b", Before, null), Times("back", Before), Times("was", Before), Times("doc", Before)],
            new TrashedNow("was", "notes", string.Empty, false, After, 5, Before),
            new TrashedNow("back", "back.txt", string.Empty, false, After, 5, Before),
            new TrashedNow("doc", "plan.protondoc", string.Empty, false, After, 0, Before, LooksLikeDocument: true));

        Assert.Equal(["a/moved.txt", "back.txt", "notes/page.txt"], plan.Files.Select(f => f.Relative).Order(StringComparer.Ordinal));
        Assert.Equal(plan.Files.Count, plan.Files.Select(f => f.Id).Distinct().Count());
        Assert.False(plan.Files.Single(f => f.Id == "back").InTrash);
        Assert.Contains("a folder has its name and place now", plan.LeftOut.Single(l => l.Path == "notes (the file in the trash)").Why, StringComparison.Ordinal);
        Assert.Contains("listed it in two places", plan.LeftOut.Single(l => l.Path == "b/moved.txt").Why, StringComparison.Ordinal);
        Assert.Contains("Proton Doc or Sheet in the Drive's trash", plan.LeftOut.Single(l => l.Path == "plan.protondoc").Why, StringComparison.Ordinal);
        Assert.Equal(3, plan.LeftOut.Count);
    }

    [Fact]
    public void A_folder_is_in_the_copy_if_it_was_made_by_then_or_holds_something_that_is()
    {
        var plan = Plan(
            [Folder("old", "Old"), Folder("oldEmpty", "Old/Empty"), Folder("new", "New"), Folder("newIn", "New/Inner"), Folder("newOnly", "Junk"), Folder("inJunk", "Junk/Before"), File("moved", "New/Inner/moved.txt"), File("junk", "Junk/pay.txt")],
            [Times("old", Before, null), Times("oldEmpty", Before, null), Times("new", After, null), Times("newIn", After, null), Times("newOnly", After, null), Times("inJunk", Before, null), Times("moved", Before), Times("junk", After)]);

        // Made since, with a file from before moved into them: kept, as that is where the file is now. Made since with
        // nothing from before: not there then, and what is in it (even a folder from before, emptied since) goes with it.
        Assert.Equal(["Old", "Old/Empty", "New", "New/Inner"], plan.Folders);
        Assert.Equal("moved", Assert.Single(plan.Files).Id);
        Assert.Equal(1, plan.MadeSince);
    }

    [Fact]
    public void What_the_listing_could_not_take_is_passed_on_as_left_out()
    {
        var plan = VersionsCopyPlanner.Plan([File("a", "a.txt")], new Dictionary<string, DriveItemTimes> { ["a"] = Times("a", Before) }, [], Moment, [("Sub/(2 items)", "cannot be read")], TestContext.Current.CancellationToken);

        Assert.Equal(("Sub/(2 items)", "cannot be read"), Assert.Single(plan.LeftOut));
    }

    private static DriveVersionList Versions(bool complete, params (string Id, DateTime? Made)[] versions) =>
        new([.. versions.Select((v, i) => new DriveVersion(v.Id, v.Made, 10, i == 0))], complete);

    [Fact]
    public void The_version_a_file_had_then_is_the_newest_made_by_then()
    {
        var versions = Versions(true, ("now", After), ("then", Before), ("at", Moment), ("older", Before.AddDays(-3)));

        var (choice, version, _) = VersionsCopyPlanner.Choose(versions, Moment, oldestIfGone: false);
        Assert.Equal((VersionAsItWas.Then, "at"), (choice, version!.Id));
        Assert.Equal("then", VersionsCopyPlanner.Choose(versions, Moment.AddSeconds(-1), oldestIfGone: true).Version!.Id);
    }

    [Fact]
    public void With_no_version_from_before_the_file_is_gone_from_the_copy_or_on_the_users_word_given_the_oldest_kept()
    {
        var versions = Versions(true, ("now", After.AddDays(1)), ("oldest kept", After));

        Assert.Equal((VersionAsItWas.Gone, null, After), VersionsCopyPlanner.Choose(versions, Moment, oldestIfGone: false));
        var (choice, version, oldest) = VersionsCopyPlanner.Choose(versions, Moment, oldestIfGone: true);
        Assert.Equal((VersionAsItWas.Oldest, "oldest kept", After), (choice, version!.Id, oldest));
        Assert.Equal(VersionAsItWas.Gone, VersionsCopyPlanner.Choose(null, Moment, oldestIfGone: true).Choice);
        Assert.Equal(VersionAsItWas.Gone, VersionsCopyPlanner.Choose(Versions(true), Moment, oldestIfGone: true).Choice);
    }

    /// <summary>
    /// Review of 15 December: Proton gives a version's time in whole seconds. Of two made in the same second, the one
    /// the list happened to give first was taken as "the file as it was", with nothing said. Which was the later cannot
    /// be told: nothing is taken, and the second they share is said. Two that share a second further back change nothing.
    /// </summary>
    [Fact]
    public void Of_two_versions_made_in_the_same_second_neither_is_taken_for_the_one_the_file_had_then()
    {
        var tied = Versions(true, ("now", After), ("one", Before), ("other", Before), ("older", Before.AddDays(-3)));
        Assert.Equal((VersionAsItWas.Tied, null, Before), VersionsCopyPlanner.Choose(tied, Moment, oldestIfGone: false));
        Assert.Equal((VersionAsItWas.Tied, null, Before), VersionsCopyPlanner.Choose(tied, Moment, oldestIfGone: true));

        // The same whichever the list gives first.
        var turned = Versions(true, ("now", After), ("other", Before), ("one", Before), ("older", Before.AddDays(-3)));
        Assert.Equal(VersionAsItWas.Tied, VersionsCopyPlanner.Choose(turned, Moment, oldestIfGone: false).Choice);

        // Two that share a second further back than the newest from before: that one is the file as it was.
        var earlier = Versions(true, ("now", After), ("then", Before), ("one", Before.AddDays(-3)), ("other", Before.AddDays(-3)));
        Assert.Equal((VersionAsItWas.Then, "then"), (VersionsCopyPlanner.Choose(earlier, Moment, oldestIfGone: false).Choice, VersionsCopyPlanner.Choose(earlier, Moment, oldestIfGone: false).Version!.Id));

        // One version listed twice is one version.
        var twice = Versions(true, ("now", After), ("then", Before), ("then", Before));
        Assert.Equal((VersionAsItWas.Then, "then"), (VersionsCopyPlanner.Choose(twice, Moment, oldestIfGone: false).Choice, VersionsCopyPlanner.Choose(twice, Moment, oldestIfGone: false).Version!.Id));

        // And the oldest kept, asked for on the user's word, is not one of two either.
        var oldest = Versions(true, ("now", After.AddDays(1)), ("one", After), ("other", After));
        Assert.Equal((VersionAsItWas.Tied, null, After), VersionsCopyPlanner.Choose(oldest, Moment, oldestIfGone: true));
        Assert.Equal((VersionAsItWas.Gone, null, After), VersionsCopyPlanner.Choose(oldest, Moment, oldestIfGone: false));
    }

    /// <summary>
    /// From a list that is short of a version, or has one with no time, an older version than the file had could be
    /// taken for the one from then, and nothing would show it: nothing is taken, the user's word for the oldest or not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void From_a_list_that_is_not_whole_or_has_a_version_with_no_time_nothing_is_taken(bool oldestIfGone)
    {
        Assert.Equal(VersionAsItWas.NotTold, VersionsCopyPlanner.Choose(Versions(false, ("now", After), ("then", Before)), Moment, oldestIfGone).Choice);
        Assert.Equal(VersionAsItWas.NotTold, VersionsCopyPlanner.Choose(Versions(true, ("now", After), ("undated", null), ("then", Before)), Moment, oldestIfGone).Choice);
    }
}
