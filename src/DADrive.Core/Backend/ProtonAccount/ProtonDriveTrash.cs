// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Sdk;
using Proton.Sdk;
using Proton.Sdk.Api;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>An item in the Drive's trash, as Proton has it.</summary>
/// <param name="Name">Its name as Proton's own encryption gives it (in an encrypted folder: still DA Drive's); null if it cannot be read or does not check out.</param>
/// <param name="Size">A file's size as its signed details give it (in an encrypted folder: the encrypted size).</param>
internal sealed record TrashedNode(string Id, string? ParentId, string? Name, bool IsFolder, long? Size, DateTime? ModifiedUtc, DateTime? TrashedUtc);

/// <summary>Lists the Drive's trash, puts items in it back, and deletes them for good.</summary>
internal interface IDriveTrash
{
    IAsyncEnumerable<TrashedNode> EnumerateAsync(CancellationToken cancellationToken);

    /// <returns>The items that were not put back, each with what Proton answered.</returns>
    Task<IReadOnlyList<(string Id, Exception Error)>> RestoreAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken);

    /// <returns>The items that were not deleted, each with what Proton answered.</returns>
    Task<IReadOnlyList<(string Id, Exception Error)>> DeleteAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken);

    /// <summary>Those of the items that are in the trash now, as they are now (when each went there); the rest are not.</summary>
    Task<IReadOnlyList<TrashedNode>> ReadAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Whether a file is in the trash now: by itself, or in a folder that is (only the folder is listed in the trash then).
    /// False for one outside the trash or gone for good. A failed lookup propagates.
    /// </summary>
    Task<bool> HoldsFileAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Whether an item is nowhere on the Drive, in use or in the trash: deleted for good. True only by an answer that
    /// says so. False if it is there, or if the answer says neither. A failed lookup propagates.
    /// </summary>
    Task<bool> GoneForGoodAsync(string id, CancellationToken cancellationToken);
}

/// <summary>
/// The Drive's trash, through Proton's SDK: the requests Proton's own apps make for it. Proton's sync engine never
/// looks at the trash, so its client has none of this.
/// </summary>
/// <remarks>
/// <para>
/// Which items are in the trash is asked page by page with the request Proton's web app and JavaScript SDK make
/// (<c>?Page=n</c>, until a page comes empty). Proton's C# SDK asks with other parameter names, which the servers do
/// not take: they answer with the first page every time, and its listing of a trash of five hundred items or more
/// never ends (seen on a real account). The items' details, putting back and deleting are the C# SDK's.
/// </para>
/// What is in the trash, and when it went there, is the server's word. An item's name is read as any item's is: with
/// the account's keys, and used only if its signatures check out (DA Drive's patch to the SDK refuses the item
/// otherwise); one that fails is listed as unreadable, by its ID alone. Putting an item back changes nothing that is
/// trusted: it then shows where it was and is read, checked and synced like anything else there.
/// </remarks>
internal sealed class ProtonDriveTrash(ProtonApi api, string volumeId) : IDriveTrash
{
    /// <summary>How many items' details are asked for in one request: the SDK's own batch.</summary>
    private const int Batch = 50;

    private const int LongestId = 256;

    /// <summary>The most pages of the trash asked for: far more than any real trash has (a page is some hundreds of items).</summary>
    private const int MostPages = 2_000;

    public async IAsyncEnumerable<TrashedNode> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = Client();
        var batch = new List<NodeUid>(Batch);
        var cut = new StrongBox<bool>();
        await foreach (var id in EnumerateIdsAsync(cut, cancellationToken).ConfigureAwait(false))
        {
            // Of this account's Drive only, whatever the list says.
            if (!NodeUid.TryParse($"{volumeId}~{id}", out var parsed) || parsed is not { } uid || IdOf(uid) != id)
            {
                cut.Value = true;
                continue;
            }

            batch.Add(uid);
            if (batch.Count < Batch)
            {
                continue;
            }

            foreach (var node in await ReadAsync(client, batch, cancellationToken).ConfigureAwait(false))
            {
                yield return node;
            }

            batch.Clear();
        }

        foreach (var node in await ReadAsync(client, batch, cancellationToken).ConfigureAwait(false))
        {
            yield return node;
        }

        // Flush even a short final batch before reporting the incomplete listing. The Drive page can show
        // what was read, but a recovery or an "Empty the trash" request needs the entire list.
        if (cut.Value)
        {
            throw new DADrive.Ipc.ServiceException(NotWholeText);
        }
    }

    /// <summary>
    /// What the user is told when the trash listing is incomplete: on the Drive page,
    /// under what was read of the trash; and where the whole trash must be known (putting a folder back), in place of
    /// going on with part of it.
    /// </summary>
    internal const string NotWholeText = "DA Drive could not read the whole trash from Proton. Try again or check the trash in Proton's web app.";

    /// <summary>How many items one page of the trash's listing is asked for: the page size Proton's API uses elsewhere.</summary>
    internal const int TrashPageSize = 150;

    /// <summary>
    /// The IDs of the items in the trash, each once, page by page, with the listing Proton's API keeps (the volume's,
    /// `v2/volumes/{id}/trash`: the one by share it replaces is deprecated, Proton's API schema of 2 December 2026). It
    /// ends at an empty page, as Proton's own client does, and also at a page that brings nothing new: a server that
    /// does not page (or says the same again and again) ends the listing, and does not keep it going for ever.
    /// </summary>
    /// <param name="cut">Set if paging failed, an ID was unreadable or a limit cut the list short.</param>
    private async IAsyncEnumerable<string> EnumerateIdsAsync(StrongBox<bool> cut, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < MostPages; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"v2/volumes/{Uri.EscapeDataString(volumeId)}/trash?Page={page}&PageSize={TrashPageSize}");

            // As Proton's own requests are marked: the session is filled in further down the chain.
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // Proton's own words are not shown; its answer is, as a number.
                throw new DADrive.Ipc.ServiceException($"Proton did not list the trash (its answer: {(int)response.StatusCode}).");
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var limited = new LimitedMemoryStream(8 * 1024 * 1024, () => new InvalidDataException("A page of the trash is larger than any real one"));
            await body.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(limited.ToArray());
            if (!json.RootElement.TryGetProperty("TrashedLinkIDs", out var links) || links.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Proton's answer holds no list of what is in the trash");
            }

            // No more of a page is taken than was asked for: a server that sends more is not given the room.
            var fresh = new List<string>();
            var taken = 0;
            foreach (var link in links.EnumerateArray())
            {
                if (++taken > TrashPageSize)
                {
                    cut.Value = true;

                    break;
                }

                if (link.ValueKind != JsonValueKind.String || link.GetString() is not { Length: > 0 and <= LongestId } id)
                {
                    cut.Value = true;
                }
                else if (seen.Add(id))
                {
                    fresh.Add(id);
                }
            }

            if (fresh.Count == 0)
            {
                // Only an empty page proves that the list ended. A repeated first page used to
                // look like a complete trash, even with other recoverable files still unseen.
                if (taken != 0) cut.Value = true;
                yield break;
            }

            foreach (var id in fresh)
            {
                yield return id;
            }

            if (cut.Value)
            {
                yield break;
            }
        }

        cut.Value = true;
    }

    public Task<IReadOnlyList<(string Id, Exception Error)>> RestoreAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
        ActAsync(ids, (client, uids) => client.RestoreNodesAsync(uids, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<(string Id, Exception Error)>> DeleteAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
        ActAsync(ids, (client, uids) => client.DeleteNodesAsync(uids, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<(string Id, Exception Error)>> ActAsync(
        IReadOnlyList<string> ids,
        Func<ProtonDriveClient, IEnumerable<NodeUid>, IAsyncEnumerable<NodeActionResult>> act,
        CancellationToken cancellationToken)
    {
        var failed = new List<(string Id, Exception Error)>();
        var uids = new List<NodeUid>();
        foreach (var id in ids)
        {
            if (id.Length is > 0 and <= LongestId && NodeUid.TryParse($"{volumeId}~{id}", out var parsed) && parsed is { } uid && IdOf(uid) == id)
            {
                uids.Add(uid);
            }
            else
            {
                failed.Add((id, new ArgumentException("Not an item's ID")));
            }
        }

        // Each item has its own answer: one that fails does not stop the others.
        var answered = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var result in act(Client(), uids).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (IdOf(result.NodeUid) is not { } id || !answered.Add(id))
            {
                continue;
            }

            if (result.Result.TryGetError(out var error))
            {
                failed.Add((id, error));
            }
        }

        // Asked about and not answered for: not taken as done.
        failed.AddRange(uids.Select(IdOf).Where(id => id is not null && !answered.Contains(id)).Select(id => (id!, (Exception)new InvalidDataException("Proton did not answer for the item"))));

        return failed;
    }

    public async Task<IReadOnlyList<TrashedNode>> ReadAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var client = Client();
        var read = new List<TrashedNode>(ids.Count);
        var uids = ids
            .Select(id => id.Length is > 0 and <= LongestId && NodeUid.TryParse($"{volumeId}~{id}", out var parsed) && parsed is { } uid && IdOf(uid) == id ? uid : (NodeUid?)null)
            .OfType<NodeUid>()
            .ToList();
        foreach (var batch in uids.Chunk(Batch))
        {
            read.AddRange(await ReadAsync(client, [.. batch], cancellationToken).ConfigureAwait(false));
        }

        return read;
    }

    private ProtonDriveClient Client() => api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient();

    /// <summary>The deepest a file is looked for below a folder in the trash: deeper than any real Drive.</summary>
    private const int MostAbove = 256;

    public async Task<bool> HoldsFileAsync(string id, CancellationToken cancellationToken)
    {
        if (id.Length is 0 or > LongestId || !NodeUid.TryParse($"{volumeId}~{id}", out var parsed) || parsed is not { } uid || IdOf(uid) != id)
        {
            return false;
        }

        var client = Client();
        try
        {
            // Read through Proton's SDK, which reads an item in the trash as any other (its sync client does not), and
            // refuses one that does not check out.
            if (await client.GetNodeAsync(uid, cancellationToken).ConfigureAwait(false) is not FileNode file)
            {
                return false;
            }

            Node node = file;
            for (var above = 0; above < MostAbove; above++)
            {
                if (node.TrashTime is not null)
                {
                    return true;
                }

                if (node.ParentUid is not { } parent || await client.GetNodeAsync(parent, cancellationToken).ConfigureAwait(false) is not { } next)
                {
                    return false;
                }

                node = next;
            }

            return false;
        }
        catch (ProtonApiException ex) when (ex.Code == 2501)
        {
            // Proton confirms the node is absent. A failed lookup must remain retryable.
            return false;
        }
    }

    /// <summary>
    /// The details of a batch of trashed items, asked for together; if that fails over one of them (an item that does not
    /// check out fails the whole answer), one by one, so that one bad item shows as unreadable and the rest as they are.
    /// </summary>
    private async Task<List<TrashedNode>> ReadAsync(ProtonDriveClient client, List<NodeUid> uids, CancellationToken cancellationToken)
    {
        var read = new List<TrashedNode>(uids.Count);
        if (uids.Count == 0)
        {
            return read;
        }

        try
        {
            await foreach (var node in client.EnumerateNodesAsync(uids.ToAsyncEnumerable(), cancellationToken).ConfigureAwait(false))
            {
                if (ToTrashed(node) is { } trashed)
                {
                    read.Add(trashed);
                }
            }

            return read;
        }
        catch (Exception ex) when (IsOfOneItem(ex))
        {
            read.Clear();
        }

        foreach (var uid in uids)
        {
            try
            {
                if (await client.GetNodeAsync(uid, cancellationToken).ConfigureAwait(false) is { } node && ToTrashed(node) is { } trashed)
                {
                    read.Add(trashed);
                }
            }
            catch (Exception ex) when (IsOfOneItem(ex))
            {
                // Cannot be read, or does not check out: there, by its ID, with nothing of it shown. When it went to
                // the trash is asked for by itself: that is Proton's word for every item, readable or not, and what
                // says whether it may be deleted for good yet.
                // And the folder it was in, which Proton gives in plain: an item that cannot be read may be the header
                // of an encrypted folder, and that is told by where it was (review of 15 December).
                var id = IdOf(uid)!;
                var (trashed, parent, isFolder) = await UnreadAsync(id, cancellationToken).ConfigureAwait(false);
                read.Add(new TrashedNode(id, parent, null, isFolder, null, null, trashed));
            }
        }

        return read;
    }

    /// <summary>
    /// When an item went to the trash, as Proton gives it, without reading the item: for one that cannot be read or
    /// does not check out, which Proton's SDK then gives nothing of. The request is the SDK's own for an item's
    /// details (<c>v2/volumes/{id}/links</c>), and only the time is taken from the answer. Null if Proton gives none
    /// for the item, or could not be asked: nothing is deleted for good on the strength of that.
    /// </summary>
    private async Task<DateTime?> TrashTimeAsync(string id, CancellationToken cancellationToken) => (await UnreadAsync(id, cancellationToken).ConfigureAwait(false)).TrashedUtc;

    /// <summary>
    /// What Proton gives in plain of an item that cannot be read: when it went to the trash (see
    /// <see cref="TrashTimeAsync"/>), the folder it was in, and whether it is a folder. Each null or false where the
    /// answer does not say.
    /// </summary>
    private async Task<(DateTime? TrashedUtc, string? ParentId, bool IsFolder)> UnreadAsync(string id, CancellationToken cancellationToken)
    {
        if ((await LinkAsync(id, cancellationToken).ConfigureAwait(false)).Link is not { } link)
        {
            return default;
        }

        // Seconds since 1970, as all of Proton's times are; within the years a readable item's time is taken for one.
        DateTime? trashed = link.TryGetProperty("TrashTime", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var seconds)
            && seconds is > 0 and < 253_402_300_800
            && DateTime.UnixEpoch.AddSeconds(seconds) is { Year: > 2000 and < 9999 } went
                ? went
                : null;
        var parent = link.TryGetProperty("ParentLinkID", out var parentId) && parentId.ValueKind == JsonValueKind.String && parentId.GetString() is { Length: > 0 and <= 200 } above
            ? above
            : null;

        // 1 is a folder in Proton's answers; anything else is not known to be one.
        var isFolder = link.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.Number && type.TryGetInt32(out var kind) && kind == 1;

        return (trashed, parent, isFolder);
    }

    /// <remarks>
    /// Asked of the whole volume, in whatever share the item is (one in a Computer is not found through another share),
    /// and with a request of its own: the SDK answers from what it read before, and passes over what it does not find.
    /// </remarks>
    public async Task<bool> GoneForGoodAsync(string id, CancellationToken cancellationToken) =>
        id.Length is > 0 and <= LongestId && await LinkAsync(id, cancellationToken).ConfigureAwait(false) is { Answered: true, Link: null };

    /// <summary>
    /// What Proton gives in plain of an item, wherever in the volume it is, with the SDK's own request for an item's
    /// details (<c>v2/volumes/{id}/links</c>).
    /// </summary>
    /// <returns>Whether Proton answered, and the item; no item with an answer is one that Proton does not have.</returns>
    private async Task<(bool Answered, JsonElement? Link)> LinkAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"v2/volumes/{Uri.EscapeDataString(volumeId)}/links")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new System.Text.Json.Nodes.JsonObject { ["LinkIDs"] = new System.Text.Json.Nodes.JsonArray(id) }),
            };

            // As Proton's own requests are marked: the session is filled in further down the chain.
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return default;
            }

            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var limited = new LimitedMemoryStream(1024 * 1024, () => new InvalidDataException("An item's details are larger than any real ones"));
            await body.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(limited.ToArray());
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("Links", out var links) || links.ValueKind != JsonValueKind.Array)
            {
                return default;
            }

            foreach (var entry in links.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("Link", out var link) && link.ValueKind == JsonValueKind.Object
                    && link.TryGetProperty("LinkID", out var linkId) && linkId.ValueKind == JsonValueKind.String && linkId.GetString() == id)
                {
                    return (true, link.Clone());
                }
            }

            // Asked for one item: an answer with something else in it is none.
            return (links.GetArrayLength() == 0, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            // An answer that is not what Proton gives for an item: no time is taken from it. (Proton not reached is
            // not caught here: it ends the reading, as it does for an item that can be read.)
            return default;
        }
    }

    /// <summary>A failure that is about an item (it cannot be decrypted, or verified), not about reaching Proton.</summary>
    internal static bool IsOfOneItem(Exception exception) =>
        exception is not (OperationCanceledException or HttpRequestException or TimeoutException or ProtonApiException or IOException);

    private TrashedNode? ToTrashed(Node node)
    {
        // Only what is in the trash, whatever was listed as being there: nothing else can be deleted from this list.
        if (IdOf(node.Uid) is not { } id || node.TrashTime is not { } trashed)
        {
            return null;
        }

        var file = node as FileNode;
        var size = file?.ActiveRevision.ClaimedSize is { } claimed and >= 0 ? claimed : (long?)null;

        return new TrashedNode(
            id,
            node.ParentUid is { } parent ? IdOf(parent) : null,
            node.Name.TryGetValueElseError(out var name, out _) && name.Length > 0 ? AsListed(name, file, size) : null,
            node is FolderNode,
            size,
            file?.ActiveRevision.ClaimedModificationTime,
            trashed.Year is > 2000 and < 9999 ? DateTime.SpecifyKind(trashed, DateTimeKind.Utc) : null);
    }

    /// <summary>
    /// A Proton Doc or Sheet under the name it has everywhere else here, with the ending the sync engine gives it (and by
    /// which the Drive page marks it): in the trash it was listed under its bare Drive name, and unmarked. As the engine
    /// does, only for a file with no content, whatever the server says its type is.
    /// </summary>
    private static string AsListed(string name, FileNode? file, long? size)
    {
        var ending = file is null || size is not (null or 0) ? null : ProtonDocuments.KindOf(file.MediaType) switch
        {
            ProtonDocuments.Doc => DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.DocEnding,
            ProtonDocuments.Sheet => DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.SheetEnding,
            _ => null,
        };

        return ending is null || name.EndsWith(ending, StringComparison.Ordinal) ? name : name + ending;
    }

    /// <summary>The item's ID within this account's Drive; null for an ID of another volume, or one no item has.</summary>
    private string? IdOf(NodeUid uid)
    {
        var text = uid.ToString();
        var prefix = volumeId + "~";

        return text.StartsWith(prefix, StringComparison.Ordinal) && text.Length - prefix.Length is > 0 and <= LongestId ? text[prefix.Length..] : null;
    }
}
