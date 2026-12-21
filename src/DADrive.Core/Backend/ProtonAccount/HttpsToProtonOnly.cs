// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>A request refused because it would not go over HTTPS to Proton, or would go to Proton's reports.</summary>
public sealed class RefusedAddressException(string message) : HttpRequestException(message);

/// <summary>
/// Refuses any request that would not go over HTTPS to <c>proton.me</c> or one of its subdomains, and any to the
/// addresses where Proton takes reports, statistics and metrics, before anything is sent. It sits in front of every
/// HTTP client of Proton's API layer, the SDK's included.
/// </summary>
/// <remarks>
/// <para>
/// Most addresses come from DA Drive's own settings, which are checked when the API layer is built. Some
/// come from the server: the storage addresses that file blocks are uploaded to and downloaded from are
/// taken from Proton's answers as they are, with no check of their scheme or host. A server that handed out
/// a plain <c>http://</c> address, or another host, would otherwise be followed, with the block and its
/// upload or download token.
/// </para>
/// <para>
/// Proton's API layer, put together as its Windows app has it, makes clients for usage statistics and metrics
/// (<c>/data/v1/stats/multiple</c>, <c>/data/v1/metrics</c>), for reports of failed pin checks
/// (<c>/core/v4/reports/tls</c>) and for bug reports (<c>/core/v4/reports/bug</c>); its crash reports go under
/// <c>/core/v4/reports/</c> too. DA Drive uses none of them and nothing of its own is there, so whatever might still
/// call one, its request goes no further: nothing under <c>/data/</c> or <c>/core/v4/reports/</c> is sent.
/// </para>
/// </remarks>
internal sealed class HttpsToProtonOnly(ILogger? logger = null) : DelegatingHandler
{
    private const string Domain = "proton.me";

    public static bool IsAllowed(Uri? address) =>
        address is { IsAbsoluteUri: true } &&
        address.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(address.UserInfo) &&
        (address.IdnHost.Equals(Domain, StringComparison.OrdinalIgnoreCase) ||
         address.IdnHost.EndsWith("." + Domain, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the address is one of Proton's for reports, statistics and metrics: a path under <c>/data/</c> or
    /// <c>/core/v4/reports/</c> (or the same under <c>/api/</c>, as Proton's web addresses have it), read as a server
    /// may read it: escapes undone, case and empty or dot steps not counting.
    /// </summary>
    public static bool IsReporting(Uri address)
    {
        var steps = new List<string>();
        foreach (var step in Uri.UnescapeDataString(address.AbsolutePath).Split('/', '\\'))
        {
            if (step == "..")
            {
                if (steps.Count > 0)
                {
                    steps.RemoveAt(steps.Count - 1);
                }
            }
            else if (step is not ("" or "."))
            {
                steps.Add(step);
            }
        }

        if (steps.Count > 0 && Is(steps[0], "api"))
        {
            steps.RemoveAt(0);
        }

        return (steps.Count >= 1 && Is(steps[0], "data"))
            || (steps.Count >= 3 && Is(steps[0], "core") && Is(steps[1], "v4") && Is(steps[2], "reports"));

        static bool Is(string step, string name) => step.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Check(request.RequestUri) is { } refused
            ? Task.FromException<HttpResponseMessage>(refused)
            : base.SendAsync(request, cancellationToken);

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Check(request.RequestUri) is { } refused ? throw refused : base.Send(request, cancellationToken);

    // The address itself is not repeated: a hostile one could carry anything.
    private RefusedAddressException? Check(Uri? address)
    {
        if (!IsAllowed(address))
        {
            return new($"Refused a request that would not go over HTTPS to Proton (scheme {address?.Scheme ?? "none"})");
        }

        if (IsReporting(address!))
        {
            logger?.LogWarning("Refused a request to Proton's reports, statistics or metrics: DA Drive sends none");

            return new("Refused a request to Proton's reports, statistics or metrics: DA Drive sends none");
        }

        return null;
    }
}
