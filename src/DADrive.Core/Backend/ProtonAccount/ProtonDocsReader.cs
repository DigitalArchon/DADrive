// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DADrive.Core.Docs;
using DADrive.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Proton.Cryptography.Pgp;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>A Proton Doc read here: its Markdown, and what could not be checked of it.</summary>
/// <param name="Markdown">The document, as Proton's own export writes it (<see cref="DocsMarkdown"/>).</param>
/// <param name="Updates">How many changes it was made from.</param>
/// <param name="Unchecked">The addresses whose changes are in it unchecked: DA Drive has no key of theirs it trusts.</param>
/// <param name="Anonymous">How many of its changes were made by someone without an account (through a public link): unsigned.</param>
/// <param name="Incomplete">Some changes build on others the document did not hold: what they wrote is not in it.</param>
public sealed record DocumentContent(string Markdown, int Updates, IReadOnlyList<string> Unchecked, int Anonymous, bool Incomplete);

/// <summary>
/// Reads a Proton Doc of the user's Drive, here: the document's latest commit from Proton's Docs service, its key
/// from the Drive, and each change in it opened, checked and merged (<see cref="DocsNative"/>), as Proton's own Docs
/// client reads one (WebClients, docs-core: FetchMetaAndRawCommit, DecryptCommit, VerifyCommit).
/// </summary>
/// <remarks>
/// <para>
/// What a server could change, and what stops it. The document's content key is the file's, decrypted with the item's
/// key (which Proton's SDK opened along the chain of keys above it, checking each signature) and taken only if its
/// signature is by that key, or by one of the user's address keys as older Proton apps signed it: otherwise a server
/// could hand out a key of its own and a document written with it. Each change is encrypted under a key made from the
/// content key and its own context (its author and time), so a server can neither write one nor move one to another
/// author or time. Each is also signed by its author, with that context: checked against the keys DA Drive trusts for
/// that address (the user's own; an editor's proven from the user's shares). A signature that does not check is a
/// refusal; a change by someone DA Drive has no trusted key for is read, and said.
/// </para>
/// <para>
/// What it cannot see: a change not yet in a commit (Proton's Docs service gathers the newest into one from time to
/// time; a document open in the browser may hold some minutes' worth more), and a commit older than the latest one
/// handed out in its place, which reads as the document did then.
/// </para>
/// </remarks>
internal sealed class ProtonDocsReader(ProtonApi api, string volumeId)
{
    /// <summary>The most a commit may be: far beyond a real document (Proton squashes a document's history from time to time).</summary>
    private const int MostCommitBytes = 256 * 1024 * 1024;

    private const int LongestId = 256;

    // Bound the combined working set of the commit, opened updates, reader process and tree
    // even if several exports are requested together. The export deadline covers the queue.
    private readonly SemaphoreSlim _reading = new(1, 1);

    public async Task<DocumentContent> ReadAsync(string id, CancellationToken cancellationToken)
    {
        await _reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadOneAsync(id, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reading.Release();
        }
    }

    private async Task<DocumentContent> ReadOneAsync(string id, CancellationToken cancellationToken)
    {
        if (!NodeUid.TryParse($"{volumeId}~{id}", out var parsed) || parsed is not { } uid || id.Length > LongestId)
        {
            throw new ServiceException("That is not an item of this Drive.");
        }

        var contentKey = await ContentKeyAsync(uid, id, cancellationToken).ConfigureAwait(false);
        var commitId = await LatestCommitAsync(id, cancellationToken).ConfigureAwait(false);
        var (updates, commitLength) = commitId is null ? ([], 0) : await UpdatesAsync(id, commitId, cancellationToken).ConfigureAwait(false);

        // The opened updates go straight into the one buffer the library reads, which is charged for each as it is
        // added (unpacked there, if gzipped) and is never more than the library takes: see DocsFrame.
        var keys = Keys();
        var frame = new DocsFrame(expected: commitLength);
        var notChecked = new SortedSet<string>(StringComparer.Ordinal);
        var anonymous = 0;
        var trusted = new Dictionary<string, IReadOnlyList<PgpPublicKey>>(StringComparer.Ordinal);
        for (var i = 0; i < updates.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Each is let go of once it is read: the encrypted updates are not kept beside what they open to.
            var update = updates[i]!;
            updates[i] = null;
            DocsSignedContent signed;
            try
            {
                signed = DocsCommit.SignedContent(DocsNative.Open(contentKey, update.Encrypted, update.Context));
            }
            catch (DocsReadException ex) when (ex.Failure == DocsReadFailure.NotAuthentic)
            {
                throw new ServiceException("A change in this document does not open with the document's key and the author and time it says it has: it was not written with them, or was altered since. The document was not exported.");
            }
            catch (Exception ex) when (ex is DocsReadException or InvalidDataException)
            {
                throw new ServiceException("A change in this document could not be read, so the document was not exported.");
            }

            if (update.Author.Length == 0)
            {
                anonymous++;
            }
            else
            {
                var author = AddressName.Normalized(update.Author);
                if (!trusted.TryGetValue(author, out var theirs))
                {
                    theirs = await keys.GetPublicKeysForEmailAddressAsync(author, cancellationToken).ConfigureAwait(false);
                    trusted[author] = theirs;
                }

                if (theirs.Count == 0)
                {
                    notChecked.Add(author);
                }
                else
                {
                    using var context = PgpVerificationContext.Create(update.Context);
                    if (signed.Signature.Length == 0
                        || PgpVerifier.Verify(signed.Content, signed.Signature, new PgpKeyRing([.. theirs]), PgpEncoding.None, context).Status != PgpVerificationStatus.Ok)
                    {
                        throw new ServiceException($"A change in this document is not signed by {update.Author}, who it says made it, with any key DA Drive knows to be theirs. The document was not exported.");
                    }
                }
            }

            try
            {
                frame.Add(signed.Content);
            }
            catch (InvalidDataException)
            {
                throw new ServiceException("A change in this document could not be unpacked, so the document was not exported.");
            }
            catch (DocsReadException ex) when (ex.Failure == DocsReadFailure.TooLarge)
            {
                throw new ServiceException(TooLarge);
            }
        }

        try
        {
            // The tree is read once, with one limit on its depth, for what it holds and for how many updates were
            // still held back.
            var markdown = DocsMarkdown.Write(await DocsNative.TreeAsync(frame.FramedMemory, cancellationToken).ConfigureAwait(false), out var held);

            return new DocumentContent(markdown, frame.Count, [.. notChecked], anonymous, held > 0);
        }
        catch (DocsReadException ex)
        {
            throw new ServiceException(ex.Failure == DocsReadFailure.TooLarge
                ? TooLarge
                : "The changes this document is made of could not be put together, so it was not exported.");
        }
        catch (JsonException)
        {
            throw new ServiceException(TooLarge);
        }
    }

    private const string TooLarge = "This document is larger, or nested deeper, than DA Drive reads, so it was not exported.";

    /// <summary>
    /// A commit's updates, and how long the commit was: read in a method of its own, so that the commit as it came is
    /// let go of once its updates are taken out of it.
    /// </summary>
    private async Task<(DocsUpdate?[] Updates, long CommitLength)> UpdatesAsync(string id, string commitId, CancellationToken cancellationToken)
    {
        var commit = await CommitAsync(id, commitId, cancellationToken).ConfigureAwait(false);
        try
        {
            return (commit.Length == 0 ? [] : [.. DocsCommit.Updates(commit.Span)], commit.Length);
        }
        catch (InvalidDataException)
        {
            throw new ServiceException("Proton's Docs service handed out this document in a form DA Drive cannot read, so it was not exported.");
        }
    }

    /// <summary>
    /// The document's content key: the file's content key packet, decrypted with the item's key, if its signature is
    /// by that key or one of the user's address keys (Proton's JavaScript SDK takes either: older apps signed with the
    /// address key).
    /// </summary>
    private async Task<byte[]> ContentKeyAsync(NodeUid uid, string id, CancellationToken cancellationToken)
    {
        var secrets = await api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient().GetNodeSharingSecretsAsync(uid, cancellationToken).ConfigureAwait(false);
        var body = new JsonObject { ["LinkIDs"] = new JsonArray(id) };
        using var answer = await SendAsync(HttpMethod.Post, $"v2/volumes/{Escape(volumeId)}/links", body, "the document's details", cancellationToken).ConfigureAwait(false);
        JsonElement? file = null;
        if (answer.RootElement.TryGetProperty("Links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (link.TryGetProperty("Link", out var details) && details.TryGetProperty("LinkID", out var linkId) && linkId.GetString() == id
                    && link.TryGetProperty("File", out var f) && f.ValueKind == JsonValueKind.Object)
                {
                    file = f;
                }
            }
        }

        if (file is not { } found
            || !found.TryGetProperty("ContentKeyPacket", out var packetText) || packetText.GetString() is not { Length: > 0 } packetBase64
            || !found.TryGetProperty("ContentKeyPacketSignature", out var signatureText) || signatureText.GetString() is not { Length: > 0 } armoredSignature)
        {
            throw new ServiceException("The Drive did not give this document's key, so it was not exported.");
        }

        return ContentKey(secrets.NodeKey, secrets.AddressKeys.Select(key => key.ToPublic()), packetBase64, armoredSignature);
    }

    /// <summary>
    /// A document's content key from its key packet, if the packet opens with the item's key and its signature (of the
    /// key itself) is by the item's key or one of the given address keys.
    /// </summary>
    internal static byte[] ContentKey(PgpPrivateKey itemKey, IEnumerable<PgpPublicKey> addressKeys, string packetBase64, string armoredSignature)
    {
        PgpSessionKey sessionKey;
        try
        {
            sessionKey = itemKey.DecryptSessionKey(Convert.FromBase64String(packetBase64));
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            throw new ServiceException("This document's key does not open with the item's own key, so it was not exported.");
        }

        using (sessionKey)
        {
            if (!sessionKey.TryGetCipher(out var cipher) || cipher != SymmetricCipher.Aes256)
            {
                throw new ServiceException("This document's key is not of the kind Proton's Docs use, so it was not exported.");
            }

            var raw = sessionKey.Export();
            var signers = new List<PgpPublicKey> { itemKey.ToPublic() };
            signers.AddRange(addressKeys);
            byte[] signature;
            try
            {
                signature = OpenPgpPackets.Dearmor(armoredSignature);
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or System.Security.Cryptography.CryptographicException)
            {
                throw new ServiceException("This document's key carries no signature DA Drive can read, so it was not exported.");
            }

            if (PgpVerifier.Verify(raw, signature, new PgpKeyRing(signers)).Status != PgpVerificationStatus.Ok)
            {
                throw new ServiceException("This document's key is not signed by the item's own key or yours: it may not be the one its owner made, so the document was not exported.");
            }

            return raw;
        }
    }

    /// <summary>The newest of the document's commits, as Proton's client takes it (the last listed); null if it has none.</summary>
    private async Task<string?> LatestCommitAsync(string id, CancellationToken cancellationToken)
    {
        using var meta = await SendAsync(HttpMethod.Get, $"{DocsPath(id)}/meta", null, "the document's details", cancellationToken).ConfigureAwait(false);
        if (!meta.RootElement.TryGetProperty("Document", out var document) || document.ValueKind != JsonValueKind.Object
            || !document.TryGetProperty("CommitIDs", out var commits) || commits.ValueKind != JsonValueKind.Array)
        {
            throw new ServiceException("Proton's Docs service gave no list of this document's versions, so it was not exported.");
        }

        var last = commits.EnumerateArray().LastOrDefault();
        if (last.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        return last.GetString() is { Length: > 0 and <= LongestId } commitId && IsId(commitId)
            ? commitId
            : throw new ServiceException("Proton's Docs service named a version of this document in a form DA Drive does not take, so it was not exported.");
    }

    private async Task<ReadOnlyMemory<byte>> CommitAsync(string id, string commitId, CancellationToken cancellationToken)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{DocsPath(id)}/commits/{Escape(commitId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ServiceException($"Proton's Docs service did not give the document (its answer: {(int)response.StatusCode}), so it was not exported.");
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(MostCommitBytes, () => new ServiceException("This document is larger than any DA Drive reads, so it was not exported."));
        await body.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);

        // The stream's own buffer: not copied once more.
        return new ReadOnlyMemory<byte>(limited.GetBuffer(), 0, (int)limited.Length);
    }

    /// <summary>
    /// Proton's Docs service: beside the Drive's on Proton's API host (<c>…/docs/</c> where the Drive's is <c>…/drive/</c>),
    /// as Proton's own Docs client reaches it, with the same session.
    /// </summary>
    private string DocsPath(string id) => $"../docs/volumes/{Escape(volumeId)}/documents/{Escape(id)}";

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, JsonObject? body, string what, CancellationToken cancellationToken)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ServiceException($"Proton did not give {what} (its answer: {(int)response.StatusCode}), so the document was not exported.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(4 * 1024 * 1024, () => new InvalidDataException($"The answer for {what} is larger than any real one"));
        await stream.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);

        try
        {
            return JsonDocument.Parse(limited.ToArray());
        }
        catch (JsonException)
        {
            throw new ServiceException($"Proton's answer for {what} could not be read, so the document was not exported.");
        }
    }

    private TrustedAddressKeys Keys() =>
        api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.Cryptography.IAddressKeyProvider>() as TrustedAddressKeys
        ?? throw new InvalidOperationException("DA Drive's own key checks are not in place");

    private static bool IsId(string id) => id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=');

    private static string Escape(string id) => Uri.EscapeDataString(id);
}
