// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// One way of telling whether two spellings are the same address, for every place that asks: whether an address is the
/// user's own, and under which name another's keys are kept (<see cref="PinnedKeys"/>).
/// </summary>
/// <remarks>
/// They were two ways: the user's own addresses were compared as given, without regard to case, and others' keys were
/// kept under the address trimmed and in lower case. A server could spell the user's address so that it was not taken
/// for theirs and yet kept under it (a space after it, or a letter that only becomes one of its letters in lower case,
/// as the Kelvin sign becomes "k"): a member's key, shown under that spelling, was then kept as an editor's under the
/// user's own address, and the user asked whether they themselves may edit (review of 1.0.0-beta.3). Whatever is
/// kept under an address is now that address everywhere: a spelling that folds into one of the user's own is the
/// user's own, which only the user's own keys answer for.
/// </remarks>
internal static class AddressName
{
    /// <summary>The address as it is compared and kept: trimmed, in lower case.</summary>
    public static string Normalized(string email) => email.Trim().ToLowerInvariant();

    /// <summary>Whether two spellings are the same address.</summary>
    public static bool Same(string? one, string? other) =>
        one is not null && other is not null && string.Equals(Normalized(one), Normalized(other), StringComparison.Ordinal);
}
