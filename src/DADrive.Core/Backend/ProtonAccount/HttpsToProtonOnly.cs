// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>A request refused because it would not go over HTTPS to Proton.</summary>
public sealed class RefusedAddressException(string message) : HttpRequestException(message);

/// <summary>
/// Refuses any request that would not go over HTTPS to <c>proton.me</c> or one of its subdomains, before
/// anything is sent. It sits in front of every HTTP client of Proton's API layer, the SDK's included.
/// </summary>
/// <remarks>
/// Most addresses come from DA Drive's own settings, which are checked when the API layer is built. Some
/// come from the server: the storage addresses that file blocks are uploaded to and downloaded from are
/// taken from Proton's answers as they are, with no check of their scheme or host. A server that handed out
/// a plain <c>http://</c> address, or another host, would otherwise be followed, with the block and its
/// upload or download token.
/// </remarks>
internal sealed class HttpsToProtonOnly : DelegatingHandler
{
    private const string Domain = "proton.me";

    public static bool IsAllowed(Uri? address) =>
        address is { IsAbsoluteUri: true } &&
        address.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(address.UserInfo) &&
        (address.IdnHost.Equals(Domain, StringComparison.OrdinalIgnoreCase) ||
         address.IdnHost.EndsWith("." + Domain, StringComparison.OrdinalIgnoreCase));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        IsAllowed(request.RequestUri)
            ? base.SendAsync(request, cancellationToken)
            : Task.FromException<HttpResponseMessage>(Refused(request.RequestUri));

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        IsAllowed(request.RequestUri) ? base.Send(request, cancellationToken) : throw Refused(request.RequestUri);

    // The address itself is not repeated: a hostile one could carry anything.
    private static RefusedAddressException Refused(Uri? address) =>
        new($"Refused a request that would not go over HTTPS to Proton (scheme {address?.Scheme ?? "none"})");
}
