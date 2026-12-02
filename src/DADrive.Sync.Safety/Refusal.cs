// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.Safety;

/// <summary>
/// A refusal DA Drive itself makes of something the sync engine asked for (a hold, a guard), with its words. The
/// engine tells of a failure by its kind only, and leaves out what the failure said, unless it is marked as saying it
/// with authority: unmarked, every hold of DA Drive's came out as the same "not allowed" in the list of activity, with
/// nothing of why. The words are DA Drive's own, never the server's; whoever shows them still shows only the ones it
/// knows to be DA Drive's.
/// </summary>
public static class Refusal
{
    /// <param name="words">Why, in DA Drive's own words.</param>
    /// <param name="code">What the engine is to do about it (try again later, mostly).</param>
    public static FileSystemClientException<TId> Of<TId>(string words, FileSystemErrorCode code, TId? id)
        where TId : IEquatable<TId> =>
        new(words, code, id, new Words(words)) { IsInnerExceptionMessageAuthoritative = true };

    /// <summary>Carries the words to where the engine takes them from.</summary>
    private sealed class Words(string words) : Exception(words);
}
