// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>
/// What went wrong, in DA Drive's own words. Text that comes with an error can carry what the server sent (names, IDs,
/// whole sentences), and a server that wants to can put words in front of the user that way ("sign in again at ...").
/// So nothing an error says is shown as it is: it is worded here from its kind, and the text goes to the detailed log
/// only. DA Drive's own refusals, which say what the user can do, are kept.
/// </summary>
internal static class Failures
{
    /// <summary>The refusals DA Drive itself makes; recognised wherever they come back, with whatever was put around them.</summary>
    private static readonly string[] OwnRefusals =
    [
        "Held: this file changed on the disk without being edited. Choose Restore or Keep in DA Drive.",
        "Many items are being removed or replaced on the Drive at once; they stay as they are until the user lets this go ahead",
        "Many items are being removed or replaced on this computer at once; they stay as they are until the user lets this go ahead",
        "A local sync folder is missing or has been replaced; nothing is removed from the Drive until that is resolved",
        "The folder is missing locally but was not seen being removed; it stays on the Drive until the user confirms",
        "Could not tell how much the removal would take away; it is tried again later",
        DADrive.Sync.Linux.FileSystem.NeverSynced.Refusal,
        DADrive.Sync.Linux.FileSystem.NeverSynced.ChangedRefusal,
        DADrive.Sync.Linux.FileSystem.NeverSynced.Excluded,
        DADrive.Sync.Linux.FileSystem.NeverSynced.FileRefusal,
        DADrive.Sync.Linux.FileSystem.NeverSynced.MoveNeedsDownload,
        DADrive.Sync.Linux.FileSystem.Writers.Refusal,
        DADrive.Sync.Linux.FileSystem.OnDemand.OnDemandStore.StillWrittenRefusal,
        DADrive.Sync.Linux.FileSystem.OnDemand.OnDemandStore.NotAsSyncedRefusal,
        DADrive.Sync.Linux.FileSystem.WatchingState.NotWatchingRefusal,
        DADrive.Sync.Linux.FileSystem.WatchingState.NewFileRefusal,
        Records.RecordsGate.HeldChangeRemovalText,
        ProtonDocuments.TakesNoContentText,
        DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.BecomesDocumentRefusal,
        Backend.DiskRoom.NoRoomText,
        DADrive.Sync.Safety.GuardedLocalFileSystemClientFactory.ArchiveReadOnly,
        DADrive.Sync.Safety.GuardedRemoteFileSystemClientFactory.ExcludedContents,
        DADrive.Sync.Safety.GuardedRemoteFileSystemClientFactory.ExcludedItem,
        DADrive.Sync.Safety.GuardedRemoteFileSystemClientFactory.ExclusionCheckTooLarge,
        DADrive.Sync.Safety.GuardedRemoteFileSystemClientFactory.ExclusionCheckTimedOut,

        // Encrypted folders (the layer and the guard): what the user can do something about.
        Encrypted.EncryptedFileSystemClient.LockedText,
        "Where this folder is on the Drive could not be made out for sure, so nothing was changed in it",
        Encrypted.BrowsingEncryptedFolders.NotAnsweredText,
        Encrypted.BrowsingEncryptedFolders.EncryptedButUnreadableText,
        "An item cannot be moved into or out of an encrypted folder: it would be left in the wrong form there",
        "This is an encrypted folder, which is synced only as a sync folder of its own",
        "marks an encrypted folder for DA Drive on every computer: it is not uploaded from a sync folder that is not encrypted",
        "The item was not made by DA Drive for this encrypted folder, or was changed since",
        "The content on the Drive does not open with this encrypted folder's key",
        "The name is longer than an encrypted folder can hold, or is not a name",
        "The file is larger than an encrypted folder can hold",
    ];

    /// <summary>
    /// What is said of an item Proton would not take into a folder because the folder holds as many as Proton allows
    /// (its code 200300), where the folder is the one being looked at. How many that is, Proton says nowhere, and no
    /// number is said here: about 30,000 files is reported by others, and on the test account one folder took more than
    /// 32,000 folders without a refusal (15 December 2026). What matters is that the item is said not to be there.
    /// </summary>
    internal const string FullFolderText =
        "Proton takes no more items in this folder: it lets one folder hold only so many, and does not say how many. Put it into another folder, or move some of what is here into one.";

    /// <summary>The same, of an item in a sync folder, in words that fit after its path.</summary>
    internal const string FullFolderWhy =
        "Proton takes no more items in the folder it is in: it lets one folder hold only so many, and does not say how many. Move some of what is in that folder into another folder and the rest goes up; until then it is only on this computer";

    /// <summary>An exception from a request the app made (the Drive page, a transfer), in words for the user.</summary>
    /// <param name="toDrive">Whether something was going up to the Drive (true) or coming down (false), where that is known.</param>
    public static string Describe(Exception exception, bool? toDrive = null) => exception switch
    {
        ServiceException or HeldItemException => exception.Message,

        // What the Drive page asked for is done once, there and then: nothing "is tried again", as the engine's own
        // work is. The words say what to do instead.
        FileSystemClientException failure when OwnRefusal(failure.Message) is null && AskedOnce(failure.ErrorCode) is { } once => once,
        FileSystemClientException failure => Describe(failure.ErrorCode, failure.Message, toDrive),
        CryptographicException => "It could not be read or verified, so DA Drive leaves it as it is.",
        HttpRequestException => "Proton could not be reached. Try again in a moment.",
        TimeoutException => "The Drive did not answer in time.",

        // A request given up at its own time limit comes as a cancellation nobody asked for (one the user stopped
        // never gets here): said as what it is. It read "It did not work (TaskCanceledException)", seen where the Drive
        // page was asked to list, and to upload into, a folder of some thirty thousand items.
        OperationCanceledException => "The Drive did not answer in time, so it was not done. Try again in a moment.",
        UnauthorizedAccessException => "That is not allowed here: the file or folder on this computer cannot be read or written.",
        Backend.NamedNotWrittenThroughException => Backend.NamedNotWrittenThroughException.Text,
        IOException => "A file on this computer could not be read or written.",
        _ => $"It did not work ({exception.GetType().Name}).",
    };

    private static string? AskedOnce(FileSystemErrorCode code) => code switch
    {
        FileSystemErrorCode.SharingViolation => "It is in use just now. Try again in a moment.",
        FileSystemErrorCode.UnauthorizedAccess => "That is not allowed there.",
        FileSystemErrorCode.IdentityMismatch or FileSystemErrorCode.MetadataMismatch or FileSystemErrorCode.TransferAbortedDueToFileChange =>
            "It changed just then, here or on the Drive. Look again, and try once more.",
        FileSystemErrorCode.TimedOut => "The Drive did not answer in time. Try again in a moment.",
        FileSystemErrorCode.Offline or FileSystemErrorCode.NetworkError => "Proton could not be reached. Try again in a moment.",
        FileSystemErrorCode.LastWriteTimeTooRecent => "The file changed moments ago. Try again in a moment.",
        FileSystemErrorCode.RateLimited => "Proton asked to slow down. Try again in a moment.",
        FileSystemErrorCode.ServerError => "Proton's servers had a problem. Try again in a moment.",
        _ => null,
    };

    /// <summary>
    /// Which part of an item did not check out ("its hash key is not verified (NoVerifier)"), from the words DA Drive's
    /// patches put in the error. The rest of that text (the item's ID) comes from the server and is left out.
    /// </summary>
    public static string WhatFailed(CryptographicException exception)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            exception.Message,
            @"^The (?<what>[a-z ]{1,40}) of [a-z]{1,10} \S{1,200} could not be verified \((?<status>[A-Za-z]{1,30})\)$");

        if (match.Success)
        {
            return $"its {match.Groups["what"].Value} is not verified: {match.Groups["status"].Value}";
        }

        // An item's parts that fail, gathered (Proton's readers as DA Drive changes them): their words are DA Drive's own,
        // and only they are taken, never the ID before them.
        var parts = System.Text.RegularExpressions.Regex.Match(
            exception.Message,
            @"^The [a-z]{1,10} \S{1,200} could not be verified: (?<parts>[a-z ,]{1,400})$");

        return parts.Success ? parts.Groups["parts"].Value : "it could not be decrypted or verified";
    }

    /// <summary>Why an item in the Drive's trash could not be put back, from Proton's answer for it (of which only the number is shown).</summary>
    public static string DescribeRestore(Exception exception) => exception switch
    {
        Proton.Sdk.Api.ProtonApiException { Code: 2500 } => "Something of the same name is now in the folder it was in. Rename or move that one first, then restore this.",
        Proton.Sdk.Api.ProtonApiException { Code: 2501 } => "It is no longer in the trash, or the folder it was in is gone or in the trash itself (then restore that folder first).",
        Proton.Sdk.Api.ProtonApiException api => $"Proton did not put it back (its answer: {api.Code}).",
        ArgumentException or InvalidDataException => "Proton did not put it back.",
        _ => Describe(exception),
    };

    /// <summary>Why an item in the Drive's trash could not be deleted for good.</summary>
    public static string DescribeTrashDelete(Exception exception) => exception switch
    {
        Proton.Sdk.Api.ProtonApiException { Code: 2501 } => "It is no longer in the trash.",
        Proton.Sdk.Api.ProtonApiException api => $"Proton did not delete it (its answer: {api.Code}).",
        ArgumentException or InvalidDataException => "Proton did not delete it.",
        _ => Describe(exception),
    };

    /// <summary>Why the sync engine could not do something, from what it reported.</summary>
    /// <param name="toDrive">Whether it was going up to the Drive (true) or coming down to this computer (false), where that is known: it says which of the two is full.</param>
    public static string Describe(FileSystemErrorCode code, string? message, bool? toDrive = null) =>
        OwnRefusal(message) ?? (code is FileSystemErrorCode.FreeSpaceExceeded && toDrive is { } up ? $"There is {NoSpace(up)}." : Describe(code));

    /// <summary>Which side has no room for a file, in words that fit into a sentence.</summary>
    internal static string NoSpace(bool? toDrive) => toDrive switch
    {
        true => "not enough space left on your Drive",
        false => "not enough space on this computer's disk",
        null => "not enough space",
    };

    /// <summary>Whether an error is one of the refusals DA Drive itself makes (which are shown where the user can answer them).</summary>
    public static bool IsOwnRefusal(string? message) => OwnRefusal(message) is not null;

    // The refusal's own words are what is shown: never the text around it, which may be the server's.
    private static string? OwnRefusal(string? message) =>
        message is null ? null : OwnRefusals.FirstOrDefault(refusal => message.Contains(refusal, StringComparison.Ordinal)) is { } own ? Sentence(own) : null;

    private static string Sentence(string refusal) =>
        refusal.StartsWith("marks an encrypted folder", StringComparison.Ordinal)
            ? $"A file called {DADrive.Encryption.FolderHeader.FileName} {refusal}."
            : refusal.EndsWith('.') ? refusal : refusal + ".";

    private static string Describe(FileSystemErrorCode code) => code switch
    {
        FileSystemErrorCode.PathNotFound or FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.DirectoryNotFound => "It is no longer there.",
        FileSystemErrorCode.SharingViolation => "It is in use; it is tried again later.",
        FileSystemErrorCode.UnauthorizedAccess => "Not allowed, or held for your answer; it is tried again later.",
        FileSystemErrorCode.DuplicateName => "Something of the same name is already there.",
        FileSystemErrorCode.InvalidName => "The name cannot be used.",
        FileSystemErrorCode.IdentityMismatch or FileSystemErrorCode.MetadataMismatch or FileSystemErrorCode.TransferAbortedDueToFileChange =>
            "It changed while it was being synced; it is tried again.",
        FileSystemErrorCode.TooManyChildren => FullFolderText,
        FileSystemErrorCode.TimedOut => "It took too long; it is tried again later.",
        FileSystemErrorCode.Offline or FileSystemErrorCode.NetworkError => "Proton could not be reached; it is tried again later.",
        FileSystemErrorCode.FreeSpaceExceeded => "There is not enough space.",
        FileSystemErrorCode.Cancelled => "It was stopped.",
        FileSystemErrorCode.IntegrityFailure or FileSystemErrorCode.CyclicRedundancyCheck =>
            "Its content did not check out, so it was not used.",
        FileSystemErrorCode.LastWriteTimeTooRecent => "It changed moments ago; it goes up shortly.",
        FileSystemErrorCode.ReadOnlyRoot or FileSystemErrorCode.ReadOnlyFile => "It cannot be changed here.",
        FileSystemErrorCode.RateLimited => "Proton asked to slow down; it is tried again later.",
        FileSystemErrorCode.ServerError => "Proton's servers had a problem; it is tried again later.",
        FileSystemErrorCode.LocalStorageError => "A file on this computer could not be read or written.",
        _ => "It did not work; it is tried again later.",
    };
}
