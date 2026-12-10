// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// The user's word about editors, as <see cref="PinnedKeys"/> keeps it: whom they were asked about and what they said,
/// by address (a share's ID is the server's to choose), and the keys they said are a person's.
/// </summary>
public sealed class PinnedKeysTests : IDisposable
{
    private const string Friend = "friend@proton.me";

    private readonly PgpPrivateKey _key = ServerCrypto.NewKey(Friend);
    private readonly PgpPrivateKey _newKey = ServerCrypto.NewKey(Friend);

    public void Dispose()
    {
        _key.Dispose();
        _newKey.Dispose();
    }

    /// <summary>Pins with the friend met, their first key pinned and proven an editor's, and roles checked.</summary>
    private PinnedKeys Proven()
    {
        var pins = new PinnedKeys(null, NullLogger.Instance) { CheckRoles = true };
        pins.Trusted(Friend, [_key.ToPublic()]);
        Assert.True(pins.MarkMember(Friend, [OpenPgpPackets.Fingerprint(_key.ToPublic())]));

        return pins;
    }

    /// <summary>
    /// Review of 1.0.0-beta.3: "not an editor" was kept for the share's ID, which the server chooses: the same share
    /// under another ID asked again, as often as the server liked.
    /// </summary>
    [Fact]
    public void Not_an_editor_is_the_users_word_for_the_address_whatever_the_share_is_called_next()
    {
        var pins = Proven();
        Assert.False(pins.EditorOnUsersWord(Friend, "share-1"));
        Assert.Equal([Friend], pins.EditorsToConfirm);

        Assert.True(pins.AnswerAboutEditor(Friend, editor: false));
        Assert.Empty(pins.EditorsToConfirm);

        Assert.False(pins.EditorOnUsersWord(Friend, "share-2"));
        Assert.Empty(pins.EditorsToConfirm);
        Assert.Empty(pins.MemberKeys(Friend));

        // Until DA Drive makes them one.
        pins.GrantEditor(Friend, "share-2");
        Assert.True(pins.EditorOnUsersWord(Friend, "share-3"));
        Assert.Single(pins.MemberKeys(Friend));
    }

    /// <summary>Review of 1.0.0-beta.3: every share ID the server named was kept, and each said to the app as a change.</summary>
    [Fact]
    public void Someone_asked_about_is_asked_about_once_however_many_shares_the_server_names()
    {
        var pins = Proven();
        var said = 0;
        pins.Changed += (_, _) => said++;
        for (var share = 0; share < 500; share++)
        {
            Assert.False(pins.EditorOnUsersWord(Friend, $"share-{share}"));
        }

        Assert.Equal(1, said);
        Assert.Equal([Friend], pins.EditorsToConfirm);

        // "Yes" counts, with no more kept than is needed to count.
        Assert.True(pins.AnswerAboutEditor(Friend, editor: true));
        Assert.True(pins.EditorOnUsersWord(Friend, "share-501"));
        Assert.Single(pins.MemberKeys(Friend));
    }

    /// <summary>
    /// Review of 1.0.0-beta.3: a new key the user said is the person's counted as an editor's only if the person was
    /// proven one already. Said before the first proof, it never came to count, and what it signed stayed held.
    /// </summary>
    [Fact]
    public void A_key_the_user_said_is_the_persons_before_they_were_proven_counts_once_they_are()
    {
        var pins = new PinnedKeys(null, NullLogger.Instance);
        var first = OpenPgpPackets.Fingerprint(_key.ToPublic());
        var later = OpenPgpPackets.Fingerprint(_newKey.ToPublic());
        pins.Trusted(Friend, [_key.ToPublic()]);
        Assert.Single(pins.Trusted(Friend, [_key.ToPublic(), _newKey.ToPublic()]));
        Assert.True(pins.TrustChanged(Friend));
        Assert.Empty(pins.MemberKeys(Friend));

        Assert.True(pins.MarkMember(Friend, [first]));
        Assert.Equal(new[] { first, later }.Order(), pins.MemberKeys(Friend).Order());
    }

    /// <summary>A key merely listed when the address was first met, and not proven, still does not count (review of 10 December, E1).</summary>
    [Fact]
    public void A_key_only_listed_when_the_address_was_first_met_does_not_count_with_the_proven_one()
    {
        var pins = new PinnedKeys(null, NullLogger.Instance);
        pins.Trusted(Friend, [_key.ToPublic(), _newKey.ToPublic()]);
        Assert.True(pins.MarkMember(Friend, [OpenPgpPackets.Fingerprint(_key.ToPublic())]));
        Assert.Equal([OpenPgpPackets.Fingerprint(_key.ToPublic())], pins.MemberKeys(Friend));
    }

    /// <summary>
    /// Review of 1.0.0-beta.3: whether an address is the user's own, and the name another's keys are kept under, are
    /// told the one way: a spelling kept under the user's address is the user's address.
    /// </summary>
    [Theory]
    [InlineData("kevin@proton.me", "Kevin@Proton.me")]
    [InlineData("kevin@proton.me", " kevin@proton.me ")]
    [InlineData("kevin@proton.me", "\u212Aevin@proton.me")] // The Kelvin sign: "k" in lower case, and no "K" without regard to case.
    public void A_spelling_kept_under_an_address_is_that_address(string address, string spelling)
    {
        Assert.Equal(AddressName.Normalized(address), AddressName.Normalized(spelling));
        Assert.True(AddressName.Same(address, spelling));
        Assert.False(AddressName.Same(address, "kevin@proton.ch"));
    }
}
