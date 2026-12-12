// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Core.Restore;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The full list of what putting a folder back, or making a copy of it as it was, did not do as asked: the panel lists
/// the first hundred lines and says how many more there are; the whole list is saved as CSV on the user's word.
/// </summary>
public sealed class RestoreReportTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_report_write_that_resumes_after_the_timeout_does_not_publish_the_file()
    {
        var (service, _, _, id, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new());
        await using var lifetime = service;
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, id, moment, copies, r => !r.NothingToPutBack);
        service.StartCopy(id, moment, copies);
        await RestoreSteps.RestoreReachesAsync(_drive, service, "done");

        var saved = Path.Combine(copies, "list.csv");
        using var release = new ManualResetEventSlim();
        service.BeforeNamingReport = () => release.Wait(TimeSpan.FromSeconds(10), Ct);
        service.ReportWriteLimit = TimeSpan.FromSeconds(1);
        try
        {
            var failure = await Assert.ThrowsAsync<ServiceException>(() => service.SaveRestoreReportAsync(saved, Ct));
            Assert.Contains("in time", failure.Message, StringComparison.Ordinal);
            Assert.Single(Directory.GetFiles(copies, ".~*"));
        }
        finally
        {
            release.Set();
        }

        await _drive.WaitUntilAsync(() => Directory.GetFiles(copies, ".~*").Length == 0, "the temporary report to be removed");
        Assert.False(File.Exists(saved));
    }

    [Fact]
    public async Task A_copy_missing_more_files_than_the_panel_lists_says_how_many_more_and_saves_them_all()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["kept.txt"] = "kept" };
        for (var i = 0; i < 120; i++)
        {
            tree[$"note {i:000}.txt"] = $"note {i}";
        }

        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, tree);
        await using var _ = service;

        // Deleted on the web, then from the trash for good: no version of them is left.
        var notes = (await service.ListDriveAsync(remote, Ct)).Where(i => i.Name.StartsWith("note ", StringComparison.Ordinal)).Select(i => i.Id).ToList();
        var web = await _drive.SignInAsync();
        await using var _web = web;
        foreach (var id in notes)
        {
            await web.Browser.TrashAsync(id, Ct);
        }

        await DeleteForGoodAsync(service, notes);

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        var looked = await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("121 files", StringComparison.Ordinal));
        service.StartCopy(folderId, looked.MomentUtc, looked.CopyTo!);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text);
        Assert.Contains("120 files could not be had", done.Text, StringComparison.Ordinal);

        // The panel: a hundred lines, the last of them saying how many more there are and where.
        Assert.Equal(120, done.Reported);
        Assert.Equal(ServiceState.ListedAtMost, done.Details.Count);
        Assert.Equal("And 21 more: save the full list to see them all", done.Details[^1]);

        // The list: every one of them.
        var lists = Directory.CreateDirectory(_drive.Folder.Combine("Lists")).FullName;
        var saved = Path.Combine(lists, "the full list.csv");
        await service.SaveRestoreReportAsync(saved, Ct);
        var rows = ReadCsv(saved);
        Assert.Equal(["Path", "What", "Why"], rows[0]);
        Assert.Equal(("Summary", done.Text), (rows[1][1], rows[1][2]));
        Assert.Equal(Enumerable.Range(0, 120).Select(i => $"note {i:000}.txt"), rows.Skip(2).Select(r => r[0]).Order(StringComparer.Ordinal));
        Assert.All(rows.Skip(2), r => Assert.Equal((RestoreReport.NotInCopy, "it is no longer on the Drive (deleted for good), so no version of it is left"), (r[1], r[2])));
        Assert.Empty(Directory.GetFiles(lists, ".~*"));

        // Never over a file that is there, nor where it is not said where.
        var before = await File.ReadAllBytesAsync(saved, Ct);
        Assert.Contains("already something of that name", (await Assert.ThrowsAsync<ServiceException>(() => service.SaveRestoreReportAsync(saved, Ct))).Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(saved, Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.SaveRestoreReportAsync("the full list.csv", Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.SaveRestoreReportAsync(Path.Combine(lists, "not there", "list.csv"), Ct));

        // Taken away, there is no list to save.
        service.DismissRestore();
        Assert.Contains("no list to save", (await Assert.ThrowsAsync<ServiceException>(() => service.SaveRestoreReportAsync(Path.Combine(lists, "later.csv"), Ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_still_in_the_trash_and_its_contents_are_not_reported_as_permanently_deleted()
    {
        var (service, _, remote, id, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["Album"] = null, ["Album/1.jpg"] = "photo" });
        await using var lifetime = service;
        await service.SetFolderPausedAsync(id, true, Ct);
        var album = (await service.ListDriveAsync(remote, Ct)).Single();
        await using var web = await _drive.SignInAsync();
        await web.Browser.TrashAsync(album.Id, Ct);
        // A new folder of the same name prevents Proton from bringing back the old one.
        await web.Browser.CreateFolderAsync(remote, "Album", Ct);
        await RestoreSteps.LookUntilAsync(_drive, service, id, moment, r => r.Text.Contains("1 item brought back", StringComparison.Ordinal));
        service.StartRestore(id);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done", "ready");
        Assert.Equal("failed", done.Stage);
        Assert.Contains(await TrashListing.ReadAsync(service, Ct), item => item.Id == album.Id);

        var saved = _drive.Folder.Combine("list.csv");
        await service.SaveRestoreReportAsync(saved, Ct);
        var rows = ReadCsv(saved).Skip(2).ToList();
        Assert.DoesNotContain(rows, row => row[1] == RestoreReport.DeletedForGood);
        Assert.Equal(["Album", "Album/1.jpg"], rows.Where(row => row[1] == RestoreReport.NotPutBack).Select(row => row[0]));
        Assert.Contains(rows, row => row[0] == "Album" && row[1] == RestoreReport.LeftAsItIs);
        Assert.Equal(rows.Count, done.Reported);
        Assert.Equal(rows.Select(row => $"{row[0]}: {row[2]}"), done.Details);
    }

    [Fact]
    public async Task Putting_a_folder_back_lists_what_it_could_not_put_back_in_the_full_list()
    {
        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["edit.txt"] = "the good version", ["gone.txt"] = "deleted for good later" });
        await using var _ = service;
        var items = await service.ListDriveAsync(remote, Ct);
        var edit = items.Single(i => i.Name == "edit.txt").Id;
        var gone = items.Single(i => i.Name == "gone.txt").Id;

        // On the web: one file saved anew, the other trashed and deleted for good.
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "damaged", Ct);
        await web.Browser.UploadNewVersionAsync(edit, later, null, Ct);
        await web.Browser.TrashAsync(gone, Ct);
        await DeleteForGoodAsync(service, [gone]);

        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal) && r.Text.Contains("deleted from the Drive for good", StringComparison.Ordinal));
        service.StartRestore(folderId);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(1, done.Reported);
        Assert.Equal(["gone.txt: deleted from the Drive for good, so it cannot be put back"], done.Details);

        var saved = Path.Combine(Directory.CreateDirectory(_drive.Folder.Combine("Lists")).FullName, "put back.csv");
        await service.SaveRestoreReportAsync(saved, Ct);
        Assert.Equal(["gone.txt", RestoreReport.DeletedForGood, "deleted from the Drive for good, so it cannot be put back"], ReadCsv(saved)[2]);
    }

    [Fact]
    public void The_panel_leaves_room_for_failures_and_counts_every_hidden_row_once()
    {
        var rows = Enumerable.Range(0, 130).Select(i => new ReportEntry($"file {i}", RestoreReport.GivenOldest, "oldest")).ToList();
        rows.Add(new ReportEntry("other", RestoreReport.NotPutBack, "failed"));
        var lines = RestoreReport.Panel(rows, 130);
        Assert.Equal(ServiceState.ListedAtMost, lines.Count);
        Assert.Equal("other: failed", lines[^2]);
        Assert.Equal("And 32 more: save the full list to see them all", lines[^1]);
    }

    [Fact]
    public void The_list_is_CSV_a_spreadsheet_reads_as_written_and_runs_nothing_of()
    {
        using var stream = new MemoryStream();
        RestoreReport.WriteCsv(stream,
            "A summary, with \"quotes\".",
            [
                new ReportEntry("a, b.txt", RestoreReport.LeftOut, "a reason"),
                new ReportEntry("line\nbreak.txt", RestoreReport.NotInCopy, "it said \"no\""),
                new ReportEntry("=HYPERLINK(\"x\").txt", RestoreReport.NotDownloaded, "-1"),
                new ReportEntry("@sum.txt", RestoreReport.GivenOldest, "+2"),
                new ReportEntry("日本語.txt", RestoreReport.LeftAsItIs, "kept"),
            ], Ct);
        var csv = Encoding.UTF8.GetString(stream.ToArray());

        Assert.Equal(
            "\"Path\",\"What\",\"Why\"\r\n"
            + "\"\",\"Summary\",\"A summary, with \"\"quotes\"\".\"\r\n"
            + "\"a, b.txt\",\"Left out\",\"a reason\"\r\n"
            + "\"line\nbreak.txt\",\"Not in the copy\",\"it said \"\"no\"\"\"\r\n"
            + "\"'=HYPERLINK(\"\"x\"\").txt\",\"Not downloaded\",\"'-1\"\r\n"
            + "\"'@sum.txt\",\"Given the oldest version kept\",\"'+2\"\r\n"
            + "\"日本語.txt\",\"Left as it is\",\"kept\"\r\n",
            csv);
        Assert.False(stream.GetBuffer()[0] == 0xEF, "no byte order mark");
    }

    [Fact]
    public void A_large_list_is_written_as_it_is_read_and_cancellation_stops_the_remaining_rows()
    {
        using var stream = new MemoryStream();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        IEnumerable<ReportEntry> Entries()
        {
            var entry = new ReportEntry(new string('界', 2000), RestoreReport.LeftOut, "too long");
            for (var i = 0; i < 50; i++)
            {
                yield return entry;
            }

            Assert.True(stream.Length > 0);
            stop.Cancel();
            yield return new ReportEntry("cancelled", RestoreReport.LeftOut, "too long");
            Assert.Fail("Reading the list continued after cancellation");
        }

        Assert.Throws<OperationCanceledException>(() => RestoreReport.WriteCsv(stream, "summary", Entries(), stop.Token));
        Assert.DoesNotContain("cancelled", Encoding.UTF8.GetString(stream.ToArray()), StringComparison.Ordinal);
    }

    /// <summary>Deleted from the trash for good, as the Drive page does it: once the trash has been looked at, at most a hundred at a time.</summary>
    private async Task DeleteForGoodAsync(DADriveService service, IReadOnlyList<string> ids)
    {
        await _drive.WaitUntilAsync(async () => ids.All((await TrashListing.ReadAsync(service, Ct)).Select(i => i.Id).ToHashSet().Contains), "the items in the trash");
        foreach (var batch in ids.Chunk(100))
        {
            Assert.Empty((await service.DeleteFromTrashAsync(batch, Ct)).Failed);
        }
    }

    /// <summary>The rows of a CSV file the list was saved as (every cell quoted, as it is written).</summary>
    internal static List<string[]> ReadCsv(string path)
    {
        var text = File.ReadAllText(path);
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                for (i++; i < text.Length; i++)
                {
                    if (text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else if (text[i] == '"')
                    {
                        break;
                    }
                    else
                    {
                        cell.Append(text[i]);
                    }
                }
            }
            else if (c == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                rows.Add([.. row]);
                row.Clear();
                i++;
            }
        }

        return rows;
    }
}
