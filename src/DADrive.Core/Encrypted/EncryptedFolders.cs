// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Encrypted;

/// <summary>An encrypted folder on the Drive, as the layer needs it: which folder it is, and its key.</summary>
internal sealed class EncryptedFolder : IDisposable
{
    /// <param name="locked">
    /// The folder is encrypted but its key is not at hand (no code here, or not the code that opens it). The key given
    /// is then one of its own that opens nothing: everything in the folder shows as held, and nothing can go into it.
    /// </param>
    public EncryptedFolder(string rootId, FolderKey key, bool locked = false)
    {
        RootId = rootId;
        Key = key;
        Locked = locked;
        Names = new NameCipher(key);
    }

    /// <summary>Whether this computer cannot open the folder (see the constructor).</summary>
    public bool Locked { get; }

    /// <summary>Changes to this folder must use the encrypted names and content in account records.</summary>
    public bool PrivateRecords { get; init; }

    /// <summary>The Drive ID of the encrypted folder itself. Its own name is plain; everything below it is encrypted.</summary>
    public string RootId { get; }

    public FolderKey Key { get; }

    public NameCipher Names { get; }

    public void Dispose() => Names.Dispose();
}

/// <summary>
/// Says which encrypted folder an item on the Drive is in, for a client's view of the Drive. A sync engine's view is of
/// one folder, which is encrypted or not as a whole (<see cref="OneEncryptedFolder"/>); the Drive page's is of the
/// whole Drive, where each item's folder has to be found.
/// </summary>
internal interface IEncryptedFolders
{
    /// <summary>Whether the item is an encrypted folder itself (the folder holding the header): its own name is plain.</summary>
    bool IsRoot(string id);

    /// <summary>The encrypted folder that the children of this folder belong to: the folder itself if it is one, or the one it is somewhere inside. Null if none.</summary>
    /// <param name="toChange">
    /// The answer decides how something goes to the Drive (and not only how it is shown): "none" must then be known
    /// afresh, since a plain item put into a folder that has meanwhile become encrypted is the one thing never to happen.
    /// </param>
    ValueTask<EncryptedFolder?> OfChildrenAsync(string folderId, bool toChange, CancellationToken cancellationToken);

    /// <summary>The encrypted folder this item is inside. Null if none (an encrypted folder itself is in none).</summary>
    /// <param name="saidParentId">
    /// The parent the caller has for the item, if any. It is as good as its source, which is often the Drive's last
    /// answer: what is already known of the item itself comes first.
    /// </param>
    ValueTask<EncryptedFolder?> OfItemAsync(string itemId, string? saidParentId, bool toChange, CancellationToken cancellationToken);

    /// <summary>
    /// The encrypted folder to assume for a call that names neither the item nor its parent: for a sync engine's view,
    /// the one folder it is of (nothing it does is outside it, so nothing may go down in plain for want of an ID); for
    /// a view of the whole Drive, none.
    /// </summary>
    EncryptedFolder? WhenUnknown { get; }
}

/// <summary>A sync engine's view: one sync folder, encrypted as a whole. Everything the engine names is inside it.</summary>
internal sealed class OneEncryptedFolder(EncryptedFolder folder) : IEncryptedFolders
{
    public bool IsRoot(string id) => id == folder.RootId;

    public ValueTask<EncryptedFolder?> OfChildrenAsync(string folderId, bool toChange, CancellationToken cancellationToken) => new(folder);

    public ValueTask<EncryptedFolder?> OfItemAsync(string itemId, string? saidParentId, bool toChange, CancellationToken cancellationToken) => new(IsRoot(itemId) ? null : folder);

    public EncryptedFolder? WhenUnknown => folder;
}

/// <summary>Why an item in an encrypted folder is not passed on.</summary>
internal enum ForeignReason
{
    /// <summary>Its name is not one DA Drive encrypted for the folder: made on the web, renamed there, or put there by the server.</summary>
    Name,

    /// <summary>No encrypted file has its size.</summary>
    Size,

    /// <summary>Its content did not open with the folder's key: changed, cut short, or not encrypted for this folder.</summary>
    Content,
}

/// <summary>What the layer notices and the service tells the user of. Called from the engine's threads: answer at once.</summary>
internal interface IEncryptionWitness
{
    /// <summary>
    /// An item in the encrypted folder is not what DA Drive made there. From a listing, it is known to be in the folder
    /// (<paramref name="inFolderForSure"/>); from the change feed, only its parent's ID is known, which may be anywhere on the Drive.
    /// </summary>
    void Foreign(string rootId, string id, string? parentId, ForeignReason reason, bool inFolderForSure);

    /// <summary>
    /// An item of the folder passed. By its name and size (a listing, the feed): if it was listed as foreign for those,
    /// it no longer is. By its content (a download that opened to its end): it is not foreign at all any more.
    /// </summary>
    void Passed(string rootId, string id, bool content);

    /// <summary>The feed said an item was removed (or moved away): whatever was said of it before is over.</summary>
    void Gone(string rootId, string id)
    {
    }

    /// <summary>
    /// A folder is known to be in the encrypted folder: it was listed there, or its name is one the folder's key
    /// encrypted. (With that, an item the feed says is foreign can be placed by its parent without asking the Drive.)
    /// </summary>
    void Inside(string rootId, string folderId)
    {
    }

    /// <summary>The header file was seen in a listing of the encrypted folder, or the feed said something of it.</summary>
    void Header(string rootId, string headerId, bool listed);

    /// <summary>The feed said something of the encrypted folder itself: renamed, or moved (it belongs at the top of the Drive).</summary>
    void Root(string rootId, string? parentId);
}
