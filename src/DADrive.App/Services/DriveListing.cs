// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>
/// Reads a Drive folder through the service a page at a time, as its items come: a folder of any size opens, shows how far
/// it has got, and can be stopped. No call waits for the reading itself.
/// </summary>
public static class DriveListing
{
    /// <summary>
    /// How long the page waits before asking again after a page with nothing in it. The service holds a request until
    /// items come (a second at most), so an empty page means the Drive is slow and the asking can go on at once; this
    /// only keeps a service that answers at once from being asked in a tight loop. (It was 300 ms, and the service
    /// answered at once: a folder showed up to that much after the service had it.)
    /// </summary>
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(20);

    /// <param name="onItems">Given each batch of items as it comes, on the caller's thread.</param>
    /// <returns>Why the reading stopped short, or null if the whole folder was read.</returns>
    /// <exception cref="OperationCanceledException">Stopped through <paramref name="cancellationToken"/>.</exception>
    public static Task<string?> ReadAsync(IServiceClient service, string folderId, Action<IReadOnlyList<DriveItemInfo>> onItems, CancellationToken cancellationToken) =>
        ReadAsync(service, () => service.CallAsync<int>(Methods.StartListing, new RemoteIdRequest(folderId)), onItems, cancellationToken);

    /// <summary>Reads the Drive's trash the same way: the items that were moved there, as they come.</summary>
    public static Task<string?> ReadTrashAsync(IServiceClient service, Action<IReadOnlyList<DriveItemInfo>> onItems, CancellationToken cancellationToken) =>
        ReadAsync(service, () => service.CallAsync<int>(Methods.StartTrashListing), onItems, cancellationToken);

    private static async Task<string?> ReadAsync(IServiceClient service, Func<Task<int>> start, Action<IReadOnlyList<DriveItemInfo>> onItems, CancellationToken cancellationToken)
    {
        var listing = await start();
        try
        {
            var from = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await service.CallAsync<ListingPage>(Methods.ListingPage, new ListingPageRequest(listing, from), cancellationToken: cancellationToken)
                    ?? throw new ServiceException("The listing was not understood");
                cancellationToken.ThrowIfCancellationRequested();

                if (page.Items.Count > 0)
                {
                    from += page.Items.Count;
                    onItems(page.Items);
                }

                if (page.Done)
                {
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
            // The page owns its rows now. Drop the daemon's copy even after a complete listing.
            _ = StopAsync(service, listing);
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
