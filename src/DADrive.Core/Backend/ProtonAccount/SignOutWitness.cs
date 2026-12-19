// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// What became of the last request to end the session at Proton (<c>DELETE /auth/v4</c>). Proton's code forgets the
/// session whatever the answer, and tells no one whether Proton ended it: a request that never got there (no network,
/// Proton not answering) becomes a failed answer, which it drops, and nothing is thrown. Signing out then said nothing,
/// as if Proton had ended the session, when it may still be valid there (review of the manual, 19 December).
/// </summary>
internal sealed class SignOutWitness
{
    private const int NoneSeen = 0;
    private const int Ended = 1;
    private const int NotEnded = 2;

    private int _outcome;

    /// <summary>
    /// Whether Proton ended the session, as far as the request to end it shows: true if it answered that request with
    /// success, false if the request failed or was refused, null if none was sent since <see cref="Forget"/> (there was
    /// no session to end, or Proton had ended it already).
    /// </summary>
    public bool? Outcome => Volatile.Read(ref _outcome) switch
    {
        Ended => true,
        NotEnded => false,
        _ => null,
    };

    /// <summary>Before a sign-out: what an earlier one came to says nothing of this one.</summary>
    public void Forget() => Volatile.Write(ref _outcome, NoneSeen);

    internal void Saw(bool ended) => Volatile.Write(ref _outcome, ended ? Ended : NotEnded);

    internal static bool IsSignOut(HttpRequestMessage request) =>
        request.Method == HttpMethod.Delete
        && request.RequestUri?.AbsolutePath.EndsWith("/auth/v4", StringComparison.Ordinal) == true;
}

/// <summary>
/// Tells a <see cref="SignOutWitness"/> what became of each request to end the session. Above Proton's own handlers,
/// so that it sees the request's last outcome, after any tries again.
/// </summary>
internal sealed class SignOutWitnessHandler(SignOutWitness witness) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!SignOutWitness.IsSignOut(request))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            witness.Saw(response.IsSuccessStatusCode);

            return response;
        }
        catch
        {
            witness.Saw(false);

            throw;
        }
    }
}
