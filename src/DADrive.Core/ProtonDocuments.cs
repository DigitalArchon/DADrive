// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;

namespace DADrive.Core;

/// <summary>
/// Proton Docs and Sheets. On the Drive each is a file with no content and a type of its own; the document itself is
/// with Proton's Docs service and opens in the browser. In a sync folder Proton's engine shows one as an empty file
/// whose name ends in <c>.protondoc</c> or <c>.protonsheet</c>.
/// </summary>
internal static partial class ProtonDocuments
{
    /// <summary>What patch 20 says when it refuses to upload a new version onto a document.</summary>
    public const string TakesNoContentText = "A Proton document takes no content from a file";

    public const string Doc = "doc";
    public const string Sheet = "sheet";

    /// <summary>"doc" or "sheet" for the two types Proton gives its documents on the Drive; null for any other.</summary>
    public static string? KindOf(string? mediaType) => mediaType?.Trim().ToLowerInvariant() switch
    {
        "application/vnd.proton.doc" => Doc,
        "application/vnd.proton.sheet" => Sheet,
        _ => null,
    };

    /// <summary>
    /// The address that opens a document in Proton's Docs web app, in the form Proton's own JavaScript SDK builds it.
    /// It is made only from the two words above and the Drive's IDs, which are checked to be IDs: nothing from a file
    /// on this computer, and nothing the server could shape into another address, goes into it. Null if an ID is
    /// not one.
    /// </summary>
    public static string? Address(string kind, string volumeId, string linkId) =>
        kind is Doc or Sheet && Id().IsMatch(volumeId) && Id().IsMatch(linkId)
            ? $"https://docs.proton.me/doc?type={kind}&mode=open&volumeId={volumeId}&linkId={linkId}"
            : null;

    /// <summary>Proton's IDs: base64 in its URL-safe form, with padding. Nothing that needs escaping in an address.</summary>
    [GeneratedRegex("^[A-Za-z0-9_=-]{1,200}$")]
    private static partial Regex Id();
}
