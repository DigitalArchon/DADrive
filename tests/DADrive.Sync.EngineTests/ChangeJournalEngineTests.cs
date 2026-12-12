// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>
/// The change journal fed by the real engine. The test that matters: at several moments during a run of
/// ordinary changes from both sides, what the journal says the Drive held (every path, and which version of
/// each file) is exactly what the Drive did hold.
/// </summary>
public class ChangeJournalEngineTests : EngineScenario
{
    [Fact]
    public async Task The_journal_knows_what_the_drive_held_at_each_moment()
    {
        await using var h = await StartAsync(
            x =>
            {
                Directory.CreateDirectory(x.Local("docs"));
                x.WriteLocal("docs/report.txt", "draft");
                x.WriteLocal("notes.txt", "notes");
                x.Drive.CreateFolder("photos");
                x.Drive.PutFile("photos/1.jpg", "one");
            },
            journal: true);

        var moments = new List<(DateTime At, SortedDictionary<string, (bool, string?)> Drive)>();

        async Task Mark()
        {
            await h.ConvergeAsync(timeoutSeconds: 150);
            Assert.True(await h.Journal!.FlushAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            moments.Add((DateTime.UtcNow, h.Drive.TreeWithRevisions()));
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        await Mark();

        // Edited here, renamed on another device, a new file from here.
        h.WriteLocal("docs/report.txt", "final");
        h.Drive.Move("notes.txt", "docs/notes.txt");
        h.WriteLocal("todo.txt", "todo");
        await Mark();

        // A folder trashed on another device, a file removed here.
        h.Drive.Trash("photos");
        File.Delete(h.Local("todo.txt"));
        await Mark();

        // Stopped, changed meanwhile on another device, started again.
        await h.StopAgentAsync();
        h.Drive.PutFile("docs/report.txt", "final, signed");
        h.Drive.CreateFolder("archive");
        await h.StartAgentAsync();
        await Mark();

        for (var i = 0; i < moments.Count; i++)
        {
            var journal = h.Journal!.TreeAt(moments[i].At, h.Drive.RootId)
                .ToDictionary(p => p.Key, p => (p.Value.IsFolder, p.Value.IsFolder ? null : p.Value.RevisionId));

            Assert.True(
                journal.OrderBy(p => p.Key, StringComparer.Ordinal).SequenceEqual(moments[i].Drive),
                $"Moment {i}: the journal says\n{Describe(journal)}but the Drive held\n{Describe(moments[i].Drive)}");
        }

        Assert.Empty(h.Journal!.GapsSince(DateTime.MinValue));
    }

    [Fact]
    public async Task Turning_the_journal_off_stops_recording_at_once()
    {
        await using var h = await StartAsync(x => x.WriteLocal("a.txt", "a"), journal: true);
        await h.ConvergeAsync();
        Assert.True(await h.Journal!.FlushAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var recorded = h.Journal.ReadAll(TestContext.Current.CancellationToken).Count;
        Assert.True(recorded > 0);

        h.JournalOn = false;
        h.WriteLocal("b.txt", "b");
        h.Drive.PutFile("c.txt", "c");
        await h.ConvergeAsync();
        Assert.True(await h.Journal.FlushAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal(recorded, h.Journal.ReadAll(TestContext.Current.CancellationToken).Count);
    }

    private static string Describe(IEnumerable<KeyValuePair<string, (bool IsFolder, string? RevisionId)>> tree)
    {
        return string.Concat(tree.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"  {p.Key}{(p.Value.IsFolder ? "/" : $"  {p.Value.RevisionId}")}\n"));
    }
}

/// <summary><see cref="ChangeJournalEngineTests"/> in a folder with files on demand.</summary>
public sealed class ChangeJournalEngineOnDemandTests : ChangeJournalEngineTests
{
    protected override bool OnDemand => true;
}
