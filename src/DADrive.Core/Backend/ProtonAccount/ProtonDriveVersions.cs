// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>Proton rejected a request for version information.</summary>
internal sealed class VersionRequestException(string what, System.Net.HttpStatusCode status)
    : InvalidOperationException($"Proton did not give {what} (its answer: {(int)status})")
{
    public System.Net.HttpStatusCode Status { get; } = status;
}

/// <summary>Lists and fetches the versions the Drive keeps of a file.</summary>
internal interface IDriveVersions
{
    /// <param name="currentVersionId">The version the file has now, as the Drive's signed word for the file gives it; null if not known.</param>
    /// <returns>What is listed, and whether that is all the Drive keeps as far as can be told (<see cref="DriveVersionList.Complete"/>).</returns>
    Task<DriveVersionList> ListAsync(string fileId, string? currentVersionId, CancellationToken cancellationToken);

    /// <summary>How long, and how many, old versions the Drive keeps for the account; null if it says neither.</summary>
    Task<VersionLimits?> LimitsAsync(CancellationToken cancellationToken);

    /// <summary>Writes one version's content to the stream, as Proton stores it for the file (for an encrypted folder: still DA Drive's encryption).</summary>
    Task DownloadAsync(string fileId, string versionId, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken);

    /// <summary>When each item was made, and each file's current version (see <see cref="IDriveBrowser.ItemTimesAsync"/>).</summary>
    Task<IReadOnlyDictionary<string, DriveItemTimes>> TimesAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken);
}

/// <summary>
/// The versions Proton keeps of a file. The list is asked for with the request Proton's own web app and JavaScript
/// SDK use (its C# code has none for it); a version is fetched by Proton's SDK, which checks every block of it
/// against the list of blocks the account's own key signed when the version was made.
/// </summary>
/// <remarks>
/// <para>
/// What the list says (when a version was made, how large it is) is the server's word, unsigned: shown, never acted
/// on. A version's content is checked as any download's is. That it is a version of this file, and which one, rests
/// on the server as it does for the file itself; with change records on, a restored version is recorded like any
/// other change this computer makes.
/// </para>
/// <para>
/// Its content is compared with the version's own signed details as it is read (patch sdk-0005): each block's length,
/// and the whole length and SHA-1. That does not show it to be the version asked for (third review, H15): those
/// details come in the same answer as the version's blocks, so a server that hands out another version for this one
/// hands out that version's details with it, and they agree. It shows the content to be the one its uploader made,
/// which the manifest alone did not: a thumbnail listed as the first block passed it (sync-failure review of
/// 6 December, item 106).
/// </para>
/// </remarks>
internal sealed class ProtonDriveVersions(ProtonApi api, string volumeId) : IDriveVersions
{
    /// <summary>The most versions listed: Proton keeps a couple of hundred at most; a server could send any number.</summary>
    private const int ListedAtMost = 500;

    private const int LongestId = 256;

    /// <summary>
    /// What the account's plan allows (<c>entitlements</c>: at most so many days, and so many versions of one file) and
    /// what the account chose within it (<c>me/settings</c>: its own number of days, or the default where it chose
    /// none; a free account always has the default), as Proton's web app reads them for its version history setting.
    /// The server's word: used only to say ahead what a restore may not find, never to decide what is kept.
    /// </summary>
    public async Task<VersionLimits?> LimitsAsync(CancellationToken cancellationToken)
    {
        using var entitlements = await GetAsync("entitlements", "the account's entitlements", cancellationToken).ConfigureAwait(false);
        using var settings = await GetAsync("me/settings", "the account's settings", cancellationToken).ConfigureAwait(false);
        var allowed = entitlements.RootElement.TryGetProperty("Entitlements", out var e) ? e : default;
        var maxDays = Count(allowed, "MaxRevisionDays");
        var maxVersions = Count(allowed, "MaxRevisionCount");
        var chosen = settings.RootElement.TryGetProperty("UserSettings", out var u) ? Count(u, "RevisionRetentionDays") : null;
        var otherwise = settings.RootElement.TryGetProperty("Defaults", out var d) ? Count(d, "RevisionRetentionDays") : null;
        var days = chosen ?? otherwise;
        if (maxDays is { } most && (days is null || days > most))
        {
            days = most;
        }

        // Neither said: as not read at all, so that the look says Proton did not say.
        return days is null && maxVersions is not > 0 ? null : new VersionLimits(days, maxVersions is > 0 ? maxVersions : null);

        static int? Count(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is >= 0 and <= 100_000 ? number : null;
    }

    /// <summary>A GET to Proton's Drive API, its answer read whole (and kept small).</summary>
    private async Task<JsonDocument> GetAsync(string path, string what, CancellationToken cancellationToken)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);

        // As Proton's own requests are marked: the session is filled in further down the chain.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Proton's own words are not shown; its answer is, as a number.
            throw new VersionRequestException(what, response.StatusCode);
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(4 * 1024 * 1024, () => new InvalidDataException($"The answer for {what} is larger than any real one"));
        await body.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);

        return JsonDocument.Parse(limited.ToArray());
    }

    public async Task<DriveVersionList> ListAsync(string fileId, string? currentVersionId, CancellationToken cancellationToken)
    {
        using var json = await GetAsync($"v2/volumes/{Uri.EscapeDataString(volumeId)}/files/{Uri.EscapeDataString(fileId)}/revisions", "the file's versions", cancellationToken).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("Revisions", out var revisions) || revisions.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Proton's answer holds no list of versions");
        }

        // Whether what is listed is all there is, as far as can be told: not where more came than are taken, or an entry
        // could not be read. A version that is not in such a list is not thereby one the Drive no longer keeps.
        var whole = true;
        var listed = new List<DriveVersion>();
        foreach (var revision in revisions.EnumerateArray())
        {
            if (listed.Count >= ListedAtMost)
            {
                whole = false;
                break;
            }

            if (revision.ValueKind != JsonValueKind.Object
                || !revision.TryGetProperty("ID", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= LongestId } versionId)
            {
                // Left out, and not without a word: it may be the very version looked for.
                whole = false;
                continue;
            }

            // 0 is one still being uploaded: not a version yet.
            if (revision.TryGetProperty("State", out var state) && state.ValueKind == JsonValueKind.Number && state.TryGetInt32(out var stateValue) && stateValue == 0)
            {
                continue;
            }

            DateTime? created = revision.TryGetProperty("CreateTime", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;
            long? stored = revision.TryGetProperty("Size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null;
            listed.Add(new DriveVersion(versionId, created, stored, versionId == currentVersionId));
        }

        // The version the file is known to have is kept, whatever the list says: a list without it is short of one at least.
        if (currentVersionId is not null && !listed.Exists(v => v.Current))
        {
            whole = false;
        }

        // The newest first; the one the file has now at the top whatever its time says.
        return new DriveVersionList([.. listed.OrderByDescending(v => v.Current).ThenByDescending(v => v.CreatedUtc ?? DateTime.MinValue)], whole);
    }

    /// <summary>How many items' details are asked for in one request: the SDK's own batch.</summary>
    private const int TimesBatch = 50;

    /// <summary>
    /// Read with Proton's SDK, which reads an item's details whether it is in use or in the trash, many in one request
    /// (Proton's sync client gives neither time, and nothing of an item in the trash). An item the SDK refuses (it does
    /// not check out) fails the whole answer it is in: those are then asked for one by one, and that item left out.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DriveItemTimes>> TimesAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var client = api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient();
        var times = new Dictionary<string, DriveItemTimes>(StringComparer.Ordinal);
        var uids = new List<(string Id, NodeUid Uid)>(ids.Count);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (id.Length is > 0 and <= LongestId && NodeUid.TryParse($"{volumeId}~{id}", out var parsed) && parsed is { } uid && IdOf(uid) == id)
            {
                uids.Add((id, uid));
            }
        }

        foreach (var batch in uids.Chunk(TimesBatch))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = new List<Node>(batch.Length);
            try
            {
                await foreach (var node in client.EnumerateNodesAsync(batch.Select(b => b.Uid).ToAsyncEnumerable(), cancellationToken).ConfigureAwait(false))
                {
                    read.Add(node);
                }
            }
            catch (Exception ex) when (ProtonDriveTrash.IsOfOneItem(ex))
            {
                read.Clear();
                foreach (var (_, uid) in batch)
                {
                    try
                    {
                        if (await client.GetNodeAsync(uid, cancellationToken).ConfigureAwait(false) is { } node)
                        {
                            read.Add(node);
                        }
                    }
                    catch (Exception one) when (ProtonDriveTrash.IsOfOneItem(one))
                    {
                        // Cannot be read, or does not check out: nothing is said of it.
                    }
                }
            }

            foreach (var node in read)
            {
                if (IdOf(node.Uid) is not { } id)
                {
                    continue;
                }

                var revision = (node as FileNode)?.ActiveRevision;
                var revisionId = revision is null ? null : RevisionIdOf(revision.Uid, id);
                times[id] = new DriveItemTimes(id, Plausible(node.CreationTime), revisionId, revisionId is null ? null : Plausible(revision!.CreationTime));
            }
        }

        return times;

        static DateTime? Plausible(DateTime time) => time.Year is > 2000 and < 9999 ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;
    }

    /// <summary>The item's ID within this account's Drive; null for one of another volume.</summary>
    private string? IdOf(NodeUid uid)
    {
        var text = uid.ToString();
        var prefix = volumeId + "~";

        return text.StartsWith(prefix, StringComparison.Ordinal) && text.Length - prefix.Length is > 0 and <= LongestId ? text[prefix.Length..] : null;
    }

    /// <summary>A version's ID as the Drive names it, from the SDK's name for it (volume, file, version); null if it is not this file's.</summary>
    private string? RevisionIdOf(RevisionUid uid, string fileId)
    {
        var text = uid.ToString();
        var prefix = $"{volumeId}~{fileId}~";

        return text.StartsWith(prefix, StringComparison.Ordinal) && text.Length - prefix.Length is > 0 and <= LongestId ? text[prefix.Length..] : null;
    }

    /// <summary>The most a version's download is said to be done before its content has ended.</summary>
    private const double AllButDone = 0.999;

    public async Task DownloadAsync(string fileId, string versionId, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (!RevisionUid.TryParse($"{volumeId}~{fileId}~{versionId}", out var parsed) || parsed is not { } version)
        {
            throw new ArgumentException("Not a version's ID", nameof(versionId));
        }

        var client = api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient();
        using var downloader = await client.GetFileDownloaderAsync(version, cancellationToken).ConfigureAwait(false);
        // Never all of it on the size it is said to have (the server's word: it may say less than comes, or nothing),
        // only once the content has ended: all of it having come gives the disk its own, longer, limit.
        var controller = downloader.DownloadToStream(destination, (done, total) => progress?.Report(total is > 0 ? Math.Clamp((double)done / total.Value, 0, AllButDone) : 0), cancellationToken);
        await using (controller.ConfigureAwait(false))
        {
            // Fails if the blocks are not the ones signed for this version.
            await controller.Completion.ConfigureAwait(false);
            if (controller.GetIsDownloadCompleteWithVerificationIssue())
            {
                throw new InvalidDataException("The version came whole, but did not check out against what was signed for it");
            }
        }

        progress?.Report(1);
    }
}
