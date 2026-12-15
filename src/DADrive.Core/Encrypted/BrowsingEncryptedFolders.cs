// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Encrypted;

/// <summary>
/// Says which encrypted folder an item is in, for the Drive page, whose view is of the whole Drive: an item is in an
/// encrypted folder when a folder it is in, or under, is one.
/// </summary>
/// <remarks>
/// <para>
/// A folder is encrypted when it holds a header file, wherever on the Drive it is: encrypted folders are made at the
/// top of the Drive only, but one moved under another folder (in Proton's web app, say) still holds encrypted items,
/// and a plain item put into it from here is the one thing never to happen. So every folder on the way up is looked at.
/// For those set up on this computer the key is at hand. For any other, the header is read and opened with the DA Drive
/// code, if this computer has it. Without the code, or with a header the code does not open, the folder is
/// <see cref="EncryptedFolder.Locked"/>: its items are shown held and nothing in it can be changed.
/// </para>
/// <para>
/// A folder found encrypted stays so for this session, whatever the Drive says later, and so does every folder found
/// inside it: one listed there under a name the folder's key encrypted, or reached from it. One found plain is looked
/// at again after a while; a folder at the top of the Drive soon, when something is about to go into it: that is
/// where another computer makes a folder encrypted, at any time. Where the Drive's answers do not add up, nothing is changed.
/// </para>
/// <para>
/// What this cannot do, for an item it has not met in a listing since DA Drive started:
/// </para>
/// <list type="bullet">
/// <item>The item is placed by what the Drive says its parent is. A server that has the account's keys can say that
/// falsely (one that has not cannot: Proton's own encryption refuses it), and have an item inside an encrypted folder
/// taken as plain.</item>
/// <item>An encrypted folder that is not set up on this computer is known only by its header. A server that leaves
/// the header out of the folder's listing the first time the folder is looked at has it taken as plain. (One set up
/// here is known by its key, and this does not touch it.)</item>
/// </list>
/// <para>
/// Against the second, a change under a folder at the top of the Drive that holds no header goes ahead only where this
/// computer knows for good that the folder is plain (<see cref="TopFolderAnswers"/>: the user said so, or it was made
/// plain here); a folder whose header was seen once stays encrypted, and one not known is asked about first.
/// </para>
/// </remarks>
internal sealed class BrowsingEncryptedFolders : IEncryptedFolders, IEncryptionWitness, IDisposable
{
    /// <summary>How long what was found of a folder is used.</summary>
    internal static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long "this folder at the top of the Drive is not encrypted" is used when something is about to go to the
    /// Drive: a plain item put into a folder that another computer has just made encrypted is the one thing never to
    /// happen. (Below the top no folder is made encrypted: one is there only by having been moved.)
    /// </summary>
    internal static readonly TimeSpan TopKeptFor = TimeSpan.FromSeconds(20);

    /// <summary>The most folders remembered; beyond it what was found plain is dropped.</summary>
    private const int FoldersKept = 5000;

    /// <summary>The most folders remembered as inside an encrypted folder: those are not dropped for room.</summary>
    internal int InsideKept { get; init; } = 200_000;

    private readonly IFileSystemClient<string> _drive;
    private readonly string _driveRootId;
    internal Func<string, bool>? ComputerRoot { get; init; }
    private readonly Func<string, EncryptedFolder?> _keptHere;
    private readonly Func<DADriveCode?> _code;
    private readonly Func<string, string?>? _insideHere;
    private readonly Func<string, bool?>? _topKnown;
    private readonly Action<string>? _headerAtTop;
    private readonly TimeProvider _clock;

    /// <summary>The encrypted folder (by its ID) a folder was found to be in, or none, and when. "In one" is for the session.</summary>
    private readonly ConcurrentDictionary<string, (string? RootId, long At)> _scopeOf = new(StringComparer.Ordinal);

    /// <summary>What a folder was found to be itself when it was looked at for a header, and when.</summary>
    private readonly ConcurrentDictionary<string, (EncryptedFolder? Folder, long At)> _looked = new(StringComparer.Ordinal);

    /// <summary>The looks at folders going on now: asked for by several at once, one look is taken.</summary>
    private readonly ConcurrentDictionary<string, Lazy<Task<EncryptedFolder?>>> _looking = new(StringComparer.Ordinal);

    /// <summary>How long one look at a folder (a listing, and a header read) is given.</summary>
    private static readonly TimeSpan LookLimit = TimeSpan.FromSeconds(60);

    /// <summary>How many "plain" findings were added since the last time they were dropped for room: roughly.</summary>
    private int _plainScopes;
    private int _plainLooked;

    /// <summary>How many of a folder's names are looked at to tell whether a header found in it is its own.</summary>
    private const int NamesLookedAt = 300;

    private volatile bool _closed;

    /// <summary>What listings found could no longer all be remembered: a server can list any number of items.</summary>
    private volatile bool _full;

    /// <param name="drive">Proton's client as it is, below the encryption.</param>
    /// <param name="keptHere">The key of an encrypted folder set up on this computer, by the ID of its Drive folder; null if it is not one.</param>
    /// <param name="code">The DA Drive code this computer has, if any.</param>
    /// <param name="insideHere">The ID of the encrypted folder set up on this computer that a folder is known to be inside (from what its sync has listed); null if not known.</param>
    /// <param name="clock">What ages are measured with: the system's steady clock unless a test gives its own.</param>
    /// <param name="topKnown">
    /// What this computer knows for good of a folder at the top of the Drive: encrypted (true), plain (false), or nothing
    /// (null). Given, a change under a folder at the top that holds no header goes ahead only where it is known plain.
    /// </param>
    /// <param name="headerAtTop">Told of a folder at the top of the Drive found to hold a header: kept as encrypted for good.</param>
    public BrowsingEncryptedFolders(
        IFileSystemClient<string> drive,
        string driveRootId,
        Func<string, EncryptedFolder?> keptHere,
        Func<DADriveCode?> code,
        Func<string, string?>? insideHere = null,
        TimeProvider? clock = null,
        Func<string, bool?>? topKnown = null,
        Action<string>? headerAtTop = null)
    {
        _topKnown = topKnown;
        _headerAtTop = headerAtTop;
        _drive = drive;
        _driveRootId = driveRootId;
        _keptHere = keptHere;
        _code = code;
        _insideHere = insideHere;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The encrypted folders this view has opened since it was made (with the code, from their headers): their keys are at hand.</summary>
    internal IReadOnlyList<EncryptedFolder> Opened => [.. _looked.Values.Where(found => found.Folder is { Locked: false }).Select(found => found.Folder!)];

    /// <summary>A folder found encrypted whose key is not at hand: its header did not open with the code here, or there is no code.</summary>
    public bool IsLocked(string id) =>
        _keptHere(id) is null && _looked.TryGetValue(id, out var found) && found.Folder is { Locked: true };

    public bool IsRoot(string id) =>
        _keptHere(id) is not null || (_looked.TryGetValue(id, out var found) && found.Folder is not null);

    /// <summary>The Drive page's view is of the whole Drive: an item it cannot place is in no encrypted folder.</summary>
    public EncryptedFolder? WhenUnknown => null;

    public async ValueTask<EncryptedFolder?> OfChildrenAsync(string folderId, bool toChange, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        if (folderId == _driveRootId)
        {
            return null;
        }

        var known = _scopeOf.TryGetValue(folderId, out var before) && (before.RootId is not null || Fresh(before.At, KeptFor));
        if (known && before.RootId is { } inside && await EncryptedHereAsync(inside, KeptFor, cancellationToken).ConfigureAwait(false) is { } pinned)
        {
            // In an encrypted folder: for the session, whatever the Drive says of where it is now.
            ThrowIfClosed();

            return pinned;
        }

        if (known && before.RootId is null && !toChange)
        {
            return null;
        }

        var found = await FindAsync(folderId, toChange, cancellationToken).ConfigureAwait(false);
        ThrowIfClosed();

        // Found in an encrypted folder before, and not now (or in another): the Drive has changed its answer.
        // Nothing goes to the Drive on the strength of that.
        if (known && before.RootId is not null && before.RootId != found?.RootId && toChange)
        {
            throw Unplaceable();
        }

        // Found plain by asking the Drive, with what listings showed no longer all remembered: not to be changed on that.
        if (found is null && toChange && _full)
        {
            throw Unplaceable();
        }

        Remember(folderId, found?.RootId);

        return found;
    }

    /// <summary>
    /// A folder listed inside an encrypted folder, under a name that folder's key encrypted: it is in it, for the
    /// session. (So a folder the user comes to by opening folders is placed by what was listed, not by asking the Drive
    /// again where it is.)
    /// </summary>
    void IEncryptionWitness.Inside(string rootId, string folderId)
    {
        if (!_closed && IsRoot(rootId) && !BulkListing.IsUnderWay)
        {
            Remember(folderId, rootId);
        }
    }

    void IEncryptionWitness.Foreign(string rootId, string id, string? parentId, ForeignReason reason, bool inFolderForSure)
    {
        // Shown as held where it is listed; nothing is counted for the Drive page.
    }

    /// <summary>An item listed inside an encrypted folder, under a name that folder's key encrypted: in it, for the session.</summary>
    void IEncryptionWitness.Passed(string rootId, string id, bool content)
    {
        // Not what a reading of whole trees lists, which changes nothing: see BulkListing.
        if (!_closed && id != rootId && IsRoot(rootId) && !BulkListing.IsUnderWay)
        {
            Remember(id, rootId);
        }
    }

    void IEncryptionWitness.Header(string rootId, string headerId, bool listed)
    {
    }

    void IEncryptionWitness.Root(string rootId, string? parentId)
    {
    }

    private void Remember(string id, string? rootId)
    {
        if (rootId is null && Interlocked.Increment(ref _plainScopes) > FoldersKept)
        {
            // Only what was found plain is dropped for room.
            Interlocked.Exchange(ref _plainScopes, 0);
            foreach (var (known, was) in _scopeOf)
            {
                if (was.RootId is null)
                {
                    _scopeOf.TryRemove(known, out _);
                }
            }
        }

        if (_scopeOf.Count >= InsideKept)
        {
            // No room to remember what this listing found. From here on a folder not met before can only be placed by
            // what the Drive says of where it is, which is the one thing a change must not go by: nothing more is
            // changed on the Drive's word for the rest of this session (see OfChildrenAsync).
            _full = true;

            return;
        }

        var now = _clock.GetTimestamp();
        _scopeOf.AddOrUpdate(id, (rootId, now), (_, was) => was.RootId is not null && rootId is null ? was : (rootId, now));
    }

    public async ValueTask<EncryptedFolder?> OfItemAsync(string itemId, string? saidParentId, bool toChange, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        if (itemId == _driveRootId)
        {
            return null;
        }

        // Met before in an encrypted folder (listed there, or made there): in it, whatever parent is said for it now.
        if (!IsRoot(itemId)
            && _scopeOf.TryGetValue(itemId, out var met) && met.RootId is { } inside && inside != itemId
            && await EncryptedHereAsync(inside, KeptFor, cancellationToken).ConfigureAwait(false) is { } pinned)
        {
            ThrowIfClosed();

            return pinned;
        }

        var parent = saidParentId;
        if (parent is not { Length: > 0 })
        {
            parent = (await _drive.GetInfoAsync(NodeInfo<string>.Empty().WithId(itemId), cancellationToken).ConfigureAwait(false)).ParentId;
        }

        if (parent is not { Length: > 0 })
        {
            // Nowhere, by the Drive's word: shown as it is, and not changed on that.
            return toChange ? throw Unplaceable() : null;
        }

        // An item at the top of the Drive is in no encrypted folder, whatever it is itself. (That it is at the top is the
        // Drive's word too, unless a listing showed it there: not gone by for a change once listings are no longer all remembered.)
        if (parent == _driveRootId)
        {
            return toChange && _full ? throw Unplaceable() : null;
        }

        return await OfChildrenAsync(parent, toChange, cancellationToken).ConfigureAwait(false);
    }

    // A folder found is not disposed of when it is dropped from here: a call that got it a moment ago may still be using it.
    public void Dispose() => Close();

    /// <summary>What was found out is forgotten: asked again at the next use.</summary>
    private void Forget()
    {
        _scopeOf.Clear();
        _looked.Clear();
        _full = false;
    }

    /// <summary>
    /// This computer has no code any more: every folder found encrypted is locked from now on. What was found
    /// encrypted, and what was found inside it, stays found.
    /// </summary>
    public void LockAll()
    {
        var now = _clock.GetTimestamp();
        foreach (var (id, was) in _looked)
        {
            if (was.Folder is { Locked: false })
            {
                _looked.TryUpdate(id, (new EncryptedFolder(id, FolderKey.New(), locked: true), now), was);
            }
        }
    }

    /// <summary>
    /// The code this computer has is another now: folders found locked are looked at again at their next use. What was
    /// found encrypted stays found.
    /// </summary>
    public void LookAgainAtLocked()
    {
        var longAgo = _clock.GetTimestamp() - (long)(KeptFor.TotalSeconds * 2 * _clock.TimestampFrequency);
        foreach (var (id, was) in _looked)
        {
            if (was.Folder is { Locked: true })
            {
                _looked.TryUpdate(id, (was.Folder, longAgo), was);
            }
        }
    }

    /// <summary>
    /// The session this view was of has ended: from now on it answers nothing. (A transfer still queued under the old
    /// session would otherwise ask after the folders' keys were let go of, and be told "no encrypted folder here".)
    /// </summary>
    public void Close()
    {
        _closed = true;
        Forget();
    }

    private void ThrowIfClosed()
    {
        if (_closed)
        {
            throw new FileSystemClientException<string>("The session this was started in has ended", FileSystemErrorCode.Offline, null);
        }
    }

    /// <summary>
    /// The encrypted folder this folder is, or is in: each folder from this one up to the top of the Drive is looked at
    /// for a header, and the first that has one decides.
    /// </summary>
    private async ValueTask<EncryptedFolder?> FindAsync(string folderId, bool toChange, CancellationToken cancellationToken)
    {
        var passed = new HashSet<string>(StringComparer.Ordinal);
        var current = folderId;
        for (var depth = 0; depth < 512; depth++)
        {
            // Known to be one, or to be in one (set up here, or found before): wherever the Drive now says it is.
            if (await KnownAsync(current, cancellationToken).ConfigureAwait(false) is { } known)
            {
                return Found(known);
            }

            passed.Add(current);
            var info = await _drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(current), cancellationToken).ConfigureAwait(false);
            var atTop = info.ParentId == _driveRootId;
            if (await EncryptedHereAsync(current, toChange && atTop ? TopKeptFor : KeptFor, cancellationToken).ConfigureAwait(false) is { } found)
            {
                if (atTop)
                {
                    _headerAtTop?.Invoke(current);
                }

                return Found(found);
            }

            if (info.ParentId is null or "" && ComputerRoot?.Invoke(current) == true) return null;
            if (atTop)
            {
                // No header seen: plain only where this computer knows so for good. A server that hid the header of an
                // encrypted folder made elsewhere would otherwise have what goes in readable by it.
                if (toChange && _topKnown is not null)
                {
                    switch (_topKnown(current))
                    {
                        case true:
                            throw EncryptedButUnreadable();
                        case null:
                            throw NotAnswered();
                    }
                }

                return null;
            }

            if (info.ParentId is not { Length: > 0 } parent || passed.Contains(parent))
            {
                break;
            }

            current = parent;
        }

        // Not placed: no parent, a circle, or deeper than any Drive is. Shown as it is; nothing is changed on that.
        return toChange ? throw Unplaceable() : null;

        EncryptedFolder Found(EncryptedFolder folder)
        {
            // Every folder passed on the way up is in it too.
            foreach (var below in passed)
            {
                if (below != folder.RootId)
                {
                    Remember(below, folder.RootId);
                }
            }

            return folder;
        }
    }

    /// <summary>What a change under a folder at the top that this computer cannot place is refused with: the Drive page asks.</summary>
    internal const string NotAnsweredText = "DA Drive does not know yet whether the folder at the top of your Drive that this is in is one of your encrypted folders, so nothing was put into it or changed there. Open that folder on the Drive page and answer its question, then try again";

    private static FileSystemClientException<string> NotAnswered() => new(NotAnsweredText, FileSystemErrorCode.UnauthorizedAccess, null);

    /// <summary>What a change under a folder known encrypted whose header cannot be read now is refused with.</summary>
    internal const string EncryptedButUnreadableText = "This is in one of your encrypted folders, and its header cannot be read from here just now, so nothing was put into it or changed there: it would have gone up without DA Drive's encryption. A computer that syncs the folder puts its header back";

    private static FileSystemClientException<string> EncryptedButUnreadable() => new(EncryptedButUnreadableText, FileSystemErrorCode.UnauthorizedAccess, null);

    private static FileSystemClientException<string> Unplaceable() =>
        new("Where this folder is on the Drive could not be made out for sure, so nothing was changed in it. If this goes on, quit DA Drive and start it again", FileSystemErrorCode.UnauthorizedAccess, null);

    /// <summary>The encrypted folder this folder is known to be, or to be in, from before.</summary>
    private async ValueTask<EncryptedFolder?> KnownAsync(string folderId, CancellationToken cancellationToken)
    {
        if (_keptHere(folderId) is { } kept)
        {
            return kept;
        }

        if (_looked.TryGetValue(folderId, out var looked) && looked.Folder is { Locked: false })
        {
            return looked.Folder;
        }

        var inside = _scopeOf.TryGetValue(folderId, out var scope) && scope.RootId is not null ? scope.RootId : _insideHere?.Invoke(folderId);

        return inside is null || inside == folderId ? null : await EncryptedHereAsync(inside, KeptFor, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The encrypted folder this folder itself is, if it is one: it holds a header.</summary>
    private async ValueTask<EncryptedFolder?> EncryptedHereAsync(string folderId, TimeSpan plainKeptFor, CancellationToken cancellationToken)
    {
        if (_keptHere(folderId) is { } kept)
        {
            return kept;
        }

        // A folder found encrypted stays so here, whatever the Drive shows later (a header that was hidden does not
        // make it plain). One that was locked is looked at again for a header that opens; one found plain, after a while.
        var seen = _looked.TryGetValue(folderId, out var before);
        if (seen && (before.Folder is { Locked: false } || Fresh(before.At, before.Folder is null ? plainKeptFor : KeptFor)))
        {
            return before.Folder;
        }

        // One look at a time for a folder, whoever asks: transfers started together share it. It is not one caller's to
        // cancel, and has a limit of its own.
        // Publish the lookup before starting it. A fast completion can otherwise remove the entry
        // before GetOrAdd inserts it, leaving the old answer in use after the cache expires.
        var look = _looking.GetOrAdd(folderId, id => new(() => LookOnceAsync(id, seen ? before.Folder : null)));

        return await look.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<EncryptedFolder?> LookOnceAsync(string folderId, EncryptedFolder? foundBefore)
    {
        // Release callers of Lazy.Value before reading the Drive.
        await Task.Yield();
        var look = LookAsync(folderId, foundBefore);
        try
        {
            var found = await look.ConfigureAwait(false);
            if (found is not null)
            {
                // A header seen: kept for good (only a folder at the top of the Drive is ever asked about).
                _headerAtTop?.Invoke(folderId);
            }

            return found;
        }
        finally
        {
            // Over: the next caller looks anew (or finds what this one found).
            _looking.TryRemove(folderId, out _);
        }
    }

    private async Task<EncryptedFolder?> LookAsync(string folderId, EncryptedFolder? foundBefore)
    {
        using var limit = new CancellationTokenSource(LookLimit);
        var cancellationToken = limit.Token;
        byte[]? header = null;
        var encrypted = false;

        // The names of the first items beside the header: a header says nothing of which folder it belongs in, the
        // items do. One that the code opens but that opens none of the folder's names is another folder's header.
        var names = new List<string>();
        await foreach (var child in _drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(folderId), cancellationToken).ConfigureAwait(false))
        {
            if (child.IsHeld || child.Attributes.HasFlag(FileAttributes.Directory) || child.Name != FolderHeader.FileName)
            {
                if (!child.IsHeld && names.Count < NamesLookedAt)
                {
                    names.Add(child.Name);
                }

                if (encrypted && names.Count >= NamesLookedAt)
                {
                    break;
                }

                continue;
            }

            if (encrypted)
            {
                continue;
            }

            encrypted = true;
            if (child.Size is >= 0 and <= 4096)
            {
                try
                {
                    // Limited whatever size the Drive gave for it.
                    await using var source = await _drive.OpenFileForReadingAsync(child, cancellationToken).ConfigureAwait(false);
                    using var content = new LimitedMemoryStream(4096, () => new InvalidDataException("Not a header DA Drive wrote"));
                    await source.CopyContentToAsync(content, cancellationToken).ConfigureAwait(false);
                    header = content.ToArray();
                }
                catch (InvalidDataException)
                {
                    // Encrypted all the same, and locked.
                }
            }

            if (names.Count >= NamesLookedAt)
            {
                break;
            }
        }

        EncryptedFolder? folder = null;
        if (encrypted)
        {
            FolderKey? key = null;
            if (header is not null && _code() is { } code)
            {
                try
                {
                    key = FolderHeader.Open(code, header, cancellationToken);

                    // The code opens it. If the folder holds items and the key opens the name of none of them, it is
                    // not this folder's header (another of the user's folders', served here): locked, as with no key.
                    using var cipher = new NameCipher(key);
                    if (names.Count > 0 && !names.Any(name => cipher.TryDecrypt(name, out _)))
                    {
                        key = null;
                    }
                }
                catch (FolderHeaderException)
                {
                    // Another code's, or not a header DA Drive wrote: locked.
                }
            }

            // Locked: a key of its own that opens nothing, so everything in the folder shows as held.
            folder = key is not null
                ? new EncryptedFolder(folderId, key)
                : foundBefore ?? new EncryptedFolder(folderId, FolderKey.New(), locked: true);
        }
        else if (foundBefore is not null)
        {
            // Found encrypted before and not now (its header is not shown any more): it stays what it was found to be.
            folder = foundBefore;
        }

        // Only what was found plain is dropped for room: what was found encrypted stays so.
        if (folder is null && Interlocked.Increment(ref _plainLooked) > FoldersKept)
        {
            Interlocked.Exchange(ref _plainLooked, 0);
            foreach (var (id, was) in _looked)
            {
                if (was.Folder is null)
                {
                    _looked.TryRemove(id, out _);
                }
            }
        }

        // Another call may have found it encrypted meanwhile: that stands, unless this one has its key and that one had not.
        var now = _clock.GetTimestamp();

        return _looked.AddOrUpdate(
            folderId,
            (folder, now),
            (_, existing) => existing.Folder is not null && folder is not { Locked: false } ? (existing.Folder, now) : (folder, now)).Folder;
    }

    private bool Fresh(long at, TimeSpan keptFor) => _clock.GetElapsedTime(at) < keptFor;
}
