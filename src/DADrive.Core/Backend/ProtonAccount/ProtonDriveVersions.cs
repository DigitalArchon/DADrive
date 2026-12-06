// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>Lists and fetches the versions the Drive keeps of a file.</summary>
internal interface IDriveVersions
{
    /// <param name="currentVersionId">The version the file has now, as the Drive's signed word for the file gives it; null if not known.</param>
    Task<IReadOnlyList<DriveVersion>> ListAsync(string fileId, string? currentVersionId, CancellationToken cancellationToken);

    /// <summary>Writes one version's content to the stream, as Proton stores it for the file (for an encrypted folder: still DA Drive's encryption).</summary>
    Task DownloadAsync(string fileId, string versionId, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken);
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

    public async Task<IReadOnlyList<DriveVersion>> ListAsync(string fileId, string? currentVersionId, CancellationToken cancellationToken)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v2/volumes/{Uri.EscapeDataString(volumeId)}/files/{Uri.EscapeDataString(fileId)}/revisions");

        // As Proton's own requests are marked: the session is filled in further down the chain.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Proton's own words are not shown; its answer is, as a number.
            throw new InvalidOperationException($"Proton did not list the file's versions (its answer: {(int)response.StatusCode})");
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(4 * 1024 * 1024, () => new InvalidDataException("The list of versions is larger than any real one"));
        await body.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
        using var json = JsonDocument.Parse(limited.ToArray());
        if (!json.RootElement.TryGetProperty("Revisions", out var revisions) || revisions.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Proton's answer holds no list of versions");
        }

        var listed = new List<DriveVersion>();
        foreach (var revision in revisions.EnumerateArray())
        {
            // 0 is one still being uploaded: not a version yet.
            if (revision.ValueKind != JsonValueKind.Object
                || !revision.TryGetProperty("ID", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= LongestId } versionId
                || (revision.TryGetProperty("State", out var state) && state.ValueKind == JsonValueKind.Number && state.TryGetInt32(out var stateValue) && stateValue == 0))
            {
                continue;
            }

            DateTime? created = revision.TryGetProperty("CreateTime", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;
            long? stored = revision.TryGetProperty("Size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null;
            listed.Add(new DriveVersion(versionId, created, stored, versionId == currentVersionId));
            if (listed.Count >= ListedAtMost)
            {
                break;
            }
        }

        // The newest first; the one the file has now at the top whatever its time says.
        return [.. listed.OrderByDescending(v => v.Current).ThenByDescending(v => v.CreatedUtc ?? DateTime.MinValue)];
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
