// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>
/// Reads a Drive folder through the service a page at a time, as its items come: a folder of any size opens, shows how far
/// it has got, and can be stopped. No call waits for the reading itself.
/// </summary>
public static class DriveListing
{
    /// <summary>How long to wait before asking again when nothing new had come.</summary>
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(300);

    /// <param name="onItems">Given each batch of items as it comes, on the caller's thread.</param>
    /// <returns>Why the reading stopped short, or null if the whole folder was read.</returns>
    /// <exception cref="OperationCanceledException">Stopped through <paramref name="cancellationToken"/>.</exception>
    public static Task<string?> ReadAsync(IServiceClient service, string folderId, Action<IReadOnlyList<DriveItemInfo>> onItems, CancellationToken cancellationToken) =>
        ReadAsync(service, () => service.CallAsync<int>(Methods.StartListing, new RemoteIdRequest(folderId)), onItems, cancellationToken);

    public static Task<string?> SearchAsync(IServiceClient service, string query, Action<IReadOnlyList<DriveItemInfo>> onItems, CancellationToken token, Action<int> progress) =>
        ReadAsync(service, () => service.CallAsync<int>(Methods.StartSearch, new RemoteIdRequest(query), cancellationToken: token), onItems, token, progress);

    /// <summary>Reads the Drive's trash the same way: the items that were moved there, as they come.</summary>
    public static Task<string?> ReadTrashAsync(IServiceClient service, Action<IReadOnlyList<DriveItemInfo>> onItems, CancellationToken cancellationToken) =>
        ReadAsync(service, () => service.CallAsync<int>(Methods.StartTrashListing), onItems, cancellationToken);

    private static async Task<string?> ReadAsync(IServiceClient service, Func<Task<int>> start, Action<IReadOnlyList<DriveItemInfo>> onItems, CancellationToken cancellationToken, Action<int>? progress = null)
    {
        var listing = await start();
        var finished = false;
        try
        {
            var from = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await service.CallAsync<ListingPage>(Methods.ListingPage, new ListingPageRequest(listing, from), cancellationToken: cancellationToken)
                    ?? throw new ServiceException("The listing was not understood");

                if (page.Items.Count > 0)
                {
                    from += page.Items.Count;
                    onItems(page.Items);
                }

                progress?.Invoke(page.Scanned);
                if (page.Done)
                {
                    finished = true;

                    return page.Problem;
                }

                if (page.Items.Count == 0)
                {
                    await Task.Delay(Idle, cancellationToken);
                }
            }
        }
        finally
        {
            if (!finished)
            {
                // The folder was left: the service stops reading it. Nothing waits for that.
                _ = StopAsync(service, listing);
            }
        }
    }

    private static async Task StopAsync(IServiceClient service, int listing)
    {
        try
        {
            await service.CallAsync(Methods.StopListing, new ListingIdRequest(listing), TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            // It ends on its own once nobody asks about it.
        }
    }
}
