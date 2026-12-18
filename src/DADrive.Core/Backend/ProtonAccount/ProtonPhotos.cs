// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using DADrive.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Sdk;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;
using Proton.Drive.Sdk.Sync.Client.FileUploading;
using Proton.Sdk;
using Proton.Sdk.Api;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Proton Photos: the photo timeline, favourites and albums of the account's Photos volume, read as Proton's apps read
/// them, and changed through Proton's SDK (its <see cref="ProtonPhotosClient"/>). On the Drive page they are folders and
/// files of their own, by IDs no Drive item has (see <see cref="Owns"/>), so that listing, previews and downloads,
/// albums downloaded whole included, go the way the Drive's do.
/// </summary>
/// <remarks>
/// <para>
/// The lists (the timeline, the albums, an album's photos) are paged by DA Drive itself, with the requests Proton's
/// JavaScript SDK sends, and an end that does not rest on the server: its C# SDK ends the timeline at the first page
/// that is not exactly 500 long, and the server's page size is its own to change. Each item is then read and checked
/// through the SDK, in batches, one by one where a batch fails over one item: an item that does not check out is shown
/// as unreadable, and nothing of it is downloaded.
/// </para>
/// <para>
/// Reading never makes a Photos volume (the SDK's timeline does, for an account with none): an account without one has
/// no photos to show. The first import, or the first album, makes it, as Proton's apps do.
/// </para>
/// </remarks>
internal sealed class ProtonPhotos(ProtonApi api)
{
    public const string TimelineId = PhotosIds.Timeline;
    public const string FavouritesId = PhotosIds.Favourites;
    public const string AlbumsId = PhotosIds.Albums;
    public const string PhotoPrefix = PhotosIds.PhotoPrefix;
    public const string AlbumPrefix = PhotosIds.AlbumPrefix;

    /// <summary>Items asked for in one request (Proton's clients ask for up to 100).</summary>
    private const int Batch = 50;

    /// <summary>The most photos one list is read to: far past any account's, and an end the server cannot move.</summary>
    private const int MostListed = 1_000_000;

    private const int LongestId = 256;

    private string? _volumeId;

    private ILogger Log => api.Services.GetService<ILoggerFactory>()?.CreateLogger("Photos") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <summary>Whether an ID is of Photos (a list, an album or a photo) rather than of the Drive.</summary>
    public static bool Owns(string id) =>
        id.StartsWith("photos:", StringComparison.Ordinal) || id.StartsWith(PhotoPrefix, StringComparison.Ordinal) || id.StartsWith(AlbumPrefix, StringComparison.Ordinal);

    private ProtonPhotosClient Client() => api.Services.GetRequiredService<ISdkPhotosClientFactory>().GetOrCreatePhotosClient();

    private ProtonDriveClient DriveClient() => api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient();

    /// <summary>The Photos volume, or null if the account has none yet (never made by reading).</summary>
    public async Task<string?> VolumeAsync(CancellationToken cancellationToken)
    {
        if (_volumeId is { } known)
        {
            return known;
        }

        using var answer = await SendAsync(HttpMethod.Get, "v2/shares/photos", "your Photos", cancellationToken, missingIsNull: true).ConfigureAwait(false);
        if (answer is null)
        {
            return null;
        }

        var volume = answer.RootElement.TryGetProperty("Volume", out var v) ? Text(v, "VolumeID") : null;
        _volumeId = Id(volume);

        return _volumeId;
    }

    // --- Lists.

    public async IAsyncEnumerable<DriveItem> EnumerateAsync(string id, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (await VolumeAsync(cancellationToken).ConfigureAwait(false) is not { } volume)
        {
            yield break;
        }

        IAsyncEnumerable<(string LinkId, DateTime? Captured, bool Favourite)> listed = id switch
        {
            TimelineId => TimelineAsync(volume, favouritesOnly: false, cancellationToken),
            FavouritesId => TimelineAsync(volume, favouritesOnly: true, cancellationToken),
            AlbumsId => AlbumIdsAsync(volume, cancellationToken),
            _ when id.StartsWith(AlbumPrefix, StringComparison.Ordinal) => AlbumPhotosAsync(volume, LinkOf(id, AlbumPrefix), cancellationToken),
            _ => throw new ServiceException("That is not one of your Photos' lists."),
        };

        // Read in batches, and at the end of each page of the list whatever has gathered: favourites are found among the
        // whole timeline where Proton does not pick them out itself, and a few of them in a large library waited for
        // fifty, or for the timeline's end, before the first was shown (review of 12 December).
        var batch = new List<(string LinkId, DateTime? Captured, bool Favourite)>(Batch);
        await foreach (var entry in listed.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (entry.LinkId.Length > 0)
            {
                batch.Add(entry);
            }

            if (batch.Count == Batch || (entry.LinkId.Length == 0 && batch.Count > 0))
            {
                foreach (var item in await ReadAsync(volume, id, batch, cancellationToken).ConfigureAwait(false))
                {
                    yield return item;
                }

                batch.Clear();
            }
        }

        foreach (var item in await ReadAsync(volume, id, batch, cancellationToken).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    /// <summary>
    /// The timeline, newest first, as Proton's JavaScript SDK reads it (<c>volumes/{volume}/photos</c>, paged by the last
    /// item of the page before): to an empty page, or one that brings nothing new. After each page comes an entry with
    /// no ID, which says the page is over.
    /// </summary>
    /// <remarks>
    /// The favourites are asked for as such (<c>Tag=0</c>, a parameter of this request in the API description Proton
    /// publishes with its JavaScript SDK, which its web app's favourites use), so that Proton sends only them. Not
    /// relied on: each photo's own tags are still looked at, so a server that sends everything gives the same list,
    /// later; and one that refuses the parameter is asked again without it. The log says which it was, in numbers
    /// only: how many photos the first page held and how many of them were favourites, or that it was refused. Proton's
    /// server takes it (the test account, 12 December 2026: of two photos, the page held none before one was marked a
    /// favourite, and that one after).
    /// </remarks>
    private async IAsyncEnumerable<(string, DateTime?, bool)> TimelineAsync(string volume, bool favouritesOnly, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? last = null;
        var asFavourites = favouritesOnly;
        while (seen.Count < MostListed)
        {
            var query = new List<string>(2);
            if (last is not null)
            {
                query.Add($"PreviousPageLastLinkID={Escape(last)}");
            }

            if (asFavourites)
            {
                query.Add($"Tag={(int)PhotoTag.Favorite}");
            }

            var path = $"volumes/{Escape(volume)}/photos" + (query.Count == 0 ? "" : "?" + string.Join('&', query));
            using var page = await SendAsync(HttpMethod.Get, path, "your photo timeline", cancellationToken, refusedIsNull: asFavourites && last is null).ConfigureAwait(false);
            if (page is null)
            {
                // The parameter refused, before anything was read: the whole timeline, picked from here.
                asFavourites = false;
                Log.LogInformation("Favourites: Proton refused to be asked for them alone; the whole timeline is read for them");

                continue;
            }

            var fresh = 0;
            var favourites = 0;
            if (page.RootElement.TryGetProperty("Photos", out var photos) && photos.ValueKind == JsonValueKind.Array)
            {
                foreach (var photo in photos.EnumerateArray())
                {
                    if (Text(photo, "LinkID") is not { Length: > 0 and <= LongestId } linkId || !seen.Add(linkId))
                    {
                        continue;
                    }

                    fresh++;
                    last = linkId;
                    var favourite = photo.TryGetProperty("Tags", out var tags) && tags.ValueKind == JsonValueKind.Array
                        && tags.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var tag) && tag == (int)PhotoTag.Favorite);
                    if (favourite)
                    {
                        favourites++;
                    }

                    if (!favouritesOnly || favourite)
                    {
                        yield return (linkId, Time(photo, "CaptureTime"), favourite);
                    }
                }
            }

            if (favouritesOnly && seen.Count == fresh)
            {
                // The first page: whether Proton sent the favourites alone, as asked, or everything.
                Log.LogInformation(
                    "Favourites: the first page held {Photos} photos, {Favourites} of them favourites ({How})",
                    fresh, favourites, asFavourites ? "asked for alone" : "the whole timeline");
            }

            if (fresh == 0)
            {
                yield break;
            }

            yield return ("", null, false);
        }
    }

    /// <summary>The user's own albums (<c>photos/volumes/{volume}/albums</c>, paged by anchor), as Proton's apps list them.</summary>
    private async IAsyncEnumerable<(string, DateTime?, bool)> AlbumIdsAsync(string volume, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var (linkId, _) in AnchoredAsync($"photos/volumes/{Escape(volume)}/albums", "Albums", "your albums", cancellationToken).ConfigureAwait(false))
        {
            yield return (linkId, null, false);
        }
    }

    /// <summary>An album's photos, newest first, as Proton's apps list them.</summary>
    private async IAsyncEnumerable<(string, DateTime?, bool)> AlbumPhotosAsync(string volume, string album, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var (linkId, captured) in AnchoredAsync($"photos/volumes/{Escape(volume)}/albums/{Escape(album)}/children?Sort=Captured&Desc=1", "Photos", "the album", cancellationToken).ConfigureAwait(false))
        {
            yield return (linkId, captured, false);
        }
    }

    /// <summary>A list paged by anchor. A stalled listing must not finish an album download as if it were complete.</summary>
    private async IAsyncEnumerable<(string LinkId, DateTime? Captured)> AnchoredAsync(string path, string field, string what, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? anchor = null;
        while (seen.Count < MostListed)
        {
            var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            using var page = await SendAsync(HttpMethod.Get, anchor is null ? path : $"{path}{separator}AnchorID={Escape(anchor)}", what, cancellationToken).ConfigureAwait(false);
            var root = page!.RootElement;
            var fresh = 0;
            if (!root.TryGetProperty(field, out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                throw new ServiceException($"Proton did not give the list for {what}.");
            }

            foreach (var entry in entries.EnumerateArray())
            {
                var linkId = Text(entry, "LinkID") is { Length: > 0 and <= LongestId } listed && listed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=')
                    ? listed
                    : throw new ServiceException($"Proton's list for {what} could not be read.");
                if (seen.Add(linkId))
                {
                    fresh++;
                    yield return (linkId, Time(entry, "CaptureTime"));
                }
            }

            // No word on more is the list's end; a word that is neither yes nor no is a list not to be read.
            var goesOn = root.TryGetProperty("More", out var more) && more.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null => false,
                _ => throw new ServiceException($"Proton's list for {what} could not be read."),
            };
            if (!goesOn)
            {
                yield break;
            }

            if (fresh == 0 || Text(root, "AnchorID") is not { Length: > 0 and <= LongestId } next || next == anchor)
            {
                throw new ServiceException($"Proton said there was more in {what} but did not give the rest of the list.");
            }

            anchor = next;
        }

        throw new ServiceException($"There are more items in {what} than DA Drive can list.");
    }

    /// <summary>
    /// The items of a batch, read and checked through Proton's SDK; one by one where the batch fails over one of them,
    /// so that one that does not check out shows as unreadable and the rest as they are.
    /// </summary>
    private async Task<List<DriveItem>> ReadAsync(string volume, string listId, List<(string LinkId, DateTime? Captured, bool Favourite)> batch, CancellationToken cancellationToken)
    {
        var read = new List<DriveItem>(batch.Count);
        if (batch.Count == 0)
        {
            return read;
        }

        var client = Client();
        var byLink = batch.ToDictionary(entry => entry.LinkId, StringComparer.Ordinal);
        try
        {
            // In the list's own order (newest first): the SDK answers a batch in its own.
            var found = new Dictionary<string, DriveItem>(StringComparer.Ordinal);
            var uids = batch.Select(entry => Uid(volume, entry.LinkId)).ToList();
            await foreach (var node in client.EnumerateNodesAsync(uids.ToAsyncEnumerable(), cancellationToken).ConfigureAwait(false))
            {
                var link = Parts(node.Uid.ToString()).Link;
                if (byLink.TryGetValue(link, out var entry) && Item(node, listId, entry) is { } item)
                {
                    found[link] = item;
                }
            }

            read.AddRange(batch.Select(entry => found.GetValueOrDefault(entry.LinkId) ?? Unreadable(entry)));

            return read;
        }
        catch (Exception ex) when (IsOfOneItem(ex))
        {
            read.Clear();
        }

        foreach (var entry in batch)
        {
            try
            {
                var node = await client.GetNodeAsync(Uid(volume, entry.LinkId), cancellationToken).ConfigureAwait(false);
                read.Add(node is null ? Unreadable(entry) : Item(node, listId, entry) ?? Unreadable(entry));
            }
            catch (Exception ex) when (IsOfOneItem(ex))
            {
                read.Add(Unreadable(entry));
            }
        }

        return read;

        DriveItem Unreadable((string LinkId, DateTime? Captured, bool Favourite) entry)
        {
            var album = listId == AlbumsId;
            return new DriveItem((album ? AlbumPrefix : PhotoPrefix) + entry.LinkId, listId, "Unreadable item", album, null, entry.Captured, Held: true);
        }
    }

    // A session-local equality hint for reviewing possible duplicates. Never expose the digest itself
    // to the desktop, or rely on it to discard a file, skip an import or authenticate bytes.
    private readonly byte[] _matchKey = RandomNumberGenerator.GetBytes(32);

    private DriveItem? Item(Node node, string listId, (string LinkId, DateTime? Captured, bool Favourite) entry)
    {
        var name = node.Name.TryGetValue(out var plain) ? plain : null;
        if (listId == AlbumsId)
        {
            return node is FolderNode ? new DriveItem(AlbumPrefix + entry.LinkId, listId, name ?? "Unreadable album", true, null, (node as AlbumNode)?.LastActivityTime, Held: name is null) : null;
        }

        if (node is not FileNode file)
        {
            return null;
        }

        var captured = (node as PhotoNode)?.CaptureTime ?? entry.Captured ?? file.ActiveRevision.ClaimedModificationTime;
        var favourite = entry.Favourite || (node as PhotoNode)?.Tags.Contains(PhotoTag.Favorite) == true;

        var match = name is not null && file.ActiveRevision is
            { ClaimedSize: > 0, ClaimedDigests: { Sha1: { Length: 20 } digest } }
            ? Convert.ToHexString(HMACSHA256.HashData(_matchKey, digest.Span).AsSpan(0, 16))
            : null;

        return new DriveItem(PhotoPrefix + entry.LinkId, listId, name ?? "Unreadable photo", false, file.ActiveRevision.ClaimedSize, captured?.ToUniversalTime(), Held: name is null, RevisionId: file.ActiveRevision.Uid.ToString(), Favourite: favourite, PhotoMatch: match);
    }

    /// <summary>A failure that is about an item (it cannot be decrypted, or verified), not about reaching Proton.</summary>
    private static bool IsOfOneItem(Exception exception) =>
        exception is not (OperationCanceledException or HttpRequestException or TimeoutException or ProtonApiException or IOException or ServiceException);

    // --- One photo.

    internal async Task<string?> VideoRevisionAsync(NodeUid uid, CancellationToken token) =>
        (await Client().GetNodeAsync(uid, token).ConfigureAwait(false) as FileNode)?.ActiveRevision.Uid.ToString();

    public async Task<NodeUid> PhotoUidAsync(string id, CancellationToken cancellationToken) =>
        Uid(await VolumeAsync(cancellationToken).ConfigureAwait(false) ?? throw new ServiceException("You have no photos yet."), LinkOf(id, PhotoPrefix));

    private async Task<NodeUid> AlbumUidAsync(string id, CancellationToken cancellationToken) =>
        Uid(await VolumeAsync(cancellationToken).ConfigureAwait(false) ?? throw new ServiceException("You have no albums yet."), LinkOf(id, AlbumPrefix));

    /// <summary>A node's ID as Proton's SDK has it: "volume~link".</summary>
    private static NodeUid Uid(string volume, string link) => NodeUid.Parse($"{volume}~{link}");

    /// <summary>The volume and link of a node's or a revision's ID ("volume~link", or "volume~link~revision").</summary>
    private static (string Volume, string Link) Parts(string uid)
    {
        var parts = uid.Split('~');
        return parts.Length >= 2 ? (parts[0], parts[1]) : throw new InvalidDataException("Not a node's ID");
    }

    /// <summary>A photo's thumbnail, after its version's signed list of blocks and its encrypted content are checked; null if it has none.</summary>
    public async Task<byte[]?> ThumbnailAsync(string id, CancellationToken cancellationToken) =>
        await DriveClient().GetVerifiedThumbnailAsync(await PhotoUidAsync(id, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    /// <summary>A photo downloaded to a new file, checked as any download from the Drive page (see <see cref="IDriveBrowser.DownloadAsync"/>).</summary>
    public async Task<string> DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? onNamed)
    {
        var client = Client();
        var uid = await PhotoUidAsync(id, cancellationToken).ConfigureAwait(false);
        if (await client.GetNodeAsync(uid, cancellationToken).ConfigureAwait(false) is not FileNode file)
        {
            throw new ServiceException("That photo is not there any more.");
        }

        var revision = file.ActiveRevision;
        var size = revision.ClaimedSize ?? -1;
        var temporary = DownloadTemporary.For(localFilePath);
        var created = false;
        var named = false;
        try
        {
            string digest;
            using var downloader = await client.GetPhotosDownloaderAsync(uid, cancellationToken).ConfigureAwait(false);
            await using (var destination = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous }))
            {
                created = true;
                var room = DiskRoom.For(temporary);
                Sha1WriteStream.ThrowIfNoRoomFor(size, room);
                (progress as IFileProgress)?.StartFile(size);
                using var written = new Sha1WriteStream(destination, Sha1WriteStream.AtMostFor(size), room);
                await using (var controller = downloader.DownloadToStream(written, (done, total) => progress?.Report(total is > 0 ? Math.Clamp((double)done / total.Value, 0, 0.999) : 0), cancellationToken))
                {
                    if (TransferPause.ForFile(size, progress) is { } pause)
                    {
                        await pause.WaitForCompletionAsync(() => controller.Completion, () => controller.IsPaused,
                            controller.Pause, controller.Resume, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await controller.Completion.ConfigureAwait(false);
                    }
                    if (controller.GetIsDownloadCompleteWithVerificationIssue())
                    {
                        throw new ServiceException("What came of this photo could not be checked as it should be (its signature did not verify), so it was not kept.");
                    }
                }

                var sha1 = written.Digest();
                digest = Convert.ToHexStringLower(sha1);
                // Whenever the uploader signed one: not only where the server's own, unsigned "checksum verified" flag says so,
                // which a server could leave out to skip this (security review of 18 December).
                if (revision.ClaimedDigests is { Sha1: { } signed } && !Sha1WriteStream.Matches(sha1, signed))
                {
                    throw new ServiceException("The content that came is not what was signed for this photo, so it was not kept.");
                }

                progress?.Report(1); // The signed content is here. Allow the disk time to finish a large video.
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }

            if (revision.ClaimedModificationTime is { } modified)
            {
                File.SetLastWriteTimeUtc(temporary, modified.ToUniversalTime());
            }

            cancellationToken.ThrowIfCancellationRequested();
            DownloadTemporary.GiveName(temporary, localFilePath, () =>
            {
                named = true;
                onNamed?.Invoke(digest);
            });
            progress?.Report(1);

            return digest;
        }
        finally
        {
            if (created && !named)
            {
                File.Delete(temporary);
            }
        }
    }

    // --- Changes.

    /// <summary>Marks photos as favourites, or not, as Proton's apps do (the favourite request, and removing the tag).</summary>
    public async Task<IReadOnlyList<string>> SetFavouriteAsync(IReadOnlyList<string> ids, bool favourite, CancellationToken cancellationToken)
    {
        var updates = new List<PhotoTagsUpdate>(ids.Count);
        foreach (var id in ids)
        {
            var uid = await PhotoUidAsync(id, cancellationToken).ConfigureAwait(false);
            updates.Add(new PhotoTagsUpdate { NodeUid = uid, TagsToAdd = favourite ? [PhotoTag.Favorite] : [], TagsToRemove = favourite ? [] : [PhotoTag.Favorite] });
        }

        var failed = new List<string>();
        await foreach (var result in Client().UpdatePhotosAsync(updates, cancellationToken).ConfigureAwait(false))
        {
            if (result.Result.TryGetError(out _))
            {
                failed.Add(PhotoPrefix + Parts(result.NodeUid.ToString()).Link);
            }
        }

        return failed;
    }

    /// <summary>A new album, at the top of Photos (which this makes, for an account that has none yet).</summary>
    public async Task<string> CreateAlbumAsync(string name, CancellationToken cancellationToken)
    {
        var album = await Client().CreateAlbumAsync(name, cancellationToken).ConfigureAwait(false);
        var (volume, link) = Parts(album.Uid.ToString());
        _volumeId ??= volume;

        return AlbumPrefix + link;
    }

    public async Task RenameAlbumAsync(string id, string name, CancellationToken cancellationToken) =>
        await Client().UpdateAlbumAsync(await AlbumUidAsync(id, cancellationToken).ConfigureAwait(false), name, null, cancellationToken).ConfigureAwait(false);

    /// <summary>Deletes an album; its photos stay in the timeline (Proton deletes none that are only in the album: they are saved to the timeline first).</summary>
    public async Task DeleteAlbumAsync(string id, CancellationToken cancellationToken) =>
        await Client().DeleteAlbumAsync(await AlbumUidAsync(id, cancellationToken).ConfigureAwait(false), force: true, saveToTimeline: true, cancellationToken).ConfigureAwait(false);

    /// <summary>Puts photos into an album; answers with those that could not be.</summary>
    public async Task<IReadOnlyList<string>> AddToAlbumAsync(string albumId, IReadOnlyList<string> photoIds, CancellationToken cancellationToken)
    {
        var album = await AlbumUidAsync(albumId, cancellationToken).ConfigureAwait(false);
        var photos = new List<NodeUid>(photoIds.Count);
        foreach (var id in photoIds)
        {
            photos.Add(await PhotoUidAsync(id, cancellationToken).ConfigureAwait(false));
        }

        return await FailedAsync(Client().AddPhotosToAlbumAsync(album, photos, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Takes photos out of an album (they stay in the timeline); answers with those that could not be.</summary>
    public async Task<IReadOnlyList<string>> RemoveFromAlbumAsync(string albumId, IReadOnlyList<string> photoIds, CancellationToken cancellationToken)
    {
        var album = await AlbumUidAsync(albumId, cancellationToken).ConfigureAwait(false);
        var photos = new List<NodeUid>(photoIds.Count);
        foreach (var id in photoIds)
        {
            photos.Add(await PhotoUidAsync(id, cancellationToken).ConfigureAwait(false));
        }

        return await FailedAsync(Client().RemovePhotosFromAlbumAsync(album, photos, cancellationToken)).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> FailedAsync(IAsyncEnumerable<NodeActionResult> results)
    {
        var failed = new List<string>();
        await foreach (var result in results.ConfigureAwait(false))
        {
            if (result.Result.TryGetError(out _))
            {
                failed.Add(PhotoPrefix + Parts(result.NodeUid.ToString()).Link);
            }
        }

        return failed;
    }

    // --- Import.

    /// <summary>What importing one file came to.</summary>
    public enum Imported
    {
        Uploaded,

        /// <summary>A photo of the same name and content is in Photos already: not uploaded again.</summary>
        AlreadyThere,
    }

    /// <summary>
    /// Imports one file into Photos, unless a photo of the same name and content is there already (Proton's check: its
    /// name's and its content's hashes, made with the Photos folder's key, compared by the server); either way it goes
    /// into the album, if one is given. Answers with what it came to, and the photo's ID.
    /// </summary>
    /// <param name="expected">
    /// The file the path named when it was chosen for import (its device and inode number). What is opened
    /// must be that file, and a regular one: a long import opens its files well after it found them, and a folder or
    /// file put in a name's place meanwhile (a link to a file elsewhere, say) would have gone up in the photo's stead.
    /// </param>
    public async Task<(Imported What, string PhotoId)> ImportAsync(string path, string? albumId, IProgress<double>? progress, CancellationToken cancellationToken, (ulong Device, ulong Inode) expected)
    {
        var client = Client();
        var name = Path.GetFileName(path);
        // A pipe substituted since discovery must not block the import before we can check it.
        using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open");
        var opened = LinuxFs.StatRaw(fd);
        if ((opened.Mode & Libc.S_IFMT) != Libc.S_IFREG || expected != (opened.Device, opened.Inode))
        {
            throw new ServiceException($"\"{name}\" is not the file it was when the import began, so it was not imported.");
        }

        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(fd.DangerousGetHandle(), ownsHandle: true);
        fd.SetHandleAsInvalid();
        await using var stream = new FileStream(handle, FileAccess.Read, 1 << 16);

#pragma warning disable CA5350 // SHA-1: the digest Proton's Drive keeps, and the one its duplicate check is made of.
        var sha1 = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
#pragma warning restore CA5350
        stream.Position = 0;

        var duplicates = await client.FindDuplicatesAsync(name, _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(sha1), cancellationToken).ConfigureAwait(false);
        string photoId;
        Imported what;
        if (duplicates.Count > 0 && NodeUid.TryParse(duplicates[0], out var existing) && existing is { } there)
        {
            var (volume, link) = Parts(there.ToString());
            _volumeId ??= volume;
            photoId = PhotoPrefix + link;
            what = Imported.AlreadyThere;
        }
        else
        {
            // Of the file that is open, not of what its name leads to by now.
            var info = new FileInfo(path);
            var modified = File.GetLastWriteTimeUtc(stream.SafeFileHandle);

            // From the file as it is open here, into a buffer used again for the next photo (it was opened a second
            // time, and a megabyte made anew for every photo).
            var taken = await PhotoCaptureTime.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            var metadata = new PhotosFileUploadMetadata
            {
                LastModificationTime = modified,
                CaptureTime = (taken ?? modified).ToUniversalTime(),
            };
            var type = api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.MediaTypes.IFileContentTypeProvider>().GetContentType(name);
            IReadOnlyCollection<Thumbnail> thumbnails = DesktopThumbnailer.Supports(path)
                ? await new ProtonDriveBrowser.PlainFile(info, stream).GetThumbnailsAsync(cancellationToken).ConfigureAwait(false)
                : [];
            stream.Position = 0;
            using var uploader = await client.GetFileUploaderAsync(name, type, stream.Length, metadata, overrideExistingDraftByOtherClient: false, cancellationToken).ConfigureAwait(false);
            await using var control = uploader.UploadFromStream(stream, thumbnails, (done, total) => progress?.Report(total > 0 ? (double)done / total : 0), () => sha1, cancellationToken);
            var made = await control.Completion.ConfigureAwait(false);
            var (volume, link) = Parts(made.RevisionUid.ToString());
            _volumeId ??= volume;
            photoId = PhotoPrefix + link;
            what = Imported.Uploaded;
        }

        // A photo there already may be in the album already, which Proton refuses to add it to again.
        if (albumId is not null && what == Imported.AlreadyThere
            && await client.GetNodeAsync(await PhotoUidAsync(photoId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false) is PhotoNode { } known
            && known.AlbumUids.Any(album => Parts(album.ToString()).Link == LinkOf(albumId, AlbumPrefix)))
        {
            albumId = null;
        }

        if (albumId is not null)
        {
            var failed = await AddToAlbumAsync(albumId, [photoId], cancellationToken).ConfigureAwait(false);
            if (failed.Count > 0)
            {
                throw new ServiceException($"\"{name}\" is in Photos, but could not be put into the album.");
            }
        }

        progress?.Report(1);

        return (what, photoId);
    }

    // --- Requests.

    /// <param name="refusedIsNull">Null where Proton refuses the request as not one it takes (400, 422), for a caller that can ask another way.</param>
    private async Task<JsonDocument?> SendAsync(HttpMethod method, string path, string what, CancellationToken cancellationToken, bool missingIsNull = false, bool refusedIsNull = false)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(8 * 1024 * 1024, () => new InvalidDataException($"Proton's answer for {what} is larger than any real one"));
        await stream.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
        JsonDocument? json = null;
        try
        {
            // Read from the stream's own buffer, which the document then holds: not copied once more.
            json = limited.Length > 0 ? JsonDocument.Parse(new ReadOnlyMemory<byte>(limited.GetBuffer(), 0, (int)limited.Length)) : null;
        }
        catch (JsonException)
        {
            // Said by its status below.
        }

        if (response.IsSuccessStatusCode && json is not null)
        {
            return json;
        }

        var code = json is not null && json.RootElement.TryGetProperty("Code", out var c) && c.TryGetInt32(out var number) ? number : (int?)null;
        json?.Dispose();

        // "Does not exist": the account has no Photos yet.
        if (missingIsNull && (code == 2501 || response.StatusCode == System.Net.HttpStatusCode.NotFound))
        {
            return null;
        }

        if (refusedIsNull && response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
        {
            return null;
        }

        throw new ServiceException($"Proton did not give {what} (its answer: {(int)response.StatusCode}{(code is { } said ? $", {said}" : "")}).");
    }

    private static string LinkOf(string id, string prefix)
    {
        var linkId = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : "";

        return Id(linkId);
    }

    private static string Id(string? id) =>
        id is { Length: > 0 and <= LongestId } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=')
            ? id
            : throw new ServiceException("That is not an item of your Photos.");

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A time Proton gives in seconds since 1970; null for none, or one past the year 9999.</summary>
    private static DateTime? Time(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;

    private static string Escape(string id) => Uri.EscapeDataString(id);
}
