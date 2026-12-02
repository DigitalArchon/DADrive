// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Encrypted;

/// <summary>
/// Says which encrypted folder an item is in, for the Drive page, whose view is of the whole Drive: an item is in an
/// encrypted folder when the folder at the top of the Drive that it is in, or under, is one.
/// </summary>
/// <remarks>
/// <para>
/// A folder at the top is encrypted when it holds a header file. For those set up on this computer the key is at hand.
/// For any other, the header is read and opened with the DA Drive code, if this computer has it. Without the code, or
/// with a header the code does not open, the folder is <see cref="EncryptedFolder.Locked"/>: its items are shown held
/// and nothing in it can be changed (anything put there from here would be a plain item in an encrypted folder).
/// </para>
/// <para>
/// What is found out about a folder (where it is, whether its top folder is encrypted) is kept for a short while only:
/// items are moved, and folders made encrypted, by other computers at any time.
/// </para>
/// </remarks>
internal sealed class BrowsingEncryptedFolders : IEncryptedFolders, IDisposable
{
    /// <summary>How long what was found is used to show the Drive.</summary>
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long "this folder is not encrypted" is used when something is about to go to the Drive: a plain item put
    /// into a folder that another computer has just made encrypted is the one thing never to happen.
    /// </summary>
    private static readonly TimeSpan PlainKeptFor = TimeSpan.FromSeconds(20);

    /// <summary>The most folders remembered; beyond it the oldest findings are dropped.</summary>
    private const int FoldersKept = 5000;

    private readonly IFileSystemClient<string> _drive;
    private readonly string _driveRootId;
    private readonly Func<string, EncryptedFolder?> _keptHere;
    private readonly Func<DADriveCode?> _code;
    private readonly ConcurrentDictionary<string, (string? TopId, DateTime At)> _topOf = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (EncryptedFolder? Folder, DateTime At)> _tops = new(StringComparer.Ordinal);

    /// <param name="drive">Proton's client as it is, below the encryption.</param>
    /// <param name="keptHere">The key of an encrypted folder set up on this computer, by the ID of its Drive folder; null if it is not one.</param>
    /// <param name="code">The DA Drive code this computer has, if any.</param>
    public BrowsingEncryptedFolders(IFileSystemClient<string> drive, string driveRootId, Func<string, EncryptedFolder?> keptHere, Func<DADriveCode?> code)
    {
        _drive = drive;
        _driveRootId = driveRootId;
        _keptHere = keptHere;
        _code = code;
    }

    public bool IsRoot(string id) =>
        _keptHere(id) is not null || (_tops.TryGetValue(id, out var found) && found.Folder is not null);

    /// <summary>The Drive page's view is of the whole Drive: an item it cannot place is in no encrypted folder.</summary>
    public EncryptedFolder? WhenUnknown => null;

    public async ValueTask<EncryptedFolder?> OfChildrenAsync(string folderId, bool toChange, CancellationToken cancellationToken) =>
        await TopOfAsync(folderId, toChange, cancellationToken).ConfigureAwait(false) is { } top
            ? await EncryptedTopAsync(top, toChange, cancellationToken).ConfigureAwait(false)
            : null;

    public async ValueTask<EncryptedFolder?> OfItemAsync(string itemId, bool toChange, CancellationToken cancellationToken)
    {
        if (itemId == _driveRootId)
        {
            return null;
        }

        var item = await _drive.GetInfoAsync(NodeInfo<string>.Empty().WithId(itemId), cancellationToken).ConfigureAwait(false);

        // An item at the top of the Drive is in no encrypted folder, whatever it is itself.
        return item.ParentId is { Length: > 0 } parent && parent != _driveRootId
            ? await OfChildrenAsync(parent, toChange, cancellationToken).ConfigureAwait(false)
            : null;
    }

    // A folder found is not disposed of when it is dropped from here: a call that got it a moment ago may still be using it.
    public void Dispose() => Forget();

    /// <summary>What was found out is forgotten: asked again at the next use.</summary>
    public void Forget()
    {
        _topOf.Clear();
        _tops.Clear();
    }

    /// <summary>The folder at the top of the Drive that this folder is, or is under; null for the Drive's own top, or a folder not under it.</summary>
    private async ValueTask<string?> TopOfAsync(string folderId, bool toChange, CancellationToken cancellationToken)
    {
        if (folderId == _driveRootId)
        {
            return null;
        }

        // Where a folder is, is asked afresh before anything goes to the Drive: folders are moved.
        if (!toChange && _topOf.TryGetValue(folderId, out var known) && Fresh(known.At, KeptFor))
        {
            return known.TopId;
        }

        // Up from the folder to the top of the Drive. A Drive that names folders in a circle is not followed for ever.
        var passed = new List<string>();
        var current = folderId;
        string? top = null;
        for (var depth = 0; depth < 512; depth++)
        {
            passed.Add(current);
            var info = await _drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(current), cancellationToken).ConfigureAwait(false);
            if (info.ParentId == _driveRootId)
            {
                top = current;
                break;
            }

            if (info.ParentId is not { Length: > 0 } parent || passed.Contains(parent))
            {
                break;
            }

            if (!toChange && _topOf.TryGetValue(parent, out var above) && Fresh(above.At, KeptFor))
            {
                top = above.TopId;
                break;
            }

            current = parent;
        }

        if (_topOf.Count > FoldersKept)
        {
            _topOf.Clear();
        }

        var now = DateTime.UtcNow;
        foreach (var folder in passed)
        {
            _topOf[folder] = (top, now);
        }

        return top;
    }

    /// <summary>The encrypted folder a folder at the top of the Drive is, if it is one.</summary>
    private async ValueTask<EncryptedFolder?> EncryptedTopAsync(string topId, bool toChange, CancellationToken cancellationToken)
    {
        if (_keptHere(topId) is { } kept)
        {
            return kept;
        }

        // A folder found encrypted stays so here, whatever the Drive shows later (a header that was hidden does not
        // make it plain). One found plain is looked at again after a while, and soon when something is to go into it.
        if (_tops.TryGetValue(topId, out var known) && (known.Folder is { Locked: false } || Fresh(known.At, toChange ? PlainKeptFor : KeptFor)))
        {
            return known.Folder;
        }

        byte[]? header = null;
        var encrypted = false;
        await foreach (var child in _drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(topId), cancellationToken).ConfigureAwait(false))
        {
            if (child.IsHeld || child.Attributes.HasFlag(FileAttributes.Directory) || child.Name != FolderHeader.FileName)
            {
                continue;
            }

            encrypted = true;
            if (child.Size is >= 0 and <= 4096)
            {
                await using var source = await _drive.OpenFileForReadingAsync(child, cancellationToken).ConfigureAwait(false);
                using var content = new MemoryStream();
                await source.CopyContentToAsync(content, cancellationToken).ConfigureAwait(false);
                header = content.ToArray();
            }

            break;
        }

        EncryptedFolder? folder = null;
        if (encrypted)
        {
            FolderKey? key = null;
            if (header is not null && _code() is { } code)
            {
                try
                {
                    key = FolderHeader.Open(code, header);
                }
                catch (FolderHeaderException)
                {
                    // Another code's, or not a header DA Drive wrote: locked.
                }
            }

            // Locked: a key of its own that opens nothing, so everything in the folder shows as held.
            folder = new EncryptedFolder(topId, key ?? FolderKey.New(), locked: key is null);
        }

        // Found encrypted before and not now (its header is not shown any more): it stays what it was found to be.
        if (folder is null && known.Folder is not null)
        {
            _tops[topId] = (known.Folder, DateTime.UtcNow);

            return known.Folder;
        }

        if (_tops.Count > FoldersKept)
        {
            _tops.Clear();
        }

        _tops[topId] = (folder, DateTime.UtcNow);

        return folder;
    }

    private static bool Fresh(DateTime at, TimeSpan keptFor) => DateTime.UtcNow - at < keptFor;
}
