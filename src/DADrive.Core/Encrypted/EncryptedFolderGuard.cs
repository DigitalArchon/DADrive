// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Text.Json;
using DADrive.Ipc;
using DADrive.Core.Configuration;
using DADrive.Encryption;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Encrypted;

/// <summary>
/// Keeps a plain sync folder from syncing an encrypted Drive folder found inside it (every encrypted folder is, for
/// a sync folder of the whole Drive; elsewhere, one that was moved there). Synced as plain, its encrypted names and
/// content would land on the computer as files, and anything put into it here would go up unencrypted, into a folder
/// whose every other computer expects encryption. An encrypted folder is synced only as a sync folder of its own.
/// </summary>
/// <remarks>
/// <para>
/// A folder is taken for encrypted when it holds the header file (<see cref="FolderHeader.FileName"/>): seen in a
/// listing of it, or in the change feed. A server that leaves the header out is not believed on that alone where this
/// computer can tell otherwise: an item whose own name opens with the key of an encrypted folder this computer has
/// (<see cref="IsOwnName"/>; no other name does) is an item of that folder, wherever it is shown. A folder of that kind
/// is taken for encrypted like one with a header; a file of that kind is shown to the engine as held, and what the
/// feed says of it is dropped. (The folder such an item is shown in is not taken for encrypted on that: one item
/// moved into a plain folder would otherwise switch the whole folder off.) Where the computer has no such key (it
/// syncs no encrypted folder and has opened none), the header is all there is to go by, and a server that hides it
/// from the first has the folder synced as plain: encrypted names and content come down as files, and what is put
/// there goes up unencrypted. For a folder taken for encrypted, from then on and for good:
/// </para>
/// <list type="bullet">
/// <item>everything in it, <b>at any depth</b>, is shown to the engine as held: nothing is downloaded, and nothing is
/// taken as removed;</item>
/// <item>the folder itself is shown as held where its parent is listed, and cannot be moved, renamed or removed through
/// this sync folder;</item>
/// <item>nothing can be made in it or moved into it, or changed, moved or removed in it;</item>
/// <item>the feed's entries about it and about what is in it are dropped.</item>
/// </list>
/// <para>
/// <b>At any depth</b> is the point of what is kept here. The engine may know folders below the encrypted one from
/// before the header was seen (a header that came late, or was planted), and the calls and feed entries that concern
/// them name only their own parent. So when a folder is found encrypted, the folders below it are read from the Drive
/// once and remembered with it; every folder met in it later is added. Until that reading is done, nothing is passed
/// on: calls wait for it, and what the feed says is kept back and judged afterwards.
/// </para>
/// <para>
/// What was found is kept with the sync folder's state, written to disk before it is relied on. If that record is
/// lost or cannot be read while the engine's own state is there (the engine would then not list the folders again),
/// the guard does not assume there is nothing to guard: the whole sync folder is read from the Drive again first.
/// </para>
/// <para>
/// A listing is read through before any of it is passed on: the header may come last, and by then the engine must not
/// have been shown the items before it as files to download. A server that plants a header in a plain folder thereby
/// stops that folder syncing, and the app says so; it can stop a folder syncing in any case. Nothing local is removed.
/// </para>
/// <para>
/// And the other way: a file called <see cref="FolderHeader.FileName"/> on the computer is never uploaded from a plain
/// sync folder. On the Drive it would mark its folder as encrypted for every other computer, and switch it off there.
/// </para>
/// </remarks>
internal sealed class EncryptedFolderGuard : IDisposable
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(1);

    private readonly string? _stateFile;
    private readonly string? _rootId;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Lock _saving = new();
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>The folders found to hold a header.</summary>
    private readonly HashSet<string> _encrypted = new(StringComparer.Ordinal);

    /// <summary>The folders anywhere below one of those.</summary>
    private readonly HashSet<string> _inside = new(StringComparer.Ordinal);

    /// <summary>
    /// Folders whose subtree is still to be read from the Drive: whether they are themselves inside an encrypted folder,
    /// and whether it was the feed that named them (the feed is the whole Drive's: the folder may be in another sync
    /// folder, or in none).
    /// </summary>
    private readonly Queue<(string Id, bool Inside, bool FromFeed)> _toRead = new();

    /// <summary>Folders the feed said hold a header and that turned out not to be in this sync folder: not asked about again.</summary>
    private readonly HashSet<string> _elsewhere = new(StringComparer.Ordinal);

    /// <summary>Encrypted folders the user confirmed to sync as ordinary Drive files: their own header is not one.</summary>
    private readonly HashSet<string> _forgotten = new(StringComparer.Ordinal);

    /// <summary>
    /// The folders released with a forgotten one: those below it when the user confirmed, and those this computer made
    /// in them since, each with its parent. Only these. A folder that comes into a released one later, made by another
    /// computer or moved there by the server, is not released by being there: its own names and any header in it are
    /// looked at as anywhere else. Moving a released folder out of the released ones ends its release, and its subtree's.
    /// </summary>
    private readonly Dictionary<string, string> _plainParents = new(StringComparer.Ordinal);
    private event Action? Relist;

    private bool IsPlain(string? id)
    {
        lock (_lock)
        {
            for (var depth = 0; id is not null && depth < 1024; depth++)
            {
                if (_encrypted.Contains(id) || _inside.Contains(id)) return false;
                if (_forgotten.Contains(id)) return true;
                id = _plainParents.GetValueOrDefault(id);
            }
            return false;
        }
    }

    /// <summary>Whether the folder is one the user confirmed to forget: a header right in it is its own, and not one.</summary>
    private bool IsForgotten(string? id)
    {
        lock (_lock)
        {
            return id is not null && _forgotten.Contains(id);
        }
    }

    /// <summary>
    /// Whether an item's own name is not looked at: a folder that is itself released (or forgotten), a file in a
    /// released folder. A folder new to a released one is looked at as anywhere else.
    /// </summary>
    private bool IsReleased(string? id, string? parent, bool folder = true) =>
        IsPlain(folder ? id : parent);

    /// <summary>Follows a released folder where it is seen: still released under a released parent, no longer elsewhere.</summary>
    private void ObserveParent(string? id, string? parent)
    {
        if (id is null || parent is null) return;
        bool changed;
        lock (_lock)
        {
            if (!_plainParents.TryGetValue(id, out var known))
            {
                return;
            }

            if (IsPlain(parent))
            {
                changed = known != parent;
                _plainParents[id] = parent;
            }
            else
            {
                changed = _plainParents.Remove(id);
            }
        }
        if (changed) Save();
    }

    /// <summary>A folder this computer made: released if it was made in a released one.</summary>
    private void Made(string? id, string? parent)
    {
        if (id is null || parent is null) return;
        lock (_lock)
        {
            if (!IsPlain(parent) || _plainParents.ContainsKey(id)) return;
            _plainParents[id] = parent;
        }
        Save();
    }

    public async Task ForgetAsync(string id, CancellationToken cancellationToken)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        IFileSystemClient<string> drive;
        lock (_lock)
        {
            if (!_encrypted.Contains(id) || _drive is null) throw new ServiceException("That folder is no longer listed as encrypted here.");
            drive = _drive;
        }

        // Old guard files kept the descendants of all protected folders in a single set.
        // Confirm which ones belong to this particular folder before releasing any of them.
        // Read a level at a time, a few folders at once: one after another, a few hundred folders took longer than
        // the user is kept waiting for.
        var parents = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        List<string> level = [id];
        while (level.Count > 0)
        {
            var next = new System.Collections.Concurrent.ConcurrentBag<string>();
            await Parallel.ForEachAsync(level, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (parent, ct) =>
            {
                await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(parent), ct).ConfigureAwait(false))
                {
                    if (!child.IsHeld && child.Attributes.HasFlag(FileAttributes.Directory) && child.Id is { } folder && child.ParentId == parent && folder != id && parents.TryAdd(folder, parent))
                    {
                        if (parents.Count > 100_000) throw new ServiceException("Too many folders to check in one operation.");
                        next.Add(folder);
                    }
                }
            }).ConfigureAwait(false);
            level = [.. next];
        }
        cancellationToken.ThrowIfCancellationRequested();
        lock (_saving)
        {
            Kept next;
            lock (_lock)
            {
                if (!_encrypted.Contains(id)) throw new ServiceException("This folder is no longer held.");
                next = new Kept([.. _encrypted.Where(root => root != id)], [.. _inside.Where(child => !parents.ContainsKey(child))],
                    [.. _forgotten, id], new Dictionary<string, string>(_plainParents));
                foreach (var pair in parents) next.PlainParents![pair.Key] = pair.Value;
            }
            if (_stateFile is not null) JsonFile.Write(_stateFile, next);
            lock (_lock)
            {
                _encrypted.Remove(id);
                _inside.ExceptWith(parents.Keys);
                _forgotten.Add(id);
                foreach (var pair in parents) _plainParents[pair.Key] = pair.Value;
            }
        }
        Relist?.Invoke();
        Raise();
    }

    private IFileSystemClient<string>? _drive;
    private TaskCompletionSource? _reading;

    /// <param name="stateFile">Where what was found is kept; null to keep it for this run only.</param>
    /// <param name="rootId">The sync folder's own Drive folder: read again from the top if the record was lost.</param>
    /// <param name="engineHasState">Whether the engine has synced this folder before (and so will not list it all again by itself).</param>
    /// <summary>
    /// Says whether a name is one an encrypted folder of this computer's encrypted: it opens with that folder's key.
    /// Asked of every name listed or announced in the sync folder; null where the computer has no key to try.
    /// </summary>
    public Func<string, bool>? IsOwnName { get; init; }

    /// <summary>Whether an item's own name is one an encrypted folder of this computer's encrypted.</summary>
    private bool HasOwnName(string? name)
    {
        try
        {
            return name is { Length: > 0 } && name != FolderHeader.FileName && IsOwnName?.Invoke(name) == true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // The key was taken off this computer meanwhile: nothing to tell by.
            return false;
        }
    }

    public EncryptedFolderGuard(string? stateFile, ILogger logger, string? rootId = null, bool engineHasState = false)
    {
        _stateFile = stateFile;
        _rootId = rootId;
        _logger = logger;
        var lost = false;
        try
        {
            if (stateFile is not null && JsonFile.Read<Kept>(stateFile) is { } kept)
            {
                _encrypted.UnionWith(kept.Encrypted ?? []);
                _inside.UnionWith(kept.Inside ?? []);
                _forgotten.UnionWith(kept.Forgotten ?? []);
                if (kept.PlainParents is { } parents)
                    foreach (var pair in parents) _plainParents[pair.Key] = pair.Value;
            }
            else
            {
                lost = stateFile is not null && engineHasState;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("What is known of encrypted folders in this sync folder could not be read ({ExceptionType})", ex.GetType().Name);
            lost = true;
        }

        if (lost && rootId is not null)
        {
            // Nothing is taken on trust: the whole sync folder is read again before anything is passed on.
            logger.LogWarning("What is known of encrypted folders in this sync folder is lost: its folders are read from the Drive again first");
            _toRead.Enqueue((rootId, false, false));
            _reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        else if (stateFile is not null && !File.Exists(stateFile))
        {
            // A record from the first start on: its absence later then means it was lost, not that there was never one.
            Save();
        }
    }

    /// <summary>The set of encrypted folders found changed.</summary>
    public event EventHandler? Changed;

    /// <summary>What the feed said while folders were being read, judged now: passed to the feed's listeners.</summary>
    private event Action? ReadingDone;

    /// <summary>The Drive IDs of the encrypted folders found by this sync folder's engine.</summary>
    public IReadOnlyCollection<string> Found
    {
        get
        {
            lock (_lock)
            {
                return [.. _encrypted];
            }
        }
    }

    public IRemoteFileSystemClientFactory Wrap(IRemoteFileSystemClientFactory inner) => new Files(inner, this);

    public IRemoteEventLogClientFactory Wrap(IRemoteEventLogClientFactory inner) => new Events(inner, this);

    public void Dispose()
    {
        _stopping.Cancel();
        TaskCompletionSource? reading;
        lock (_lock)
        {
            reading = _reading;
        }

        reading?.TrySetCanceled();
    }

    /// <summary>The folder is an encrypted one, or somewhere inside one.</summary>
    internal bool IsGuarded(string? id)
    {
        if (id is null)
        {
            return false;
        }

        lock (_lock)
        {
            return _encrypted.Contains(id) || _inside.Contains(id);
        }
    }

    /// <summary>Completes when no folder is waiting to be read: until then nothing can be judged.</summary>
    internal Task ReadyAsync(CancellationToken cancellationToken)
    {
        Task? reading;
        lock (_lock)
        {
            reading = _reading?.Task;
        }

        return reading is null ? Task.CompletedTask : reading.WaitAsync(cancellationToken);
    }

    private bool IsReading
    {
        get
        {
            lock (_lock)
            {
                return _reading is not null;
            }
        }
    }

    /// <summary>The Drive's own client, for reading folders: the first one made for this sync folder.</summary>
    private void Use(IFileSystemClient<string> drive)
    {
        bool start;
        lock (_lock)
        {
            start = _drive is null && _reading is not null;
            _drive ??= drive;
        }

        if (start)
        {
            _ = Task.Run(ReadPendingAsync);
        }
    }

    /// <summary>
    /// A folder was found to hold a header, or a folder was found inside one: remembered at once, and what is below it
    /// is to be read. Returns whether anything is now waiting to be read.
    /// </summary>
    private bool Add(string folderId, bool header, bool fromFeed = false)
    {
        bool start;
        bool changed;
        lock (_lock)
        {
            var added = !(header && _forgotten.Contains(folderId)) && !(fromFeed && _elsewhere.Contains(folderId))
                && (header ? !_inside.Contains(folderId) && _encrypted.Add(folderId) : !_encrypted.Contains(folderId) && _inside.Add(folderId));
            if (!added)
            {
                return _reading is not null;
            }

            // Seen in a listing of this sync folder: whatever the feed's look said before, it is in it now.
            _elsewhere.Remove(folderId);

            // One the feed told of is said only once it is known to be in this sync folder (see ReadPendingAsync).
            changed = header && !fromFeed;
            _toRead.Enqueue((folderId, true, fromFeed && header));
            start = _reading is null && _drive is not null;
            _reading ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        Save();
        if (changed)
        {
            _logger.LogWarning("An encrypted folder is inside this sync folder (ID={FolderId}): it is not synced here", folderId);
            Raise();
        }

        if (start)
        {
            _ = Task.Run(ReadPendingAsync);
        }

        return true;
    }

    /// <summary>
    /// Reads the folders waiting to be read, and what is below them, from the Drive: every folder below an encrypted one
    /// is remembered as inside it. Tried again, later each time, for as long as the Drive does not answer: until it is
    /// done nothing is passed on, which is the safe side to stay on.
    /// </summary>
    private async Task ReadPendingAsync()
    {
        var delay = FirstRetry;
        while (!_stopping.IsCancellationRequested)
        {
            (string Id, bool Inside, bool FromFeed) next;
            IFileSystemClient<string> drive;
            TaskCompletionSource? done = null;
            lock (_lock)
            {
                if (_toRead.Count == 0)
                {
                    // Nothing left, as seen under the lock that additions are made under: nothing can be missed.
                    done = _reading;
                    _reading = null;
                }

                next = done is null ? _toRead.Peek() : default;
                drive = _drive!;
            }

            if (done is not null)
            {
                // What the feed said meanwhile goes on first; then whatever waited to call the Drive.
                ReadingDone?.Invoke();
                done.TrySetResult();

                return;
            }

            try
            {
                // A header the feed told of may be anywhere on the Drive. If its folder is not in this sync folder, it
                // is none of this guard's business: forgotten again, and not read.
                if (next.FromFeed && _rootId is not null && !await IsInThisSyncFolderAsync(drive, next.Id).ConfigureAwait(false))
                {
                    _logger.LogDebug("A folder the change feed told of is elsewhere on the Drive, not in this sync folder: {FolderId}", next.Id);
                    lock (_lock)
                    {
                        _encrypted.Remove(next.Id);
                        _elsewhere.Add(next.Id);
                        _toRead.Dequeue();
                    }

                    Save();

                    continue;
                }

                if (next.FromFeed)
                {
                    _logger.LogWarning("An encrypted folder is inside this sync folder (ID={FolderId}): it is not synced here", next.Id);
                    Raise();
                }

                var inside = next.Inside;
                var folders = new List<string>();
                await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(next.Id), _stopping.Token).ConfigureAwait(false))
                {
                    if (child.IsHeld || child.Id is not { Length: > 0 } id)
                    {
                        continue;
                    }

                    if (child.Attributes.HasFlag(FileAttributes.Directory))
                    {
                        folders.Add(id);
                    }
                    else if (!inside && !IsForgotten(next.Id) && child.Name == FolderHeader.FileName)
                    {
                        inside = true;
                    }
                }

                var found = false;
                lock (_lock)
                {
                    if (inside && !next.Inside)
                    {
                        found = _encrypted.Add(next.Id);
                    }

                    foreach (var folder in folders)
                    {
                        if (inside)
                        {
                            _inside.Add(folder);
                        }

                        // Below a plain folder, only a sync folder being read again from the top goes further down.
                        if (inside || !next.Inside)
                        {
                            _toRead.Enqueue((folder, inside, false));
                        }
                    }

                    _toRead.Dequeue();
                }

                Save();
                if (found)
                {
                    _logger.LogWarning("An encrypted folder is inside this sync folder (ID={FolderId}): it is not synced here", next.Id);
                    Raise();
                }

                delay = FirstRetry;
            }
            catch (FileSystemClientException ex) when (ex.ErrorCode is FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.DirectoryNotFound or FileSystemErrorCode.PathNotFound)
            {
                // Gone meanwhile: nothing below it to read.
                lock (_lock)
                {
                    _toRead.Dequeue();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
            {
                _logger.LogWarning("A folder could not be read to see what is inside an encrypted folder ({ExceptionType}); tried again shortly", ex.GetType().Name);
                try
                {
                    await Task.Delay(delay, _stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, LongestRetry.Ticks));
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Whether the folder is the sync folder's own Drive folder or somewhere below it: followed up, folder by folder.</summary>
    private async Task<bool> IsInThisSyncFolderAsync(IFileSystemClient<string> drive, string folderId)
    {
        var current = folderId;
        var walked = new List<string>();
        for (var depth = 0; depth < 512; depth++)
        {
            if (current == _rootId || IsGuarded(current) && current != folderId)
            {
                return true;
            }

            if (current != folderId && IsElsewhere(current))
            {
                // Found before to be in no folder of this sync folder: so is what is in it, and so is every folder on the
                // way to it, remembered with it. They were not (2026-12-05): a folder made in one of them was then taken
                // for moved when the feed's batch was judged again, asked about again, and again, a few hundred times a
                // minute, while everything the feed said after it waited.
                RememberElsewhere(walked);

                return false;
            }

            walked.Add(current);
            var info = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(current), _stopping.Token).ConfigureAwait(false);
            if (info.ParentId is not { Length: > 0 } parent || parent == current)
            {
                // Up to the top of the Drive without meeting this sync folder: every folder on the way is elsewhere,
                // and so is whatever is made in one of them from now on (see the feed: no question is asked for those).
                RememberElsewhere(walked);

                return false;
            }

            current = parent;
        }

        return false;
    }

    /// <summary>Remembers folders as being in no folder of this sync folder (the one asked about included: its caller does too).</summary>
    private void RememberElsewhere(List<string> folders)
    {
        lock (_lock)
        {
            if (_elsewhere.Count + folders.Count > ElsewhereKept)
            {
                _elsewhere.Clear();
            }

            _elsewhere.UnionWith(folders);
        }
    }

    /// <summary>The most folders remembered as being elsewhere on the Drive; beyond it they are forgotten and asked about again.</summary>
    private const int ElsewhereKept = 50_000;

    /// <summary>Whether a folder was found to be in no folder of this sync folder (in this run).</summary>
    private bool IsElsewhere(string folderId)
    {
        lock (_lock)
        {
            return _elsewhere.Contains(folderId);
        }
    }

    /// <summary>
    /// A folder the feed tells of, in a folder that is elsewhere on the Drive: elsewhere too, with no question asked of
    /// the Drive and nothing held up. (Every folder made in an encrypted sync folder has a name that opens with a key
    /// here, and the feed is the whole Drive's: each one had every plain sync folder stop and ask the Drive where the
    /// new folder was, with all its engine's calls waiting meanwhile. A tree of ten thousand folders copied into the
    /// encrypted folder was ten thousand such rounds, for each plain sync folder.)
    /// </summary>
    private bool TakeAsElsewhere(string folderId, string parentId)
    {
        lock (_lock)
        {
            if (!_elsewhere.Contains(parentId))
            {
                // In a folder that is not known to be elsewhere: if it was found elsewhere before, it has moved since
                // (into this sync folder, perhaps, in the web app), and is no longer taken for elsewhere. It stayed so,
                // and the feed's word of it was passed over: not guarded, and nothing said.
                _elsewhere.Remove(folderId);

                return false;
            }

            if (_encrypted.Contains(folderId) || _inside.Contains(folderId))
            {
                return false;
            }

            if (_elsewhere.Count >= ElsewhereKept)
            {
                return false;
            }

            _elsewhere.Add(folderId);

            return true;
        }
    }

    /// <summary>Writes what is known to disk, whole and flushed, before it is relied on. One writer at a time, each writing the latest.</summary>
    private void Save()
    {
        if (_stateFile is null)
        {
            return;
        }

        lock (_saving)
        {
            Kept kept;
            lock (_lock)
            {
                kept = new Kept([.. _encrypted.Order(StringComparer.Ordinal)], [.. _inside.Order(StringComparer.Ordinal)], [.. _forgotten.Order(StringComparer.Ordinal)], new(_plainParents));
            }

            try
            {
                JsonFile.Write(_stateFile, kept);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still known for this run. A record that is missing at the next start has the folders read again:
                // so the record from before, which lacks what could not be saved, is taken away. Left in place it
                // read well at the next start, nothing was read again, and an encrypted folder found in this run was
                // no longer known: its files came down under their encrypted names, and files put into it went up plain.
                _logger.LogWarning("What is known of encrypted folders in this sync folder could not be saved ({ExceptionType})", ex.GetType().Name);
                try
                {
                    File.Delete(_stateFile);
                }
                catch (Exception gone) when (gone is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError("The earlier record of encrypted folders in this sync folder could not be removed either ({ExceptionType}): it no longer says all that is known", gone.GetType().Name);
                }
            }
        }
    }

    private void Raise()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // Whoever listens is not the guard's business, and must not end a listing or the feed.
            _logger.LogWarning("Telling of an encrypted folder found failed ({ExceptionType})", ex.GetType().Name);
        }
    }

    private static bool IsHeader(string? name, FileAttributes attributes) =>
        name == FolderHeader.FileName && !attributes.HasFlag(FileAttributes.Directory);

    /// <summary>As for a held removal: the engine leaves its own records alone and tries again later.</summary>
    private static FileSystemClientException<string> Refused(string? id) =>
        DADrive.Sync.Safety.Refusal.Of("This is an encrypted folder, which is synced only as a sync folder of its own", FileSystemErrorCode.UnauthorizedAccess, id);

    private static FileSystemClientException<string> NotAHeaderFromHere(string? id) =>
        DADrive.Sync.Safety.Refusal.Of($"A file called {FolderHeader.FileName} marks an encrypted folder for DA Drive on every computer: it is not uploaded from a sync folder that is not encrypted", FileSystemErrorCode.UnauthorizedAccess, id);

    /// <param name="Encrypted">The folders holding a header.</param>
    /// <param name="Inside">The folders below them.</param>
    private sealed record Kept(string[]? Encrypted, string[]? Inside, string[]? Forgotten = null, Dictionary<string, string>? PlainParents = null);

    private sealed class Files(IRemoteFileSystemClientFactory inner, EncryptedFolderGuard guard) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters)
        {
            var drive = inner.CreateClient(parameters);
            guard.Use(drive);

            return new Client(drive, guard);
        }
    }

    private sealed class Client(IFileSystemClient<string> inner, EncryptedFolderGuard guard) : FileSystemClientDecoratorBase<string>(inner)
    {
        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            var children = new List<NodeInfo<string>>();
            await foreach (var child in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
            {
                children.Add(child);
            }

            if (info.Id is { Length: > 0 } id)
            {
                if (!guard.IsGuarded(id) && children.Any(child => !child.IsHeld && IsHeader(child.Name, child.Attributes)))
                {
                    guard.Add(id, header: true);
                }

                // A folder whose own name is an encrypted folder's is one of its folders, header or none.
                foreach (var child in children)
                {
                    if (!child.IsHeld && child.Attributes.HasFlag(FileAttributes.Directory)) guard.ObserveParent(child.Id, id);
                    if (!child.IsHeld && child.Attributes.HasFlag(FileAttributes.Directory) && child.Id is { Length: > 0 } folder && !guard.IsGuarded(folder) && !guard.IsReleased(folder, id) && guard.HasOwnName(child.Name))
                    {
                        guard.Add(folder, header: true);
                    }
                }

                // Folders met in an encrypted folder now are inside it, as those read when it was found.
                if (guard.IsGuarded(id))
                {
                    foreach (var child in children)
                    {
                        if (!child.IsHeld && child.Attributes.HasFlag(FileAttributes.Directory) && child.Id is { Length: > 0 } folder)
                        {
                            guard.Add(folder, header: false);
                        }
                    }
                }

                // What is below a folder just found is known before any of this listing goes to the engine.
                await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            }

            var all = guard.IsGuarded(info.Id);
            foreach (var child in children)
            {
                // In an encrypted folder, an encrypted folder itself, or a file under an encrypted folder's name: held.
                yield return child.IsHeld || !(all || guard.IsGuarded(child.Id) || (!guard.IsReleased(child.Id, info.Id, child.Attributes.HasFlag(FileAttributes.Directory)) && guard.HasOwnName(child.Name)))
                    ? child
                    : EncryptedFileSystemClient.Held(child.Id, info.Id, child.Attributes.HasFlag(FileAttributes.Directory));
            }
        }

        // Each refusal comes as the call's failed result, as any other failure of the Drive's would.
        public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            if (Touches(info))
            {
                throw new FileSystemClientException<string>("This is an encrypted folder, which is synced only as a sync folder of its own", FileSystemErrorCode.IntegrityFailure, info.Id);
            }

            return await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfInto(info);
            var made = await base.CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
            guard.Made(made.Id, info.ParentId);

            return made;
        }

        public override async Task<IDestinationRevision<string>> CreateFileAsync(
            NodeInfo<string> info,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfInto(info);
            if (!guard.IsForgotten(info.ParentId) && IsHeader(info.Name, info.Attributes))
            {
                throw NotAHeaderFromHere(info.Id);
            }

            return await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<IDestinationRevision<string>> CreateRevisionAsync(
            NodeInfo<string> info,
            long size,
            DateTime lastWriteTime,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfTouched(info);

            return await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfTouched(info);

            return await base.OpenFileForReadingAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfTouched(info);
            ThrowIfInto(destinationInfo);
            if (!guard.IsForgotten(destinationInfo.ParentId) && IsHeader(destinationInfo.Name, info.Attributes))
            {
                throw NotAHeaderFromHere(info.Id);
            }

            await base.MoveAsync(info, destinationInfo, cancellationToken).ConfigureAwait(false);
        }

        public override async Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);

            // Several items into one folder: the destination is the folder itself.
            foreach (var source in sourceNodes)
            {
                ThrowIfTouched(source);
            }

            ThrowIfTouched(destinationInfo);
            await base.MoveAsync(sourceNodes, destinationInfo, cancellationToken).ConfigureAwait(false);
        }

        public override async Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfTouched(info);
            await base.DeleteAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfTouched(info);
            await base.DeletePermanentlyAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await guard.ReadyAsync(cancellationToken).ConfigureAwait(false);
            ThrowIfTouched(info);
            await base.DeleteRevisionAsync(info, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The item is an encrypted folder, or in one at any depth: a folder below an encrypted one is itself
        /// remembered, so its own ID and its parent's say it.
        /// </summary>
        private bool Touches(NodeInfo<string> info) => guard.IsGuarded(info.Id) || guard.IsGuarded(info.ParentId);

        private void ThrowIfTouched(NodeInfo<string> info)
        {
            if (Touches(info))
            {
                throw Refused(info.Id);
            }
        }

        /// <summary>Something to be made in, or moved into, an encrypted folder.</summary>
        private void ThrowIfInto(NodeInfo<string> info)
        {
            if (guard.IsGuarded(info.ParentId))
            {
                throw Refused(info.Id);
            }
        }
    }

    private sealed class Events(IRemoteEventLogClientFactory inner, EncryptedFolderGuard guard) : IRemoteEventLogClientFactory
    {
        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new EventLog(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), guard);

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new EventLog(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), guard);
    }

    private sealed class EventLog : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly EncryptedFolderGuard _guard;
        private readonly Lock _order = new();
        private readonly Lock _delivering = new();
        private readonly Queue<EventLogEntriesReceivedEventArgs<string>> _keptBack = new();

        /// <summary>
        /// The folders the batch at the head of the queue has had asked about. A batch is judged again once the reading
        /// it asked for is done; what was asked about then stands, and is not asked about again for it. Without that, a
        /// folder found elsewhere and taken for moved when judged again was asked about for ever (2026-12-05).
        /// </summary>
        private readonly HashSet<string> _askedForHead = new(StringComparer.Ordinal);

        public EventLog(IEventLogClient<string> inner, EncryptedFolderGuard guard)
        {
            _inner = inner;
            _guard = guard;
            _inner.LogEntriesReceived += OnEntries;
            _guard.ReadingDone += Deliver;
            _guard.Relist += OnRelist;
        }

        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public void Enable() => _inner.Enable();

        public void Disable() => _inner.Disable();

        public Task GetEventsAsync() => _inner.GetEventsAsync();

        public void Dispose()
        {
            _inner.LogEntriesReceived -= OnEntries;
            _guard.ReadingDone -= Deliver;
            _guard.Relist -= OnRelist;
            (_inner as IDisposable)?.Dispose();
        }

        private void OnRelist() => OnEntries(this, new EventLogEntriesReceivedEventArgs<string>([new(EventLogChangeType.Skipped)]));

        private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<string> args)
        {
            lock (_order)
            {
                _keptBack.Enqueue(args);
            }

            Deliver();
        }

        /// <summary>
        /// Passes on what the feed said, in order, each batch judged whole: first what it says of headers and of
        /// folders that are now inside an encrypted folder, then, once what is below those has been read, what is left
        /// of the batch. While folders are being read, everything waits.
        /// </summary>
        private void Deliver()
        {
            // One thread at a time, so that batches reach the engine in the order they came (this is called by the feed
            // and by the end of a reading).
            lock (_delivering)
            {
                DeliverInOrder();
            }
        }

        private void DeliverInOrder()
        {
            while (true)
            {
                EventLogEntriesReceivedEventArgs<string> args;
                List<EventLogEntry<string>> kept;
                lock (_order)
                {
                    if (_guard.IsReading || !_keptBack.TryPeek(out args!))
                    {
                        return;
                    }

                    var reading = false;
                    foreach (var entry in args.Entries)
                    {
                        if (entry.ParentId is not { Length: > 0 } parent || entry.ChangeType is EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom)
                        {
                            continue;
                        }

                        if (entry.Attributes.HasFlag(FileAttributes.Directory)) _guard.ObserveParent(entry.Id, parent);
                        if (IsHeader(entry.Name, entry.Attributes))
                        {
                            // The header of a forgotten folder is its own; one anywhere else marks its folder.
                            if (!_guard.IsForgotten(parent)) reading |= _guard.Add(parent, header: true, fromFeed: true);
                        }
                        else if (entry.Attributes.HasFlag(FileAttributes.Directory) && entry.Id is { Length: > 0 } own && !_guard.IsGuarded(own) && !_guard.IsReleased(own, parent) && _guard.HasOwnName(entry.Name))
                        {
                            // A folder under an encrypted folder's name, made or moved here: one of its folders. Where
                            // the folder it is in is known to be elsewhere on the Drive, so is this one. Asked about at
                            // most once for this batch: its feed entry is dropped below in any case, by its name.
                            if (!_guard.TakeAsElsewhere(own, parent) && _askedForHead.Add(own))
                            {
                                reading |= _guard.Add(own, header: true, fromFeed: true);
                            }
                        }
                        else if (entry.Attributes.HasFlag(FileAttributes.Directory) && entry.Id is { Length: > 0 } folder && _guard.IsGuarded(parent))
                        {
                            // A folder made in, or moved into, an encrypted folder: what is in it is inside too.
                            reading |= _guard.Add(folder, header: false);
                        }
                    }

                    if (reading && _guard.IsReading)
                    {
                        // Judged when the folders have been read (this is called again then).
                        return;
                    }

                    _keptBack.Dequeue();
                    _askedForHead.Clear();
                    kept = [.. args.Entries.Where(entry => !_guard.IsGuarded(entry.Id) && !_guard.IsGuarded(entry.ParentId)
                        && !(entry.ChangeType is not (EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom) && !_guard.IsReleased(entry.Id, entry.ParentId, entry.Attributes.HasFlag(FileAttributes.Directory)) && _guard.HasOwnName(entry.Name)))];
                }

                LogEntriesReceived?.Invoke(this, kept.Count == args.Entries.Count
                    ? args
                    : new EventLogEntriesReceivedEventArgs<string>(kept, args.ConsiderEventsProcessed)
                    {
                        VolumeId = args.VolumeId,
                        Scope = args.Scope,
                    });
            }
        }
    }
}
