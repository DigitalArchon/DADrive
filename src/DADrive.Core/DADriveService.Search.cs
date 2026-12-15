// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    private string? ComputerRoot(string id) => (Browser() as ProtonDriveBrowser)?.ComputerRoot(id);
    private string? ComputerShare(string id) => (Browser() as ProtonDriveBrowser)?.ComputerShare(id);

    public Task<string> RegisterComputerAsync(string name, CancellationToken token)
    {
        ThrowIfBadName(name);
        ThrowIfHeaderName(name);
        ThrowIfClockHeld();
        return Changing(b => b is ProtonDriveBrowser proton ? proton.RegisterAsync(name, token)
            : throw new ServiceException("Computers needs a Proton Drive account."), token);
    }

    public int StartSearch(string query)
    {
        var browser = Browser();
        var root = DriveRoot();
        query = query.Trim();
        if (query.Length is 0 or > 255) throw new ServiceException("Enter part of a name, up to 255 characters.");
        Listing listing;
        lock (_lock)
        {
            ForgetUnwantedListings();
            listing = new Listing(_nextListingId++, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
            _listings[listing.Id] = listing;
        }
        _ = Task.Run(() => ReadListingAsync(browser, token => SearchAsync(browser, root, query, listing, token), false, false, listing));
        return listing.Id;
    }

    private static readonly DriveItem SearchProgress = new("", "", "", false, null, null);

    // Match decrypted names locally. Never send the search term to Proton or save a plaintext index.
    private async IAsyncEnumerable<DriveItem> SearchAsync(IDriveBrowser browser, string root, string query, Listing listing,
        [EnumeratorCancellation] CancellationToken token)
    {
        const string shared = "shared-with-me";
        var queue = new Queue<DrivePlaceInfo[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Start(string id, string name) { seen.Add(id); queue.Enqueue([new(id, name)]); }
        Start(root, "My files");
        if (browser is ProtonDriveBrowser)
        {
            Start(Methods.Computers, "Computers");
            Start(shared, "Shared with me");
            Start(PhotosIds.Timeline, "Photos");
            Start(PhotosIds.Albums, "Albums");
        }
        var missed = 0;
        var scanned = 0;
        var hits = 0;
        while (queue.TryDequeue(out var path))
        {
            // Advancing through empty folders or a long stretch without a hit is still progress.
            yield return SearchProgress;
            var folder = path[^1].Id;
            if (IsLockedOnDrive(folder)) { missed++; continue; }
            await using var scan = Children(folder, token).GetAsyncEnumerator(token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref listing.LastAsked)) > ListingUnwantedAfter) yield break;
                try
                {
                    if (!await scan.MoveNextAsync().ConfigureAwait(false)) break;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    missed++;
                    break;
                }
                if (++scanned > 1000000) throw new ServiceException("Search reached one million items. Results are partial.");
                listing.Scanned = scanned;
                if (scanned % 100 == 0) yield return SearchProgress;
                var item = scan.Current;
                if (item.Held || item.Id.Length > LongestId || item.Name.Length > 1024) { missed++; continue; }
                if (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    yield return item with { SearchPath = path };
                    if (++hits >= 5000) throw new ServiceException("Showing the first 5,000 matches. Try a more specific name.");
                }
                if (!item.IsFolder || folder == PhotosIds.Albums || !seen.Add(item.Id)) continue;
                if (IsLockedOnDrive(item.Id) || item.NotEncrypted || path.Length >= 64 ||
                    seen.Count > 50000 || path.Sum(p => p.Name.Length + p.Id.Length) > 8192) { missed++; continue; }
                queue.Enqueue([.. path, new DrivePlaceInfo(item.Id, item.Name)]);
            }
        }
        if (missed != 0) throw new ServiceException($"Partial results. Could not check {missed:N0} locked, unreadable or skipped items or locations.");

        async IAsyncEnumerable<DriveItem> Children(string id, [EnumeratorCancellation] CancellationToken ct)
        {
            if (id == shared)
            {
                foreach (var child in await browser.SharedWithMeAsync(ct).ConfigureAwait(false)) yield return child;
                yield break;
            }
            if (id == root)
            {
                var folders = new List<string>();
                await foreach (var child in browser.EnumerateAsync(id, ct).ConfigureAwait(false))
                {
                    if (child.IsFolder && !child.Held) folders.Add(child.Id);
                    if (folders.Count >= ListingMostItems) throw new ServiceException("Too many top folders.");
                    yield return child;
                }
                await MarkTopFoldersAsync(browser, folders, ct).ConfigureAwait(false);
                yield break;
            }
            await foreach (var child in browser.EnumerateAsync(id, ct).ConfigureAwait(false)) yield return child;
        }
    }
}
