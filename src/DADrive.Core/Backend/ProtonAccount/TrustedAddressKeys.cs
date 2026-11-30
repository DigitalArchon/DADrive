// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Cryptography.Pgp;
using Proton.Drive.Sdk.Sync.Client;
using Proton.Drive.Sdk.Sync.Client.Cryptography;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The one place where both of Proton's clients (its Windows sync client and the Drive SDK) learn which keys
/// belong to an email address, narrowed to keys DA Drive can actually trust.
/// </summary>
/// <remarks>
/// <para>
/// Proton's provider answers from what the server lists. For your own addresses that includes keys that did not
/// unlock (a server can list a key of its own that you could never have made) and, for anyone else, the keys the
/// server's key directory returns, unverified ones included. Every signature check in both clients gets its keys
/// here, so a server that can add a key here can make anything look signed by you.
/// </para>
/// <para>Here, a key counts only if it is yours and unlocked with your user key:</para>
/// <list type="bullet">
/// <item>your addresses' keys that unlocked (with the patched provider, that also means the key's token carried a
/// valid signature by your user key, so a key the server made and encrypted to you does not count);</item>
/// <item>the primary key of an address is always one of those, whichever key the server marked primary;</item>
/// <item>emails are compared without regard to case (the server could otherwise spell yours differently and so
/// reach its key directory);</item>
/// <item>nobody else's keys, until DA Drive keeps keys of its own for other people (pinned, not taken from the
/// server).</item>
/// </list>
/// </remarks>
internal sealed class TrustedAddressKeys(IAddressKeyProvider proton, IAddressApiClient addresses) : IAddressKeyProvider
{
    private readonly SemaphoreSlim _listing = new(1, 1);
    private IReadOnlyList<(string Id, string Email)>? _ownAddresses;

    public async Task<Address> GetAddressAsync(string addressId, CancellationToken cancellationToken) =>
        Trusted(await proton.GetAddressAsync(addressId, cancellationToken).ConfigureAwait(false));

    public async Task<Address> GetUserDefaultAddressAsync(CancellationToken cancellationToken) =>
        Trusted(await proton.GetUserDefaultAddressAsync(cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyCollection<AddressKey>> GetAddressKeysAsync(IReadOnlyCollection<string> addressIds, CancellationToken cancellationToken)
    {
        var keys = await proton.GetAddressKeysAsync(addressIds, cancellationToken).ConfigureAwait(false);

        return [.. keys.Where(k => k.PrivateKeyIsUnlocked)];
    }

    public async Task<IReadOnlyList<PgpPublicKey>> GetPublicKeysForEmailAddressAsync(string emailAddress, CancellationToken cancellationToken)
    {
        var own = await OwnAddressesAsync(cancellationToken).ConfigureAwait(false);
        var ids = own.Where(a => string.Equals(a.Email, emailAddress, StringComparison.OrdinalIgnoreCase)).Select(a => a.Id).ToList();
        if (ids.Count == 0)
        {
            // Someone else's address: no key is trusted that DA Drive did not pin itself, and it pins none yet.
            return [];
        }

        var keys = await GetAddressKeysAsync(ids, cancellationToken).ConfigureAwait(false);

        return [.. keys.Select(k => k.PrivateKey.ToPublic())];
    }

    public void ClearUserAddressesCache()
    {
        _ownAddresses = null;
        proton.ClearUserAddressesCache();
    }

    /// <summary>The address with only its unlocked keys, and an unlocked one as its primary key.</summary>
    private static Address Trusted(Address address)
    {
        var primary = address.Keys[address.PrimaryKeyIndex];
        var keys = address.Keys.Where(k => k.PrivateKeyIsUnlocked).ToList();
        if (keys.Count == 0)
        {
            throw new UnknownUserAddressException(address.Id);
        }

        var primaryIndex = primary.PrivateKeyIsUnlocked ? keys.IndexOf(primary) : 0;

        return address with { Keys = keys.AsReadOnly(), PrimaryKeyIndex = primaryIndex };
    }

    private async Task<IReadOnlyList<(string Id, string Email)>> OwnAddressesAsync(CancellationToken cancellationToken)
    {
        if (_ownAddresses is { } known)
        {
            return known;
        }

        await _listing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ownAddresses is null)
            {
                var response = await addresses.GetAddressesAsync(cancellationToken).ThrowOnFailure().ConfigureAwait(false);
                _ownAddresses = [.. response.Addresses.Select(a => (a.Id, a.EmailAddress))];
            }

            return _ownAddresses;
        }
        finally
        {
            _listing.Release();
        }
    }
}
