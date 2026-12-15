// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Core.Backend;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// Drive folders listed for the Drive page and the folder pickers: read in the background, item by item, and fetched by
/// the app in pages, so that a folder of any size opens, shows how far it has got, and can be stopped. One reply is never
/// a whole folder, and no call waits for the reading.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The most items one page carries.</summary>
    private const int ListingPageSize = 500;

    /// <summary>The most characters (names and IDs) one page carries: well within what one message may hold.</summary>
    private const int ListingPageChars = 1_000_000;

    /// <summary>How many items are read ahead of what the app has fetched; the reading then waits for the app.</summary>
    internal int ListingReadAhead { get; set; } = 2_000;

    /// <summary>The most items of one folder kept; a folder with more is shown in part, and says so.</summary>
    private const int ListingMostItems = 100_000;

    /// <summary>The longest item ID taken: Proton's are under a hundred characters.</summary>
    private const int LongestId = 256;

    /// <summary>The most listings kept at once; the oldest goes when another starts.</summary>
    private const int MaxListings = 8;

    /// <summary>A listing the app has not asked about for this long is stopped and forgotten (the page was left).</summary>
    private static readonly TimeSpan ListingUnwantedAfter = TimeSpan.FromMinutes(1);

    /// <summary>How often a reading that is far enough ahead looks whether the app has fetched more.</summary>
    private static readonly TimeSpan ListingWaitStep = TimeSpan.FromMilliseconds(200);

    /// <summary>How long the reading waits for the next item before it gives the folder up.</summary>
    internal TimeSpan ListingStallLimit { get; set; } = TimeSpan.FromMinutes(2);

    private readonly Dictionary<int, Listing> _listings = [];
    private int _nextListingId = 1;

    /// <summary>Starts reading a Drive folder and returns at once; its items come with <see cref="ListingPage"/>.</summary>
    public int StartListing(string folderId)
    {
        var browser = Browser();
        Listing listing;
        lock (_lock)
        {
            ForgetUnwantedListings();
            listing = new Listing(_nextListingId++, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
            _listings[listing.Id] = listing;
        }

        var atTop = _backend is { } signedIn && folderId == signedIn.RootFolderId;
        _ = Task.Run(() => ReadListingAsync(browser, token => browser.EnumerateAsync(folderId, token), atTop, inTrash: false, listing));

        return listing.Id;
    }

    /// <summary>Starts reading the Drive's trash and returns at once; its items come with <see cref="ListingPage"/>, as a folder's do.</summary>
    public int StartTrashListing()
    {
        var browser = Browser();
        Listing listing;
        lock (_lock)
        {
            ForgetUnwantedListings();
            listing = new Listing(_nextListingId++, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
            _listings[listing.Id] = listing;

            // What can be deleted for good is what the newest look at the trash showed.
            _listedInTrash.Clear();
            _headerNamedInTrash.Clear();
            _unreadInTrash.Clear();
        }

        _ = Task.Run(() => ReadListingAsync(browser, token => TrashInPlainAsync(browser.EnumerateTrashAsync(token), token), atTop: false, inTrash: true, listing));

        return listing.Id;
    }

    /// <summary>The items read since <paramref name="from"/> (at most a page), and whether that is all.</summary>
    /// <summary>
    /// A Drive item as the app is given it. One place for both ways the app lists a folder (in pages, as the Drive
    /// page does, and whole): the mark for a Proton Doc or Sheet was made in the one the Drive page does not use, so
    /// the page never offered to open one.
    /// </summary>
    public Task<byte[]?> GetThumbnailAsync(string id, CancellationToken cancellationToken) =>
        ImageAsync(id, false, cancellationToken);

    private DriveItemInfo InfoOf(DriveItem item, bool inTrash = false) => new(
        item.Id,
        item.ParentId,
        item.Name,
        item.IsFolder,
        item.Size,
        item.ModifiedUtc,
        item.Held,
        !inTrash && item.IsFolder && IsEncryptedFolderOnDrive(item.Id),
        item.NotEncrypted,
        item.ContentNotOurs,
        item.TrashedUtc,
        item.Location,
        item.Held || Backend.ProtonAccount.ProtonPhotos.Owns(item.Id) ? null : ProtonDocuments.LooksLike(item.Name, item.Size, item.IsFolder), item.SharedEditor, item.Favourite,
        !inTrash && item.IsFolder && IsLockedOnDrive(item.Id), item.NameInPlain, item.PhotoMatch, item.SearchPath);

    public ListingPage ListingPage(int listingId, int from)
    {
        Listing listing;
        lock (_lock)
        {
            listing = _listings.GetValueOrDefault(listingId) ?? throw new ServiceException("That listing has ended. Open the folder again.");
        }

        lock (listing.Gate)
        {
            listing.LastAsked = Stopwatch.GetTimestamp();
            var start = Math.Clamp(from, 0, listing.Items.Count);
            var count = 0;
            var chars = 0;
            while (count < ListingPageSize && start + count < listing.Items.Count)
            {
                var item = listing.Items[start + count];
                chars += item.Id.Length + item.ParentId.Length + item.Name.Length + (item.SearchPath?.Sum(p => p.Name.Length + p.Id.Length + 32) ?? 0);
                if (count > 0 && chars > ListingPageChars)
                {
                    break;
                }

                count++;
            }

            listing.Fetched = Math.Max(listing.Fetched, start + count);
            var done = listing.Finished && start + count == listing.Items.Count;

            return new ListingPage([.. listing.Items.GetRange(start, count)], done, done ? listing.Problem : null, listing.Scanned);
        }
    }

    /// <summary>How many items a listing has read so far; for tests.</summary>
    internal int ListingItemsRead(int listingId)
    {
        Listing listing;
        lock (_lock)
        {
            listing = _listings[listingId];
        }

        lock (listing.Gate)
        {
            return listing.Items.Count;
        }
    }

    /// <summary>Stops a listing (the folder was left) and forgets it.</summary>
    public void StopListing(int listingId)
    {
        Listing? listing;
        lock (_lock)
        {
            _listings.Remove(listingId, out listing);
        }

        listing?.Cancel.Cancel();
    }

    /// <summary>Called under the lock.</summary>
    private void ForgetUnwantedListings()
    {
        var now = Stopwatch.GetTimestamp();
        var unwanted = _listings.Values
            .Where(l => Stopwatch.GetElapsedTime(Volatile.Read(ref l.LastAsked), now) > ListingUnwantedAfter)
            .Concat(_listings.Values.OrderBy(l => l.Id).SkipLast(MaxListings - 1))
            .Distinct()
            .ToList();

        foreach (var listing in unwanted)
        {
            _listings.Remove(listing.Id);
            listing.Cancel.Cancel();
        }
    }

    /// <summary>
    /// Ends every listing and forgets what they read: at sign-out, so that pages of the account before (file names)
    /// can no longer be fetched by a listing's number.
    /// </summary>
    private void ForgetListings()
    {
        List<Listing> gone;
        lock (_lock)
        {
            gone = [.. _listings.Values];
            _listings.Clear();
        }

        foreach (var listing in gone)
        {
            try
            {
                listing.Cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            lock (listing.Gate)
            {
                listing.Items.Clear();
            }
        }
    }

    /// <param name="read">Gives the items to list, one by one.</param>
    /// <param name="atTop">The top of the Drive is being read.</param>
    /// <param name="inTrash">The Drive's trash is being read: its items are remembered as ones that may be deleted for good.</param>
    private async Task ReadListingAsync(IDriveBrowser browser, Func<CancellationToken, IAsyncEnumerable<DriveItem>> read, bool atTop, bool inTrash, Listing listing)
    {
        string? problem = null;
        var token = listing.Cancel.Token;
        var what = inTrash ? "the trash's" : "this folder's";

        DriveItemInfo ToInfo(DriveItem item) => InfoOf(item, inTrash);

        // The top of the Drive is read whole first, then its folders are asked about, then it is given out: which of
        // them are encrypted folders is marked from the start. (It is short: the folders a Drive has at its top.)
        var top = atTop ? new List<DriveItem>() : null;
        var enumerator = read(token).GetAsyncEnumerator(token);
        var stuck = false;
        try
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await enumerator.MoveNextAsync().AsTask().WaitAsync(ListingStallLimit, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    stuck = true;
                    problem = $"The Drive stopped sending {what} items. What came is shown; try again later for the rest.";

                    break;
                }

                if (!more)
                {
                    break;
                }

                var item = enumerator.Current;
                if (ReferenceEquals(item, SearchProgress)) continue;
                if (item.Id.Length > LongestId || item.ParentId.Length > LongestId)
                {
                    // Not an ID Proton gives: left out, as nothing could be done with it. A listing nobody asks about
                    // any more ends here too: a stream of nothing but such items would otherwise keep it reading.
                    if (Stopwatch.GetElapsedTime(Volatile.Read(ref listing.LastAsked)) > ListingUnwantedAfter)
                    {
                        break;
                    }

                    continue;
                }

                if (top is not null)
                {
                    top.Add(item);
                    if (top.Count >= ListingMostItems)
                    {
                        problem = $"This folder has more than {ListingMostItems:N0} items; only the first {ListingMostItems:N0} are shown.";

                        break;
                    }

                    continue;
                }

                if (inTrash)
                {
                    lock (_lock)
                    {
                        // An item that cannot be read is listed as a file, since nothing of it is known: it may as
                        // well be a folder, and is taken for one wherever a folder is the more careful guess.
                        _listedInTrash[item.Id] = new ListedTrash(item.TrashedUtc, item.IsFolder || item.Held);
                        // By the name the Drive has: a file of the user's in an encrypted folder, named so, is
                        // another name there, and marks nothing (fifth review, E12).
                        if (!item.NameInPlain && string.Equals(item.Name, DADrive.Encryption.FolderHeader.FileName, StringComparison.Ordinal))
                        {
                            _headerNamedInTrash[item.Id] = item.ParentId;
                        }
                        else if (item.Held && !item.IsFolder)
                        {
                            // One that cannot be read may be a header too: its name is not known. It is taken for one
                            // by the folder it was in, which Proton gives in plain; with that not known either (empty),
                            // it cannot be told that it is none. (Review of 15 December: such an item, three days in
                            // the trash, was deleted for good with nothing asked.)
                            _headerNamedInTrash[item.Id] = item.ParentId;
                            _unreadInTrash.Add(item.Id);
                        }
                    }
                }

                int count;
                lock (listing.Gate)
                {
                    listing.Items.Add(ToInfo(item));
                    count = listing.Items.Count;
                }

                if (count >= ListingMostItems)
                {
                    problem = inTrash
                        ? $"The trash holds more than {ListingMostItems:N0} items; only the first {ListingMostItems:N0} are shown."
                        : $"This folder has more than {ListingMostItems:N0} items; only the first {ListingMostItems:N0} are shown.";

                    break;
                }

                // Read so far ahead of what the app has fetched, and no further until it fetches more; a listing the app
                // has stopped asking about (the window closed, the page was left) is stopped, whoever forgets to say so.
                while (true)
                {
                    long lastAsked;
                    lock (listing.Gate)
                    {
                        if (listing.Items.Count - listing.Fetched < ListingReadAhead)
                        {
                            break;
                        }

                        lastAsked = listing.LastAsked;
                    }

                    if (Stopwatch.GetElapsedTime(lastAsked) > ListingUnwantedAfter)
                    {
                        await listing.Cancel.CancelAsync().ConfigureAwait(false);
                    }

                    await Task.Delay(ListingWaitStep, token).ConfigureAwait(false);
                }

                if (Stopwatch.GetElapsedTime(Volatile.Read(ref listing.LastAsked)) > ListingUnwantedAfter)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopped: nobody is waiting for it.
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Listing a Drive folder failed: {ExceptionType}", ex.GetType().Name);
            problem = ex is ServiceException ? ex.Message : inTrash ? "The Drive's trash could not be read." : "The Drive folder could not be read.";
        }

        try
        {
            if (top is { Count: > 0 } && !token.IsCancellationRequested)
            {
                try
                {
                    await MarkTopFoldersAsync(browser, [.. top.Where(i => i.IsFolder && !i.Held).Select(i => i.Id)], token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stopped: what was read is given out all the same, unmarked where not learnt.
                }

                lock (listing.Gate)
                {
                    foreach (var item in top)
                    {
                        listing.Items.Add(ToInfo(item));
                    }
                }
            }
        }
        finally
        {
            lock (listing.Gate)
            {
                listing.Finished = true;
                listing.Problem = problem;
            }

            // A read stuck on the network is let go of, not waited for.
            if (!stuck)
            {
                try
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>One Drive folder being read for the app. Its items and state are guarded by locking it.</summary>
    private sealed class Listing(int id, CancellationTokenSource cancel)
    {
        public int Id { get; } = id;

        public Lock Gate { get; } = new();

        public CancellationTokenSource Cancel { get; } = cancel;

        public List<DriveItemInfo> Items { get; } = [];

        public bool Finished { get; set; }

        public string? Problem { get; set; }

        public long LastAsked = Stopwatch.GetTimestamp();

        /// <summary>How many items the app has fetched, from the start.</summary>
        public int Fetched { get; set; }
        public volatile int Scanned;
    }
}
