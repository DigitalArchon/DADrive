// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A request for a page of a folder's items waits for them: it was answered at once, empty, and the app asked again a
/// third of a second later, so that every folder opened showed up to that much after the service had it, and was marked
/// whole up to that much later again (review of 16 December). It is answered as soon as items come, or the reading
/// ends, or a second has passed.
/// </summary>
public sealed class ListingWaitTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private async Task<(DADriveService Service, string Folder)> FolderAsync(params string[] names)
    {
        var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Papers", Ct);
        foreach (var name in names)
        {
            await service.CreateDriveFolderAsync(folder, name, Ct);
        }

        return (service, folder);
    }

    private static string Children(string folder) => $"/folders/{folder}/children";

    [Fact]
    public async Task A_page_asked_for_before_the_items_came_is_answered_as_soon_as_they_do()
    {
        var (service, folder) = await FolderAsync("a", "b", "c");
        await using var _ = service;
        service.ListingPageWait = TimeSpan.FromSeconds(30);

        // The Drive answers after a moment: the page is not answered empty, but with the items, once they come.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.Contains(Children(folder), StringComparison.Ordinal) ? release.Task : null;
        var listing = service.StartListing(folder);
        var asked = service.ListingPageAsync(listing, 0, Ct);
        await Task.Delay(200, Ct);
        Assert.False(asked.IsCompleted, "answered before the Drive gave anything");

        var timer = Stopwatch.StartNew();
        release.SetResult();
        var page = await asked.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _drive.Proton.HoldAnswer = null;
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"answered {timer.Elapsed} after the items came");
        var items = page.Items.Select(i => i.Name).ToList();

        // Read to its end: what was not in the first page comes with the next, and the last one says it is done.
        while (!page.Done)
        {
            page = await service.ListingPageAsync(listing, items.Count, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            items.AddRange(page.Items.Select(i => i.Name));
        }

        Assert.Equal(["a", "b", "c"], items.Order(StringComparer.Ordinal));
        Assert.Null(page.Problem);
    }

    [Fact]
    public async Task With_nothing_coming_a_page_is_answered_empty_after_the_wait_and_at_once_when_given_up()
    {
        var (service, folder) = await FolderAsync("a");
        await using var _ = service;
        service.ListingPageWait = TimeSpan.FromMilliseconds(300);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.Contains(Children(folder), StringComparison.Ordinal) ? never.Task : null;
        try
        {
            var listing = service.StartListing(folder);
            var timer = Stopwatch.StartNew();
            var empty = await service.ListingPageAsync(listing, 0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.True(timer.Elapsed >= TimeSpan.FromMilliseconds(250), $"answered after {timer.Elapsed}, without waiting");
            Assert.Equal((0, false), (empty.Items.Count, empty.Done));

            // The app gives the request up (the folder was left): it ends at once, not at the end of its wait.
            service.ListingPageWait = TimeSpan.FromMinutes(5);
            using var left = new CancellationTokenSource();
            var waiting = service.ListingPageAsync(listing, 0, left.Token);
            await left.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            never.TrySetResult();
        }
    }

    /// <summary>
    /// Review of 16 December: a read from the Drive given up as stalled kept running with a cancellation that no longer
    /// reached it, so that stopping the listing (as the app does once it has its items, or leaves the page) or ending
    /// the service did not stop the request.
    /// </summary>
    [Fact]
    public async Task A_read_given_up_as_stalled_is_still_stopped_when_its_listing_is()
    {
        var (service, folder) = await FolderAsync("a");
        await using var _ = service;
        service.ListingStallLimit = TimeSpan.FromMilliseconds(300);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.Contains(Children(folder), StringComparison.Ordinal) ? never.Task : null;
        bool Stopped() => _drive.Proton.StoppedWhileHeld.Any(path => path.Contains(Children(folder), StringComparison.Ordinal));
        try
        {
            var listing = service.StartListing(folder);
            ListingPage page;
            do
            {
                page = await service.ListingPageAsync(listing, 0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
            while (!page.Done);

            Assert.Contains("stopped sending", page.Problem, StringComparison.Ordinal);
            Assert.False(Stopped(), "the read was stopped when it was given up, before the listing was");

            // Stopped with its listing, the read ends at once. Left to itself, Proton's code ends it after half a minute
            // (its limit for a request), which the harness's own wait would take for the stop.
            service.StopListing(listing);
            var stopping = Stopwatch.StartNew();
            while (!Stopped())
            {
                Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(10), "the read went on after its listing was stopped");
                await Task.Delay(20, Ct);
            }
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            never.TrySetResult();
        }
    }

    [Fact]
    public async Task A_page_of_a_listing_that_ended_with_nothing_is_answered_done_at_once()
    {
        var (service, folder) = await FolderAsync();
        await using var _ = service;
        service.ListingPageWait = TimeSpan.FromMinutes(5);
        var listing = service.StartListing(folder);
        var page = await service.ListingPageAsync(listing, 0, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal((0, true), (page.Items.Count, page.Done));
    }
}
