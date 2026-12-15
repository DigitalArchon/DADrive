// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A file saved over at the very moment its download lands (an editor that had the old one open, a script that writes
/// what it was waiting for). The engine knows the download, having made it; the watcher had not looked at it yet, and the
/// kernel says nothing of a file a rename replaces. Nothing told the engine its file was gone: it took the saved file for
/// a second one of the same name, which Proton refused every minute from then on, and the folder said "Up to date" for
/// half a minute with the Drive still holding the old content, then "Syncing" for good. The user's file was never
/// uploaded. Found on 15 December 2026 through a test that fell into that moment on a loaded machine
/// (AcceptHeldItemTests, which writes a new version as soon as the download is there).
/// </summary>
public sealed class ReplacedAtLandingTests : HostileServerTestsBase
{
    [Fact]
    public async Task A_file_saved_over_the_moment_its_download_lands_goes_up_as_a_new_version()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var copy = Path.Combine(local, "Report.pdf");
        var staged = Path.Combine(Path.GetDirectoryName(local)!, "staged-report");
        await File.WriteAllTextAsync(staged, "a new version, made here", Ct);
        File.SetLastWriteTimeUtc(staged, DateTime.UtcNow.AddMinutes(-1));

        // Put in its place the instant it is there, before the watcher can have looked: nothing else is done meanwhile.
        var replacing = Task.Factory.StartNew(
            () =>
            {
                var waited = Stopwatch.StartNew();
                while (!File.Exists(copy))
                {
                    if (waited.Elapsed > TimeSpan.FromSeconds(90))
                    {
                        throw new TimeoutException("The download never landed.");
                    }
                }

                File.Move(staged, copy, overwrite: true);
            },
            Ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        var (fileId, _) = await UploadAsync(service, remote, "Report.pdf", blocks: 1);
        await replacing;

        await Drive.WaitUntilAsync(
            () => Server.Find(fileId)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) == 2 && service.GetState().Status == OverallStatus.UpToDate,
            () => $"the saved file uploaded as a new version; here: {string.Join(", ", Directory.GetFiles(local).Select(Path.GetFileName))}");
        Assert.Equal("a new version, made here", await File.ReadAllTextAsync(copy, Ct));
        var onDrive = Assert.Single(await service.ListDriveAsync(remote, Ct));
        Assert.Equal(("Report.pdf", 24L), (onDrive.Name, onDrive.Size));
        Assert.Equal([copy], Directory.GetFiles(local));
        Assert.Empty(Drive.Proton.Unexpected);
    }
}
