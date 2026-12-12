// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton's Docs service, as far as reading a document goes (WebClients, docs-core: DocsApiPrivateRouteBuilder): a
/// document's details, with the IDs of its commits, and a commit, handed out as the bytes it is.
/// </summary>
internal sealed partial class FakeDrive
{
    /// <summary>Each document's commits, by its item's ID, oldest first.</summary>
    public Dictionary<string, List<(string Id, byte[] Commit)>> DocumentCommits { get; } = new(StringComparer.Ordinal);

    private HttpResponseMessage? DocsAnswer(string method, string[] parts) => (method, parts) switch
    {
        ("GET", ["docs", "volumes", VolumeId, "documents", var id, "meta"]) when DocumentCommits.TryGetValue(id, out var commits) =>
            Ok(new JsonObject
            {
                ["Document"] = new JsonObject
                {
                    ["VolumeID"] = VolumeId,
                    ["LinkID"] = id,
                    ["CommitIDs"] = new JsonArray([.. commits.Select(commit => (JsonNode)commit.Id)]),
                    ["CreateTime"] = 1_700_000_000,
                    ["ModifyTime"] = 1_700_000_100,
                },
            }),
        ("GET", ["docs", "volumes", VolumeId, "documents", var id, "commits", var commitId])
            when DocumentCommits.TryGetValue(id, out var commits) && commits.FirstOrDefault(commit => commit.Id == commitId) is { Commit: { } bytes } =>
            Raw(bytes),
        ("GET", ["docs", ..]) => Refuse(2501, "File or folder not found"),
        _ => null,
    };

    private static HttpResponseMessage Raw(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}
