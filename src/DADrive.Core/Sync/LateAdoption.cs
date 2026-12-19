// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Threading.Channels;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;

namespace DADrive.Core.Sync;

/// <summary>
/// A file that turns up here after a plain sync folder was set up (copied in while the folder was paused, while DA Drive
/// was not running, or while it runs) and is the same, byte for byte, as the Drive's file of that name in the same
/// place: taken for that file, not for a second one of the same name. <see cref="Adoption"/> does this for what is on
/// both sides when a folder is added; this does it for what comes later, as Seafile does: it hashes a file it finds
/// where it is about to put the server's, and takes it as it is when the two are the same.
/// </summary>
/// <remarks>
/// <para>
/// Found on a real account (2026-12-05): a folder was added empty and began downloading; it was paused, the same files
/// were copied into it by hand, and when it was resumed every one of them was renamed with "Name clash" in its name and
/// uploaded beside the Drive's.
/// </para>
/// <para>
/// How the engine is told: it takes two files on either side for one when they have one content version. Every Drive
/// file is given one made from its ID and version (<see cref="Adoption.VersionOf"/>) when the engine first hears of it,
/// in a folder's listing or from the change feed; a file here that the engine does not know yet is given that same one
/// when it is the same as the Drive's file of its name in its place: equal sizes, and its SHA-1 equal to the one in the
/// Drive file's signed attributes. Anything else is left as it is, and the engine does what it did before. A file the
/// engine knows already (one whose content is recorded as synced) is not looked at.
/// </para>
/// <para>
/// A file copied in while DA Drive runs is seen the moment it is made, mostly empty, written for a while after, and
/// then given the time it had: a new file with a Drive file of its name in its place is kept back from the engine until
/// it has been left alone for <see cref="SettleFor"/>, then judged whole. One still smaller than the Drive's is kept
/// back until it has been left alone for <see cref="QuietFor"/> (or at most <see cref="HoldAtMost"/>), and is then
/// passed on as it is. A file put in the place of one that was there a moment ago (an editor's save) is never kept back.
/// </para>
/// </remarks>
internal sealed class LateAdoption : IDisposable
{
    /// <summary>How long a file being written is kept back from the engine, at most, to be judged once it is whole.</summary>
    internal static readonly TimeSpan HoldAtMost = TimeSpan.FromMinutes(10);

    /// <summary>
    /// A file kept back that has not been written to for this long is taken to be whole (and, still smaller than the
    /// Drive's, not the same): passed on. Also how long a place a file was removed from counts as "a moment ago".
    /// </summary>
    internal static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(30);

    /// <summary>How long a new file that may be the Drive's is left alone before it is judged: a copy gives it its time after its content.</summary>
    internal static readonly TimeSpan SettleFor = TimeSpan.FromSeconds(2);

    /// <summary>How long a folder's listing waits, at most, for a file in it being written to be left alone.</summary>
    internal static readonly TimeSpan SettleInListingAtMost = TimeSpan.FromSeconds(20);

    /// <summary>How long a Drive folder's listing is used for lookups before it is asked for again.</summary>
    private static readonly TimeSpan ListingKept = TimeSpan.FromSeconds(20);

    private const int ListingsKeptAtMost = 2_000;

    private readonly Func<IFileSystemClient<string>> _drive;
    private readonly string _remoteRootId;
    private readonly string _localRoot;
    private readonly Func<long, long, DateTime, bool> _known;

    /// <summary>Whether a file here was ever seen whole by DA Drive (it has a content record), as it is now or not.</summary>
    private readonly Func<long, bool> _seenBefore;

    /// <summary>What a file here held when it was last synced (its content record), by its file ID; null if not known.</summary>
    private readonly Func<long, Integrity.ContentRecord?> _recordOf;

    /// <summary>
    /// Whether a file synced before is told of with another size or time than it was synced with: it may be the same
    /// content written again (a copy of the same file over it), and is judged against what it held, once left alone.
    /// </summary>
    private bool MayBeUnchanged(long id, long size, DateTime lastWriteTimeUtc) =>
        _recordOf(id) is { } record && (record.Size != size || record.LastWriteTimeUtc != lastWriteTimeUtc);
    private readonly IContentWitness? _witness;
    private readonly ILogger _logger;
    private readonly bool _byContent;
    private readonly IReadOnlySet<(string LinkId, string RevisionId)> _unrecorded;
    private Task<Dictionary<string, (string Link, string Revision)>>? _unrecordedPaths;

    /// <summary>Uploads an earlier run may not have recorded whose file here was found to be what went up: only these are given a shared content version.</summary>
    private readonly HashSet<(string LinkId, string RevisionId)> _confirmed = [];
    private readonly CancellationTokenSource _stopping = new();
    /// <summary>
    /// Guards this object's own fields, and only those: nothing is called out to and no work is started holding it (a
    /// listing of the Drive, a comparison, the making of a client run through the records gate and the guards, which take
    /// the service's lock). The service asks <see cref="HoldsChangesBack"/> holding its lock, and that takes no lock here
    /// at all. Held across a listing's start, this deadlocked against the service's status (found 2026-12-19).
    /// </summary>
    private readonly Lock _lock = new();

    /// <summary>The watcher's sides made over this (one per time the engine starts its watching). Replaced whole, read without a lock.</summary>
    private HereEventLog[] _logs = [];
    private readonly Dictionary<string, (long At, Task<Dictionary<string, NodeInfo<string>>?> Children)> _listings = new(StringComparer.Ordinal);
    /// <summary>
    /// Comparisons made to the end, by the file here as it was (ID, size, time) and the Drive's file and version it was
    /// compared with: the content version given, or 0 for "not the same". One that could not be made to the end (a read
    /// that failed, the file changing as it was read) is not kept: it is made again the next time.
    /// </summary>
    private readonly Dictionary<(long Id, long Size, long Ticks, string RemoteId, string Revision), long> _judged = [];

    /// <summary>Comparisons under way, so that one file told of twice (by the watcher and by a listing) is compared once.</summary>
    private readonly Dictionary<(long Id, long Size, long Ticks, string RemoteId, string Revision), Task<(Finding Finding, long Version)>> _comparing = [];

    /// <summary>
    /// Files here found the same as the Drive's file of their name in their place: as they were then (size, time), and
    /// the content version they were given. Found so, a file is recorded as seen, and so "known" from then on: told of
    /// again (by a listing and by the watcher alike), it is given that version again, so whichever way the engine hears
    /// of it first, it hears of it as the Drive's. Taken for known with nothing to give, the engine kept many files twice
    /// in an encrypted folder, where each comparison fetches the Drive's file and the two ways of hearing of a file
    /// overlap long (live, 2026-12-06).
    /// </summary>
    private readonly Dictionary<long, (long Size, long Ticks, long Version)> _adopted = [];

    /// <summary>The content version given a file here found the same as the Drive's, if it is as it was then; 0 otherwise.</summary>
    private long AdoptedVersion(long id, long size, DateTime lastWriteTimeUtc)
    {
        lock (_lock)
        {
            return _adopted.TryGetValue(id, out var adopted) && adopted.Size == size && adopted.Ticks == lastWriteTimeUtc.Ticks ? adopted.Version : 0;
        }
    }
    /// <summary>The Drive as the engine sees it, made once at first need (not under <see cref="_lock"/>).</summary>
    private readonly Lazy<IFileSystemClient<string>> _client;

    /// <summary>Files here kept back to be judged (and for <see cref="QuietFor"/> after): by place, with when they were let go of (0 while kept).</summary>
    private readonly Dictionary<string, long> _waiting = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a file here is being kept back to be judged against the Drive's, or was a moment ago. The engine, not
    /// knowing of it yet, tries to put the Drive's file in its place meanwhile, and is refused ("Something of the same
    /// name is already there"): that is no failure to show, as it goes away once the file is judged.
    /// </summary>
    /// <remarks>
    /// So is a file there that the engine does not know yet, not kept back (yet): the engine can be refused in the moment
    /// between a file being made and the watcher telling of it; and one found the same as the Drive's. That needs one look at the file, on this computer's own
    /// disk (sync folders are never on a network share), and nothing of the Drive.
    /// </remarks>
    public bool IsWaiting(string relativePath)
    {
        lock (_lock)
        {
            if (_waiting.TryGetValue(relativePath, out var letGo) && (letGo == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(letGo) < QuietFor))
            {
                return true;
            }
        }

        try
        {
            using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, Path.Combine(_localRoot, relativePath));
            var stat = LinuxFs.Describe(fd);

            // Or one found the same as the Drive's, as it is now: the engine takes the two for one as it hears of it, and a
            // refusal it had in hand before that is no failure either. Shown, those stayed on the list while a large copy
            // went on (live, 1.0.0-rc.1: 229 files "failing" for having the same name as themselves).
            return stat.Kind == NodeKind.File
                && (!_known(stat.Id, stat.Size, stat.LastWriteTimeUtc) || AdoptedVersion(stat.Id, stat.Size, stat.LastWriteTimeUtc) != 0);
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a file here changed in the last <see cref="SettleFor"/>: being written or copied in. Goes by the time its
    /// status changed, which a copy cannot set back as it sets back the modification time.
    /// </summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private bool ChangedJustNow(string relativePath)
    {
        try
        {
            using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, Path.Combine(_localRoot, relativePath));

            return LinuxFs.StatusChangedUtc(fd) is { } changed && UtcNow() - changed < SettleFor;
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A file here as it is now, if it is still the file <paramref name="id"/>, and whether its status changed in the last
    /// <see cref="SettleFor"/>; null if it is gone, another file is in its place, or it cannot be looked at. One look at
    /// this computer's own disk (sync folders are never on a network share).
    /// </summary>
    private (NodeStat Stat, bool ChangedJustNow)? AsItIs(string relativePath, long id)
    {
        try
        {
            using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, Path.Combine(_localRoot, relativePath));
            var stat = LinuxFs.Describe(fd);

            return stat.Id != id || stat.Kind != NodeKind.File
                ? null
                : (stat, LinuxFs.StatusChangedUtc(fd) is { } changed && UtcNow() - changed < SettleFor);
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Waits until a file here has been left alone for <see cref="SettleFor"/> (at most <see cref="SettleInListingAtMost"/>),
    /// and says how it is then; null if it is gone, or another file is in its place.
    /// </summary>
    private async Task<NodeStat?> SettledAsync(string relativePath, long id, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_localRoot, relativePath);
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            NodeStat stat;
            DateTime? changed;
            try
            {
                using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path);
                stat = LinuxFs.Describe(fd);
                changed = LinuxFs.StatusChangedUtc(fd);
            }
            catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (stat.Id != id || stat.Kind != NodeKind.File)
            {
                return null;
            }

            if (changed is not { } at || UtcNow() - at >= SettleFor || System.Diagnostics.Stopwatch.GetElapsedTime(since) >= SettleInListingAtMost)
            {
                return stat;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
    }

    private void Waiting(string? relativePath, bool kept)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return;
        }

        lock (_lock)
        {
            foreach (var stale in _waiting.Where(pair => pair.Value != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(pair.Value) >= QuietFor).Select(pair => pair.Key).ToList())
            {
                _waiting.Remove(stale);
            }

            _waiting[relativePath] = kept ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    /// <param name="drive">Makes the Drive client lookups are made with: the one the engine sees the Drive through.</param>
    /// <param name="remoteRootId">The sync folder's Drive folder.</param>
    /// <param name="localRoot">The sync folder here.</param>
    /// <param name="known">Whether a file here, as it is now, is one whose content is recorded as synced.</param>
    /// <param name="witness">Told the content of each file found the same, as a synced file's is.</param>
    /// <param name="byContent">
    /// For an encrypted folder: the Drive's SHA-1 is of the encrypted content, so the Drive's file is fetched (through
    /// every check a download goes through) and its plain content hashed, then dropped. No more is fetched than syncing
    /// it would fetch: one that is the same is not then downloaded, nor the one here uploaded beside it.
    /// </param>
    /// <param name="unrecorded">
    /// Uploads an earlier run sent the last request of and may not have recorded (killed, or the power lost: see
    /// CommitNotes): the file here and the Drive's of such an upload, when they are the same, are given one content
    /// version, the engine's own for the file here replaced (patch 0024). Otherwise the engine kept both.
    /// </param>
    /// <param name="recordOf">What a file here held when it was last synced, by its file ID; null if not known.</param>
    public LateAdoption(Func<IFileSystemClient<string>> drive, string remoteRootId, string localRoot, Func<long, long, DateTime, bool> known, IContentWitness? witness, ILogger logger, bool byContent = false, IReadOnlySet<(string LinkId, string RevisionId)>? unrecorded = null, Func<long, bool>? seenBefore = null, Func<long, Integrity.ContentRecord?>? recordOf = null)
    {
        _seenBefore = seenBefore ?? (_ => false);
        _recordOf = recordOf ?? (_ => null);
        _byContent = byContent;
        _unrecorded = unrecorded ?? new HashSet<(string, string)>();
        _drive = drive;
        _client = new Lazy<IFileSystemClient<string>>(() => _drive(), LazyThreadSafetyMode.ExecutionAndPublication);
        _remoteRootId = remoteRootId;
        _localRoot = localRoot;
        _known = known;
        _witness = witness;
        _logger = logger;
    }

    /// <summary>
    /// Told of each file here taken for the Drive's (false) or found unchanged though written over (true), by its place in
    /// the folder: so that what was done is shown, though nothing was sent. On the thread that found it; must not wait.
    /// </summary>
    public Action<string, long, bool>? Matched { get; set; }

    /// <summary>On archive updates, check ambiguous files as part of the listing the engine must finish.</summary>
    internal bool VerifyArchive { get; init; }

    /// <summary>The link the engine still knows by file ID, even after Delete checksums.</summary>
    internal Func<long, CancellationToken, Task<string?>>? MappedLink { get; set; }

    /// <summary>
    /// The file's last known name and immediate parent. A change proves a local move, but
    /// unchanged values leave open a move of an ancestor or a rename on another computer.
    /// </summary>
    internal Func<long, CancellationToken, Task<(string Name, long FolderId)?>>? KnownPlace { get; set; }

    /// <summary>
    /// The Drive file and version the engine has as synced with a file here of this size and time; null if it has none,
    /// or either side has changed since by what it knows.
    /// </summary>
    internal Func<long, long, DateTime, CancellationToken, Task<(string Id, string Revision)?>>? SyncedRevision { get; set; }

    /// <summary>The folder's own rules for what is left out; null if it has none.</summary>
    internal FolderRules? Exclude { get; init; }

    /// <summary>Whether a file here is left out by the folder's rules, its own or a folder's it is in.</summary>
    private bool Excluded(string relativePath) => Exclude?.Excluding(relativePath, isFolder: false) is not null;

    /// <summary>
    /// How long a new file is kept back at most, written on still or not: then passed on as it is. <see cref="HoldAtMost"/>;
    /// a test of the limit sets it shorter for the one it makes.
    /// </summary>
    internal TimeSpan HoldLimit { get; init; } = HoldAtMost;

    /// <summary>Reads a file here whole, for its hashes: <see cref="ContentReader.Read"/>; a test gives one that fails as a disk can.</summary>
    internal Func<string, CancellationToken, ContentReading> Reader { get; init; } = (path, cancellationToken) => ContentReader.Read(path, ReadRate.Unlimited, cancellationToken);

    /// <summary>How long a Drive folder's listing is used for lookups: <see cref="ListingKept"/>; a test sets it shorter for the one it makes.</summary>
    internal TimeSpan ListingLifetime { get; init; } = ListingKept;

    public void Dispose()
    {
        lock (_lock)
        {
            _recheck?.Dispose();
            _recheck = null;
        }

        _stopping.Cancel();
        _stopping.Dispose();
    }

    /// <summary>
    /// Synced files here that could not be compared with the Drive yet (the Drive did not answer for the file, or the file
    /// was caught changing as it was read), with no record to vouch for them: by their path from the sync folder. Each
    /// went to the engine as it was, so that the rest of its folder, and its move, went on; while any is here the
    /// folder is not up to date, and the engine is had read the folder again now and then (see
    /// <see cref="RecheckUnverifiedEvery"/>) until each is compared. Refused, the listing of its folder stopped at it
    /// and nothing after it synced; passed as unchanged, an edit in it stayed here, called up to date (review of
    /// 8daf93c). Not kept across a start: one without a record is compared at every start until it is.
    /// </summary>
    /// <remarks>
    /// Read without the lock, from a list made anew at each change: the service reads it holding its own lock, and a
    /// listing made holding this one asks the service (whether a name opens with a key here). Taken under both, each
    /// waited for the other for good, and the service's state no longer answered (seen in a test run, 18 December).
    /// </remarks>
    public IReadOnlyList<string> Unverified => Volatile.Read(ref _unverifiedShown);

    private IReadOnlyList<string> _unverifiedShown = [];

    /// <summary>Makes the list <see cref="Unverified"/> gives anew. Called holding <see cref="_lock"/>.</summary>
    private void ShowUnverified() =>
        Volatile.Write(ref _unverifiedShown, [.. _unverified.Values.OrderBy(p => p, StringComparer.Ordinal)]);

    /// <summary>Raised when <see cref="Unverified"/> changes.</summary>
    public event Action? UnverifiedChanged;

    /// <summary>How often the engine is had read the folder again while a file waits to be compared.</summary>
    internal TimeSpan RecheckUnverifiedEvery { get; init; } = TimeSpan.FromMinutes(1);

    private readonly Dictionary<long, string> _unverified = [];
    private Timer? _recheck;

    private void Defer(long id, string relativePath)
    {
        bool added;
        lock (_lock)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            added = !_unverified.TryGetValue(id, out var was) || was != relativePath;
            _unverified[id] = relativePath;
            ShowUnverified();
            _recheck ??= new Timer(_ => RecheckUnverified(), null, RecheckUnverifiedEvery, RecheckUnverifiedEvery);
        }

        if (added)
        {
            // Its name only where names may be: the normal log names no file (manual check of 18 December).
            _logger.LogInformation("A synced file here could not be compared with the Drive yet; the folder is read again in a while");
            _logger.LogDebug("Not compared with the Drive yet: \"{Path}\"", relativePath);
            UnverifiedChanged?.Invoke();
        }
    }

    private void Settle(long id)
    {
        bool removed;
        lock (_lock)
        {
            removed = _unverified.Remove(id);
            ShowUnverified();
            if (_unverified.Count == 0)
            {
                _recheck?.Dispose();
                _recheck = null;
            }
        }

        if (removed)
        {
            UnverifiedChanged?.Invoke();
        }
    }

    /// <summary>Has the engine read the folder again, so that each file still waiting to be compared is judged anew.</summary>
    private void RecheckUnverified()
    {
        lock (_lock)
        {
            if (_unverified.Count == 0 || _stopping.IsCancellationRequested)
            {
                return;
            }
        }

        foreach (var log in Volatile.Read(ref _logs))
        {
            log.RequestReread();
        }
    }

    public IRemoteFileSystemClientFactory OverDrive(IRemoteFileSystemClientFactory inner) => new DriveFiles(inner, this);

    public IRemoteEventLogClientFactory OverDrive(IRemoteEventLogClientFactory inner) => new DriveEvents(inner, this);

    /// <summary>
    /// Whether a Drive file in this version is one an earlier run may not have recorded uploading, and the file here is
    /// what went up. Not otherwise: for an upload the engine did record, with the file edited here since, both sides
    /// would have been given new content versions, and the edit kept twice as an edit conflict.
    /// </summary>
    private bool IsUnrecorded(string? id, string? revision)
    {
        if (_unrecorded.Count == 0 || id is not { Length: > 0 } || revision is not { Length: > 0 })
        {
            return false;
        }

        lock (_lock)
        {
            return _confirmed.Contains((id, revision));
        }
    }

    /// <summary>
    /// Finds which uploads an earlier run may not have recorded went up from the file now in their place here, before
    /// the engine starts: those are the ones to give a shared content version, on both sides. Returns their Drive files.
    /// </summary>
    public async Task<IReadOnlyList<string>> ConfirmUnrecordedAsync(CancellationToken cancellationToken)
    {
        if (_unrecorded.Count == 0)
        {
            return [];
        }

        var confirmed = new List<string>();
        foreach (var (relative, upload) in await UnrecordedPathsAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, Path.Combine(_localRoot, relative));
                var stat = LinuxFs.Describe(fd);
                if (stat.Kind == NodeKind.File && await SameAsUploadAsync(relative, stat.Id, stat.Size, upload, cancellationToken).ConfigureAwait(false))
                {
                    lock (_lock)
                    {
                        _confirmed.Add(upload);
                    }

                    confirmed.Add(upload.Link);
                }
            }
            catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
            {
                // Not here (removed, say): nothing to take for one.
            }
        }

        if (confirmed.Count > 0)
        {
            _logger.LogInformation("{Count} uploads DA Drive was finishing when it last stopped without waiting went through: each file here and the Drive's are taken for one", confirmed.Count);
        }

        return confirmed;
    }

    /// <summary>
    /// For a file here in the place of an upload an earlier run may not have recorded, found to be what went up before the
    /// engine started (<see cref="ConfirmUnrecordedAsync"/>): the upload's content version; 0 otherwise.
    /// </summary>
    private async Task<long> UnrecordedVersionAsync(string relativePath, long id, long size, CancellationToken cancellationToken)
    {
        if (_unrecorded.Count == 0 || Excluded(relativePath))
        {
            return 0;
        }

        lock (_lock)
        {
            if (_confirmed.Count == 0)
            {
                return 0;
            }
        }

        var paths = await UnrecordedPathsAsync(cancellationToken).ConfigureAwait(false);
        if (!paths.TryGetValue(relativePath, out var upload) || !IsUnrecorded(upload.Link, upload.Revision))
        {
            return 0;
        }

        // The file confirmed may have changed since: judged again as it is now.
        return await SameAsUploadAsync(relativePath, id, size, upload, cancellationToken).ConfigureAwait(false) ? Adoption.VersionOf(upload.Link, upload.Revision) : 0;
    }

    /// <summary>Whether the file here is what went up in that upload: its SHA-1 that of the Drive's file in that version. Never throws.</summary>
    private async Task<bool> SameAsUploadAsync(string relativePath, long id, long size, (string Link, string Revision) upload, CancellationToken cancellationToken)
    {
        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            var counterpart = await CounterpartAsync(relativePath, both.Token).ConfigureAwait(false);
            if (counterpart is not { IsHeld: false } || counterpart.Id != upload.Link || counterpart.RevisionId != upload.Revision || counterpart.Size != size)
            {
                return false;
            }

            var path = Path.Combine(_localRoot, relativePath);
            var reading = await Task.Run(() => Reader(path, both.Token), both.Token).ConfigureAwait(false);
            if (reading is not { Outcome: ReadOutcome.Read, Hashes: { } hashes } || reading.Stat.Id != id || reading.Stat.Size != size)
            {
                return false;
            }

            var digest = counterpart.Sha1Digest is { Length: > 0 } signed ? signed
                : _byContent ? await DrivesSha1Async(counterpart, both.Token).ConfigureAwait(false)
                : null;

            return digest is not null && string.Equals(Convert.ToHexString(hashes.Sha1), digest, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("An upload an earlier run may not have recorded could not be compared: {ExceptionType}", ex.GetType().Name);

            return false;
        }
    }

    /// <summary>Where in this sync folder the uploads an earlier run may not have recorded are: by place, each upload's file and version. Found once.</summary>
    private Task<Dictionary<string, (string Link, string Revision)>> UnrecordedPathsAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            // Started on the thread pool: its first steps, run here, would ask the Drive holding the lock (see _lock).
            return _unrecordedPaths ??= Task.Run(FindAsync, CancellationToken.None);
        }

        async Task<Dictionary<string, (string Link, string Revision)>> FindAsync()
        {
            var client = _client.Value;

            // Only looked at: what is read here is not shown to the engine (see RecordsGate.OnlyLooking).
            using var looking = Records.RecordsGate.OnlyLooking();
            var found = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            foreach (var (link, revision) in _unrecorded)
            {
                try
                {
                    var item = await client.GetInfoAsync(NodeInfo<string>.File().WithId(link), cancellationToken).ConfigureAwait(false);
                    var names = new List<string> { item.Name };
                    var parent = item.ParentId;
                    for (var depth = 0; parent is { Length: > 0 } && parent != _remoteRootId && depth < 128; depth++)
                    {
                        var folder = await client.GetInfoAsync(NodeInfo<string>.Directory().WithId(parent), cancellationToken).ConfigureAwait(false);
                        names.Insert(0, folder.Name);
                        parent = folder.ParentId;
                    }

                    if (parent == _remoteRootId)
                    {
                        found[string.Join('/', names)] = (link, revision);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Gone, or not to be read here: none of this sync folder's business.
                }
            }

            return found;
        }
    }

    public ILocalFileSystemClientFactory OverHere(ILocalFileSystemClientFactory inner) => new HereFiles(inner, this);

    public ILocalEventLogClientFactory OverHere(ILocalEventLogClientFactory inner) => new HereEvents(inner, this);

    /// <summary>A Drive file's content version, when it is a file with a version; 0 otherwise.</summary>
    private static long VersionOnDrive(string? id, string? revision, bool isDirectory) =>
        !isDirectory && id is { Length: > 0 } && revision is { Length: > 0 } ? Adoption.VersionOf(id, revision) : 0;

    /// <summary>What a file here is found to be against the Drive's file of its name in its place.</summary>
    private enum Finding
    {
        /// <summary>Known to the engine already or different from its Drive counterpart.</summary>
        None,

        /// <summary>No counterpart on Drive. A create already queued by the watcher must keep its own version.</summary>
        NewHere,

        /// <summary>The file belongs to another Drive link. Its content must follow that link through a move.</summary>
        Moved,

        /// <summary>A possible move that could not safely be given a content version.</summary>
        MoveUnverified,

        /// <summary>
        /// Read whole and not the same as the Drive's file of its name in its place (a comparison's own answer, turned into
        /// <see cref="None"/> or <see cref="ChangedHere"/> before it is given out).
        /// </summary>
        Differs,

        /// <summary>
        /// The engine's own synced file, the Drive's version still the one it synced, and the file here not that content any
        /// more, its size and time as they were: written here with its time put back. Its content must go up.
        /// </summary>
        ChangedHere,

        /// <summary>The same as the Drive's file: given its content version.</summary>
        Same,

        /// <summary>Smaller than the Drive's file of its name: perhaps still being written; judged again when it is whole.</summary>
        Shorter,

        /// <summary>
        /// A file synced before, written again with what it held then (a copy of the same file over it): its content is
        /// unchanged, whatever its time; the engine keeps the content version it has for it.
        /// </summary>
        Unchanged,

        /// <summary>
        /// The comparison with the Drive's file could not be made to the end just now: the file changed as it was read
        /// (a copy giving it its time at that moment), or the Drive could not be asked. That says nothing of the file:
        /// one kept back is compared again (see <see cref="TryAgainAfter"/>). Taken for "not the same", a file that was
        /// the Drive's was kept twice (LateSeedingTests, twice on loaded machines, 15 December 2026).
        /// </summary>
        NotTold,

        /// <summary>
        /// A file synced before, with no record to vouch for it, that cannot be read here (no permission, a bad block):
        /// nothing tells whether it holds an edit. It is given a version of its own (<see cref="UnreadVersion"/>), so that
        /// the engine takes it for changed: it tries to send it, cannot read it, and names it as not synced, trying again
        /// from time to time; once it can be read, its bytes go up and the Drive keeps the version they replace. Left to
        /// the engine as unchanged, an edit with its size and time put back was called up to date while the Drive kept the
        /// old bytes, and the damage check's next pass then recorded the edit as the file's own (review of ec1169c).
        /// Refused, it stopped the listing of its whole folder.
        /// </summary>
        Unread,

        /// <summary>
        /// A synced file with no record to vouch for it that could not be compared just now (see <see cref="Unverified"/>):
        /// passed to the engine as it is, and compared again when the folder is next read.
        /// </summary>
        Deferred,
    }

    /// <summary>
    /// The version given a file that could not be read (see <see cref="Finding.Unread"/>): the same for as long as its
    /// size and time stay, so the engine sees one change, not one at each look; in <see cref="ContentVersion"/>'s range,
    /// which no file's bytes reach but by a chance of one in 2^62.
    /// </summary>
    private static long UnreadVersion(long id, long size, DateTime lastWriteTimeUtc) =>
        long.MinValue | (System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"not read\n{id}\n{size}\n{lastWriteTimeUtc.Ticks}"))) & 0x3FFF_FFFF_FFFF_FFFF);

    /// <summary>How long a file kept back is left before a comparison that could not be made to the end is made again.</summary>
    internal static readonly TimeSpan TryAgainAfter = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Judges a file here that the engine is told of: the content version to give it, when it is the same as the Drive's
    /// file of its name in its place. Never throws: a file that cannot be judged is left as it is.
    /// </summary>
    /// <param name="replaced">The file ID of a synced file this one was put in the place of; 0 if none.</param>
    private async Task<(Finding Finding, long Version)> JudgeAsync(string relativePath, long id, long size, DateTime lastWriteTimeUtc, CancellationToken cancellationToken, long replaced = 0)
    {
        var mapped = new System.Runtime.CompilerServices.StrongBox<string?>();
        var judged = await JudgeOnceAsync(relativePath, id, size, lastWriteTimeUtc, cancellationToken, replaced, mapped).ConfigureAwait(false);

        // Not to be told just now, of a file the engine has as synced (or one whose mapping could not be asked): in a sync
        // folder, passed on as it is and compared again later (see Unverified). An archive's update refuses it instead,
        // as it may not end with old bytes in the archive.
        if (!VerifyArchive && id != 0 && (judged.Finding == Finding.MoveUnverified || (judged.Finding == Finding.NotTold && mapped.Value is not null)))
        {
            Defer(id, relativePath);

            return (Finding.Deferred, 0);
        }

        Settle(id);

        return judged;
    }

    private async Task<(Finding Finding, long Version)> JudgeOnceAsync(
        string relativePath, long id, long size, DateTime lastWriteTimeUtc, CancellationToken cancellationToken, long replaced, System.Runtime.CompilerServices.StrongBox<string?> mappedOut)
    {
        if (relativePath.Length == 0 || id == 0 || Excluded(relativePath))
        {
            return (Finding.None, 0);
        }

        if (AdoptedVersion(id, size, lastWriteTimeUtc) is var adopted and not 0)
        {
            return (Finding.Same, adopted);
        }

        if (_known(id, size, lastWriteTimeUtc))
        {
            return (Finding.None, 0);
        }

        // A file synced before, with another time or size than then: compared with what it held then, as Seafile does, not
        // with the Drive's. The same bytes are no edit, and do not go up again as a new version.
        // One put in the place of a synced file is compared with what that one held.
        if ((_recordOf(id) ?? (replaced != 0 ? _recordOf(replaced) : null)) is { } record)
        {
            return record.Size == size ? await UnchangedAsync(relativePath, id, size, record, cancellationToken).ConfigureAwait(false) : (Finding.None, 0);
        }

        var checkingMove = MappedLink is not null;
        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            var mapped = MappedLink is { } lookup ? await lookup(id, both.Token).ConfigureAwait(false) : null;
            mappedOut.Value = mapped;

            checkingMove = mapped is not null;
            var counterpart = await CounterpartAsync(relativePath, both.Token).ConfigureAwait(false);

            // A whole directory can move while a file keeps both its name and its parent ID. The
            // Drive entry at the new path may be about to disappear. Only the mapped link can
            // vouch for the bytes, even if the displaced file happens to contain those exact bytes.
            if (mapped is not null && mapped != counterpart?.Id)
            {
                var linked = await LinkedFileAsync(mapped, both.Token).ConfigureAwait(false);
                if (!VerifyArchive && KnownPlace is { } place && await place(id, both.Token).ConfigureAwait(false) is { } known
                    && known.Name == Path.GetFileName(relativePath) && known.FolderId == FolderIdOf(Path.GetDirectoryName(relativePath) ?? string.Empty))
                {
                    // This may also be a rename on another computer. Use the usual revision check
                    // below so that a pure move sends nothing and a local edit follows the move.
                    counterpart = linked;
                }
                else if (linked is not null || counterpart is not null || VerifyArchive)
                {
                    var withLinked = linked is null ? Finding.NotTold : await CompareWithLinkedAsync(relativePath, id, size, lastWriteTimeUtc, linked).ConfigureAwait(false);
                    if (withLinked == Finding.Same)
                    {
                        return (Finding.None, 0);
                    }

                    // Not told just now (the Drive did not answer, the file was caught changing): compared again, not sent
                    // up as different. Sent up, a file only moved here had a second version of the same bytes, fetched
                    // again by the other computers (review of 8daf93c).
                    if (linked is not null && withLinked == Finding.NotTold)
                    {
                        return (Finding.MoveUnverified, 0);
                    }

                    // Not to be read here: named, not refused, or the listing of the folder stopped at it and what came
                    // after it in the folder never synced (review of ec1169c).
                    if (withLinked == Finding.Unread || await TryReadVersionAsync(relativePath, id, size, lastWriteTimeUtc, both.Token).ConfigureAwait(false) is not { } hashes)
                    {
                        return (Finding.Unread, UnreadVersion(id, size, lastWriteTimeUtc));
                    }

                    return (Finding.Moved, ContentVersion(hashes));
                }
            }
            else
            {
                checkingMove = false;
            }

            if (counterpart is null)
            {
                return (Finding.NewHere, 0);
            }

            // No signed digest to compare with (an old upload, or a server that leaves it out). A file whose Drive link
            // moved is compared with that link's content, fetched as in an encrypted folder: refused instead, the
            // engine's listing of its folder failed every minute, so nothing in that folder synced and a rename made on
            // another computer never arrived (review of f7db3f5).
            var fetch = !_byContent && counterpart.Sha1Digest is not { Length: > 0 };
            if (counterpart is not { IsHeld: false, Id: { Length: > 0 } remoteId, RevisionId: { Length: > 0 } revision } || counterpart.IsDirectory())
            {
                return (checkingMove ? Finding.MoveUnverified : Finding.None, 0);
            }

            // A Proton Doc or Sheet's placeholder (see Adoption.IsDocumentPlaceholder): the document has nothing stored and
            // no signed details, and here is the line DA Drive gives it. There is nothing to compare: fetched, the empty
            // document differed from the line, and the placeholder went up as an edit, refused every minute, so that the
            // folder never said it was up to date (a test run of 18 December). Left to the engine, as before.
            if (fetch && counterpart is { Size: <= 0, SizeOnStorage: null or 0 }
                && await Task.Run(() => Adoption.IsDocumentPlaceholder(Path.Combine(_localRoot, relativePath), Path.GetFileName(relativePath), size), both.Token).ConfigureAwait(false))
            {
                return (Finding.None, 0);
            }

            // Without a digest the content is fetched and compared, moved or not: a file with no record to vouch for it is
            // judged only after Delete checksums, or until a transfer or this comparison has recorded it, so this is once
            // for each such file. Fetched only when it looked moved, an edit stayed here when the names agreed again (a
            // move here and on the Drive alike, of the file or of a folder above it), or when it had not moved at all
            // (reviews of ec1169c and 8daf93c).

            // Compared before, to the end, with this version of the Drive's file: a new version of it is compared anew.
            var key = (id, size, lastWriteTimeUtc.Ticks, remoteId, revision);
            long? judged = null;
            lock (_lock)
            {
                if (_judged.TryGetValue(key, out var before))
                {
                    judged = before;
                }
            }

            if (judged is { } earlier)
            {
                return earlier == 0 ? await ChangedHereAsync(relativePath, id, size, lastWriteTimeUtc, remoteId, revision, both.Token).ConfigureAwait(false) : (Finding.Same, earlier);
            }

            // Without its signed details the Drive gives no plain size to go by (the size of what is stored, larger): only
            // the content tells. Gone by it, an edit made here to such a file stayed here when the file moved.
            if (!fetch && size < counterpart.Size)
            {
                return (Finding.Shorter, 0);
            }

            // Recorded meanwhile (a file this computer has just downloaded): known to the engine.
            if ((!fetch && size != counterpart.Size) || _known(id, size, lastWriteTimeUtc))
            {
                return AdoptedVersion(id, size, lastWriteTimeUtc) is var meanwhile and not 0 ? (Finding.Same, meanwhile) : (Finding.None, 0);
            }

            // Compared once, for all who ask meanwhile.
            Task<(Finding Finding, long Version)> comparing;
            lock (_lock)
            {
                if (!_comparing.TryGetValue(key, out comparing!))
                {
                    // Started on the thread pool, not run here holding the lock (see _lock).
                    comparing = Task.Run(() => CompareAsync(relativePath, id, size, lastWriteTimeUtc, counterpart, key, fetch), CancellationToken.None);
                    _comparing[key] = comparing;
                }
            }

            try
            {
                var compared = await comparing.WaitAsync(both.Token).ConfigureAwait(false);

                // Caught changing as it was read, or the Drive did not answer: that cannot establish that the engine may
                // safely move the old bytes, and it passes: compared again.
                if (checkingMove && compared.Finding == Finding.NotTold)
                {
                    return (Finding.MoveUnverified, 0);
                }

                // A file synced before that cannot be read: named until it can be, then sent (see Finding.Unread). Held
                // back, it stopped the listing of its whole folder for good (review of f7db3f5); left to the engine as
                // unchanged, an edit in it was called up to date (review of ec1169c). One the engine does not know is
                // new to it, and it says so when it cannot read it.
                if (compared.Finding == Finding.Unread)
                {
                    return mapped is not null ? (Finding.Unread, UnreadVersion(id, size, lastWriteTimeUtc)) : (Finding.None, 0);
                }

                return compared.Finding == Finding.Differs
                    ? await ChangedHereAsync(relativePath, id, size, lastWriteTimeUtc, remoteId, revision, both.Token).ConfigureAwait(false)
                    : compared;
            }
            finally
            {
                lock (_lock)
                {
                    if (comparing.IsCompleted && _comparing.TryGetValue(key, out var kept) && kept == comparing)
                    {
                        _comparing.Remove(key);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The Drive could not be asked, or the file read: not told. Where nothing is kept back to be compared again,
            // the engine does what it did before.
            _logger.LogDebug("Whether a file here is the same as the Drive's could not be told: {ExceptionType}", ex.GetType().Name);

            return (checkingMove ? Finding.MoveUnverified : Finding.NotTold, 0);
        }
    }

    /// <summary>
    /// Reads a file synced before whole and compares it with what it held when last synced (its content record): the
    /// same, and it is recorded as it is now, so that it is known from here on.
    /// </summary>
    private async Task<(Finding Finding, long Version)> UnchangedAsync(string relativePath, long id, long size, Integrity.ContentRecord record, CancellationToken cancellationToken)
    {
        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            var path = Path.Combine(_localRoot, relativePath);
            var reading = await Task.Run(() => Reader(path, both.Token), both.Token).ConfigureAwait(false);
            if (reading is not { Outcome: ReadOutcome.Read, Hashes: { } hashes } || reading.Stat.Id != id || reading.Stat.Size != size
                || !hashes.Sha256.AsSpan().SequenceEqual(record.Sha256))
            {
                return (Finding.None, 0);
            }

            _witness?.Saw(id, size, reading.Stat.LastWriteTimeUtc, hashes);
            _logger.LogDebug("A synced file here was written again with what it held: not an edit, nothing sent: \"{Path}\"", relativePath);
            Matched?.Invoke(relativePath, size, true);

            return (Finding.Unchanged, 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not read: the engine takes it as it did before, as an edit.
            _logger.LogDebug("Whether a synced file here is as it was could not be told: {ExceptionType}", ex.GetType().Name);

            return (Finding.None, 0);
        }
    }

    /// <summary>Reads the file here whole and compares it with the Drive's file: once for each file as it is and Drive version.</summary>
    /// <param name="fetch">Fetch the Drive's content to compare with when it has no signed digest, as in an encrypted folder.</param>
    private async Task<(Finding Finding, long Version)> CompareAsync(
        string relativePath, long id, long size, DateTime lastWriteTimeUtc, NodeInfo<string> counterpart, (long Id, long Size, long Ticks, string RemoteId, string Revision) key,
        bool fetch = false)
    {
        await Task.Yield();
        var (_, _, _, remoteId, revision) = key;
        var token = _stopping.Token;
        try
        {
            var path = Path.Combine(_localRoot, relativePath);
            ContentReading reading;
            try
            {
                reading = await Task.Run(() => Reader(path, token), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not to be opened here (no permission, say): as one the disk cannot read (see Finding.Unread). Taken for
                // "not told", it was compared again for good.
                _logger.LogDebug("A file here could not be read to be compared with the Drive's: {ExceptionType}", ex.GetType().Name);

                return (Finding.Unread, 0);
            }

            var whole = reading is { Outcome: ReadOutcome.Read, Hashes: not null } && reading.Stat.Id == id && reading.Stat.Size == size;
            var digest = counterpart.Sha1Digest is { Length: > 0 } signed ? signed
                : whole && (_byContent || fetch) ? await DrivesSha1Async(counterpart, token).ConfigureAwait(false)
                : null;
            var same = whole && digest is not null && string.Equals(Convert.ToHexString(reading.Hashes!.Sha1), digest, StringComparison.OrdinalIgnoreCase);
            var version = same ? Adoption.VersionOf(remoteId, revision) : 0;

            // Kept only when compared to the end: a read that failed, or caught the file changing, says nothing of it. Kept,
            // a failure that went away was taken for "not the same" until the file changed (review of 2026-12-05).
            if (whole && digest is not null)
            {
                lock (_lock)
                {
                    if (_judged.Count > 100_000)
                    {
                        _judged.Clear();
                    }

                    _judged[key] = version;
                }
            }

            if (same)
            {
                lock (_lock)
                {
                    if (_adopted.Count > 100_000)
                    {
                        _adopted.Clear();
                    }

                    _adopted[id] = (size, lastWriteTimeUtc.Ticks, version);
                }

                _witness?.Saw(id, size, reading.Stat.LastWriteTimeUtc, reading.Hashes!);
                _logger.LogDebug("A file here is the same as the Drive's file of its name in its place: taken for it, not copied either way: \"{Path}\"", relativePath);
                Matched?.Invoke(relativePath, size, false);

                return (Finding.Same, version);
            }

            // Compared to the end and not the same; or caught changing as it was read, which says nothing of it; or one the
            // disk cannot read (see Finding.Unread). (One that is no file any more is left to the engine.)
            return reading.Outcome == ReadOutcome.Changed || (reading.Outcome == ReadOutcome.Read && !whole) ? (Finding.NotTold, 0)
                : whole && digest is not null ? (Finding.Differs, 0)
                : reading.Outcome == ReadOutcome.Unreadable ? (Finding.Unread, 0)
                : (Finding.None, 0);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The Drive could not be asked, or the file read: not told (see Finding.NotTold).
            _logger.LogDebug("Whether a file here is the same as the Drive's could not be told: {ExceptionType}", ex.GetType().Name);

            return (Finding.NotTold, 0);
        }
    }

    /// <summary>
    /// Whether a new file here may turn out to be the Drive's file of its name in its place: the engine does not know it,
    /// and there is such a Drive file, no smaller. Nothing is read. Never throws.
    /// </summary>
    private async Task<bool> MayBeTheDrivesAsync(string relativePath, long id, long size, DateTime lastWriteTimeUtc, CancellationToken cancellationToken)
    {
        if (relativePath.Length == 0 || id == 0 || Excluded(relativePath) || _known(id, size, lastWriteTimeUtc))
        {
            return false;
        }

        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            var counterpart = await CounterpartAsync(relativePath, both.Token).ConfigureAwait(false);

            return counterpart is { IsHeld: false, Id.Length: > 0, RevisionId.Length: > 0 } && (_byContent || counterpart.Sha1Digest is { Length: > 0 })
                && !counterpart.IsDirectory() && size <= counterpart.Size;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Whether a file here may be the Drive's could not be told: {ExceptionType}", ex.GetType().Name);

            return false;
        }
    }

    /// <summary>
    /// The SHA-1 of a Drive file's content as the engine would get it, fetched and dropped: for an encrypted folder, its
    /// plain content, checked on the way as every download is.
    /// </summary>
    private async Task<string> DrivesSha1Async(NodeInfo<string> file, CancellationToken cancellationToken)
    {
        var client = _client.Value;

        using var looking = Records.RecordsGate.OnlyLooking();
        using var source = await client.OpenFileForReadingAsync(file, cancellationToken).ConfigureAwait(false);
        await using var sink = new HashingSink();
        await source.CopyContentToAsync(sink, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("A Drive file was fetched to be compared with the file of its name here: {Id}", file.Id);

        return Convert.ToHexString(sink.Finish());
    }

    /// <summary>Hashes what is written to it, and keeps none of it.</summary>
    private sealed class HashingSink : Stream
    {
        private readonly IncrementalHash _sha1 = IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
        private long _length;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public byte[] Finish() => _sha1.GetHashAndReset();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _sha1.AppendData(buffer);
            _length += buffer.Length;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);

            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));

            return Task.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _sha1.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A file here read whole and not the same as the Drive's file of its name in its place: an edit made here with its
    /// size and time put back, when the engine has it as synced with that very version of the Drive's file. Without a
    /// content record to tell it (after Delete checksums) it stayed off the Drive while the folder said it was up to date,
    /// until the file next changed (review of 16484d0). Given a content version from its bytes, it goes up as an edit, and
    /// the Drive keeps the version it replaces. Anything else that differs (a newer version on the Drive, a file the engine
    /// does not have as synced) is left to the engine, as before. Archives check such files their own way.
    /// </summary>
    private async Task<(Finding Finding, long Version)> ChangedHereAsync(
        string relativePath, long id, long size, DateTime lastWriteTimeUtc, string remoteId, string revision, CancellationToken token)
    {
        if (VerifyArchive || SyncedRevision is not { } synced
            || await synced(id, size, lastWriteTimeUtc, token).ConfigureAwait(false) is not { } was
            || was.Id != remoteId || was.Revision != revision)
        {
            return (Finding.None, 0);
        }

        var hashes = await ReadVersionAsync(relativePath, id, size, lastWriteTimeUtc, token).ConfigureAwait(false);
        _logger.LogInformation("A synced file here holds other content than the Drive's version it was synced with, with its size and time as they were: it goes up as an edit");

        return (Finding.ChangedHere, ContentVersion(hashes));
    }

    /// <summary>The ID of a folder below the sync folder (by its path from it), as the file client gives it to the engine.</summary>
    private long FolderIdOf(string relativeFolder)
    {
        using var folder = LinuxFs.OpenDirectoryBelow(_localRoot, Path.Combine(_localRoot, relativeFolder));

        return LinuxFs.Describe(folder).Id;
    }

    // Nothing by that name on Drive can also mean a remote deletion. Do not turn that into a
    // local edit just because the engine still remembers the link: null when it is gone (or held, or no file).
    private async Task<NodeInfo<string>?> LinkedFileAsync(string link, CancellationToken token)
    {
        var client = _client.Value;

        using var looking = Records.RecordsGate.OnlyLooking();
        try
        {
            var file = await client.GetInfoAsync(NodeInfo<string>.File().WithId(link), token).ConfigureAwait(false);
            return file.IsHeld || file.IsDirectory() ? null : file;
        }
        catch (FileSystemClientException ex) when (ex.ErrorCode is FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a file moved here holds just what the Drive file the engine moves with it holds (its current version):
    /// compared as a file is with its counterpart, to the end, and recorded so when it does (<see cref="Finding.Same"/>);
    /// <see cref="Finding.Unread"/> for one that cannot be read here. Without a signed digest the Drive's content is
    /// fetched, its stored size not gone by: refused as "not the same", such a file went up again and came down again on
    /// the other computers (review of ec1169c). Anything else that says nothing (a read caught changing, a Drive that does
    /// not answer) is not the same: its bytes go up, which loses nothing.
    /// </summary>
    private async Task<Finding> CompareWithLinkedAsync(string relativePath, long id, long size, DateTime lastWriteTimeUtc, NodeInfo<string> linked)
    {
        var fetch = !_byContent && linked.Sha1Digest is not { Length: > 0 };
        if (linked is not { Id: { Length: > 0 } linkId, RevisionId: { Length: > 0 } revision } || (!fetch && linked.Size != size))
        {
            return Finding.Differs;
        }

        var (finding, _) = await CompareAsync(relativePath, id, size, lastWriteTimeUtc, linked, (id, size, lastWriteTimeUtc.Ticks, linkId, revision), fetch).ConfigureAwait(false);

        return finding;
    }

    /// <summary>The Drive's item of that name in that place, below the sync folder's Drive folder; null if there is none.</summary>
    private async Task<NodeInfo<string>?> CounterpartAsync(string relativePath, CancellationToken cancellationToken)
    {
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var folderId = _remoteRootId;
        for (var i = 0; i < parts.Length; i++)
        {
            var children = await ChildrenAsync(folderId, cancellationToken).ConfigureAwait(false);
            if (children is null || !children.TryGetValue(parts[i], out var child))
            {
                return null;
            }

            if (i == parts.Length - 1)
            {
                return child;
            }

            if (!child.IsDirectory() || child.IsHeld || child.Id is not { Length: > 0 } childId)
            {
                return null;
            }

            folderId = childId;
        }

        return null;
    }

    /// <summary>A Drive folder's items by name, as listed a moment ago (asked for once for all who want it meanwhile).</summary>
    private Task<Dictionary<string, NodeInfo<string>>?> ChildrenAsync(string folderId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_listings.TryGetValue(folderId, out var kept) && System.Diagnostics.Stopwatch.GetElapsedTime(kept.At, now) < ListingLifetime
                && !kept.Children.IsFaulted && !kept.Children.IsCanceled)
            {
                return kept.Children;
            }

            if (_listings.Count >= ListingsKeptAtMost)
            {
                _listings.Clear();
            }

            // Started on the thread pool: run here, the listing's first steps went through the records gate and the guards,
            // into the service's lock, holding this one (see _lock).
            var listing = Task.Run(() => ListAsync(folderId, cancellationToken), CancellationToken.None);
            _listings[folderId] = (now, listing);

            return listing;
        }
    }

    private async Task<Dictionary<string, NodeInfo<string>>?> ListAsync(string folderId, CancellationToken cancellationToken)
    {
        var client = _client.Value;

        // Only looked at: a listing read to compare is not one shown to the engine, and an accepted change it finds as
        // recorded is still to be passed on (see RecordsGate.OnlyLooking).
        using var looking = Records.RecordsGate.OnlyLooking();
        var children = new Dictionary<string, NodeInfo<string>>(StringComparer.Ordinal);
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(folderId), cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(child.Name))
            {
                children[child.Name] = child;
            }
        }

        return children;
    }

    private string RelativeOf(string? folderPath, string name)
    {
        if (string.IsNullOrEmpty(folderPath))
        {
            return name;
        }

        var full = Path.IsPathRooted(folderPath) ? Path.Combine(folderPath, name) : Path.Combine(_localRoot, folderPath, name);
        var relative = Path.GetRelativePath(_localRoot, full);

        // Outside the root only when its first part is "..": a folder named "..archive" is inside it (review of 2026-12-05).
        return relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? string.Empty : relative;
    }

    // --- The Drive's side: every file has the content version made from its ID and version.

    private sealed class DriveFiles(IRemoteFileSystemClientFactory inner, LateAdoption owner) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => new DriveClient(inner.CreateClient(parameters), owner);
    }

    private sealed class DriveClient(IFileSystemClient<string> inner, LateAdoption owner) : FileSystemClientDecoratorBase<string>(inner)
    {
        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var entry in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
            {
                yield return entry.ContentVersionHint == 0 && !entry.IsHeld && VersionOnDrive(entry.Id, entry.RevisionId, entry.IsDirectory()) is var version and not 0
                    ? entry.WithContentVersionHint(version, forKnown: owner.IsUnrecorded(entry.Id, entry.RevisionId))
                    : entry;
            }
        }
    }

    private sealed class DriveEvents(IRemoteEventLogClientFactory inner, LateAdoption owner) : IRemoteEventLogClientFactory
    {
        public IEventLogClient<string> CreateClientForShare(string shareId, Proton.Drive.Shared.Repository.IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new DriveEventLog(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), owner);

        public IEventLogClient<string> CreateClientForVolume(string volumeId, Proton.Drive.Shared.Repository.IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new DriveEventLog(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), owner);
    }

    private sealed class DriveEventLog : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly LateAdoption _owner;

        public DriveEventLog(IEventLogClient<string> inner, LateAdoption owner)
        {
            _inner = inner;
            _owner = owner;
            _inner.LogEntriesReceived += OnEntries;
        }

        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public void Enable() => _inner.Enable();

        public void Disable() => _inner.Disable();

        public Task GetEventsAsync() => _inner.GetEventsAsync();

        public void Dispose()
        {
            _inner.LogEntriesReceived -= OnEntries;
            (_inner as IDisposable)?.Dispose();
        }

        private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<string> args)
        {
            var any = false;
            var entries = args.Entries.Select(entry =>
            {
                if (entry.ContentVersionHint != 0 || entry.ChangeType is not (EventLogChangeType.Created or EventLogChangeType.CreatedOrMovedTo
                    or EventLogChangeType.Changed or EventLogChangeType.ChangedOrMoved or EventLogChangeType.Moved))
                {
                    return entry;
                }

                var version = VersionOnDrive(entry.Id, entry.RevisionId, entry.Attributes.HasFlag(FileAttributes.Directory));
                any |= version != 0;

                return version == 0 ? entry : entry with { ContentVersionHint = version, ContentVersionHintForKnown = _owner.IsUnrecorded(entry.Id, entry.RevisionId) };
            }).ToList();

            LogEntriesReceived?.Invoke(this, !any ? args : new EventLogEntriesReceivedEventArgs<string>(entries, args.ConsiderEventsProcessed)
            {
                VolumeId = args.VolumeId,
                Scope = args.Scope,
            });
        }
    }

    // --- This computer's side: a file the engine does not know yet is judged against the Drive's.

    private sealed class HereFiles(ILocalFileSystemClientFactory inner, LateAdoption owner) : ILocalFileSystemClientFactory
    {
        public IFileSystemClient<long> CreateClassicClient() => new HereClient(inner.CreateClassicClient(), owner);

        public IFileSystemClient<long> CreateOnDemandHydrationClient() => new HereClient(inner.CreateOnDemandHydrationClient(), owner);

        public IPhotoFileSystemClient<long> CreatePhotoClient() => inner.CreatePhotoClient();
    }

    // An archive is stopped as soon as the engine goes idle. A later damage check cannot make a same-size,
    // same-time edit part of this update. Give the engine a distinct version during enumeration, without
    // touching the source file. Only a successful transfer will replace the old verified record.
    private async Task<NodeInfo<long>> CheckArchiveAsync(string relative, NodeInfo<long> entry, CancellationToken token)
    {
        var record = _recordOf(entry.Id);
        if (record is not null && (record.Size != entry.Size || record.LastWriteTimeUtc != entry.LastWriteTimeUtc))
        {
            // The engine already sees an ordinary edit.
            return entry;
        }

        // One that cannot be read is named as not archived, not refused: refused, the listing of its folder stopped at it.
        if (await TryReadVersionAsync(relative, entry.Id, entry.Size, entry.LastWriteTimeUtc, token).ConfigureAwait(false) is not { } hashes)
        {
            return entry.WithContentVersionHint(UnreadVersion(entry.Id, entry.Size, entry.LastWriteTimeUtc), forKnown: true);
        }

        return record is not null && hashes.Sha256.AsSpan().SequenceEqual(record.Sha256)
            ? entry : entry.WithContentVersionHint(ContentVersion(hashes), forKnown: true);
    }

    /// <summary>
    /// <see cref="ReadVersionAsync"/>, but null for a file that cannot be read here (no permission, a bad block), which
    /// waits for nobody: one caught changing, or gone, still throws, as that passes.
    /// </summary>
    private async Task<ContentHashes?> TryReadVersionAsync(string relative, long id, long size, DateTime time, CancellationToken token)
    {
        ContentReading reading;
        try
        {
            var path = Path.Combine(_localRoot, relative);
            reading = await Task.Run(() => Reader(path, token), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (reading.Outcome == ReadOutcome.Unreadable)
        {
            return null;
        }

        if (reading is not { Outcome: ReadOutcome.Read, Hashes: { } hashes }
            || reading.Stat.Id != id || reading.Stat.Size != size || reading.Stat.LastWriteTimeUtc != time)
        {
            throw new FileSystemClientException<long>("The local file could not be verified", FileSystemErrorCode.IntegrityFailure, id);
        }

        return hashes;
    }

    private async Task<ContentHashes> ReadVersionAsync(string relative, long id, long size, DateTime time, CancellationToken token)
    {
        ContentReading reading;
        try
        {
            var path = Path.Combine(_localRoot, relative);
            reading = await Task.Run(() => Reader(path, token), token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            throw new FileSystemClientException<long>("The local file could not be read", FileSystemErrorCode.LocalStorageError, id);
        }

        if (reading is not { Outcome: ReadOutcome.Read, Hashes: { } hashes }
            || reading.Stat.Id != id || reading.Stat.Size != size || reading.Stat.LastWriteTimeUtc != time)
        {
            throw new FileSystemClientException<long>("The local file could not be verified", FileSystemErrorCode.IntegrityFailure, id);
        }

        return hashes;
    }

    // Disjoint from both Adoption.VersionOf and the engine's own non-negative versions.
    private static long ContentVersion(ContentHashes hashes) =>
        long.MinValue | (System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(hashes.Sha256) & 0x3FFF_FFFF_FFFF_FFFF);

    private sealed class HereClient(IFileSystemClient<long> inner, LateAdoption owner) : FileSystemClientDecoratorBase<long>(inner)
    {
        public override async IAsyncEnumerable<NodeInfo<long>> EnumerateAsync(NodeInfo<long> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var entry in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
            {
                if (entry.IsDirectory() || entry.IsHeld || entry.ContentVersionHint != 0)
                {
                    yield return entry;
                    continue;
                }

                var relative = owner.RelativeOf(info.Path, entry.Name);
                var now = entry;

                // The file of an upload an earlier run may not have recorded: when it is what went up, taken for the
                // Drive's, though the engine knows it.
                if (await owner.UnrecordedVersionAsync(relative, entry.Id, entry.Size, cancellationToken).ConfigureAwait(false) is var unrecorded and not 0)
                {
                    yield return entry.WithContentVersionHint(unrecorded, forKnown: true);
                    continue;
                }

                // Being written while the folder is read (a copy into a folder just made, which the engine reads at once):
                // judged once it has been left alone, as the watcher's side judges it. Judged at once, half written, it
                // went on without the Drive file's content version, and the time the copy gave it a moment later made
                // it a changed file to the engine: kept twice (live, 2026-12-05). Never left out of the listing: in the
                // place of a synced file (a save, a restore), the engine took the synced file for removed, and the
                // Drive's went to its trash (IntegrityTests, 2026-12-05).
                if (owner.ChangedJustNow(relative)
                    && await owner.MayBeTheDrivesAsync(relative, entry.Id, entry.Size, entry.LastWriteTimeUtc, cancellationToken).ConfigureAwait(false))
                {
                    if (await owner.SettledAsync(relative, entry.Id, cancellationToken).ConfigureAwait(false) is not { } settled)
                    {
                        // Gone, or another file in its place, meanwhile: the engine hears of that from the watcher.
                        continue;
                    }

                    now = entry.Copy().WithSize(settled.Size).WithLastWriteTimeUtc(settled.LastWriteTimeUtc);
                }

                // A match by name is for a new file only. A move over a different link must carry its
                // own bytes even if the engine already knows the local file ID.
                var (finding, version) = await owner.JudgeAsync(relative, now.Id, now.Size, now.LastWriteTimeUtc, cancellationToken).ConfigureAwait(false);
                yield return finding switch
                {
                    Finding.Same => now.WithContentVersionHint(version),
                    Finding.Moved or Finding.ChangedHere or Finding.Unread => now.WithContentVersionHint(version, forKnown: true),
                    Finding.MoveUnverified => throw new FileSystemClientException<long>(
                        "The moved file could not be verified", FileSystemErrorCode.IntegrityFailure, now.Id),
                    Finding.Unchanged => now.AsContentUnchanged(),

                    Finding.NotTold when owner.VerifyArchive => throw new FileSystemClientException<long>(
                        "The archive comparison could not finish", FileSystemErrorCode.IntegrityFailure, now.Id),

                    // NewHere only means there is no counterpart at this path. Even after Delete checksums
                    // the engine can recognize a move by ID and keep the old bytes. Check these files too.
                    _ when owner.VerifyArchive => await owner.CheckArchiveAsync(relative, now, cancellationToken).ConfigureAwait(false),
                    _ => now,
                };
            }
        }
    }

    private sealed class HereEvents(ILocalEventLogClientFactory inner, LateAdoption owner) : ILocalEventLogClientFactory
    {
        public IRootableEventLogClient<long> Create() => owner.Register(new HereEventLog(inner.Create(), owner));
    }

    private HereEventLog Register(HereEventLog log)
    {
        lock (_lock)
        {
            _logs = [.. _logs, log];
        }

        return log;
    }

    /// <summary>
    /// Whether something here that the engine has not been told of yet may lie in a folder (by its full path; anywhere,
    /// when not given): a batch of changes still on its way through, or a new file kept back to be judged. A folder
    /// removed on the Drive is not taken away here meanwhile: the engine would not see what went with it (review of
    /// 2026-12-05; the watcher's own guard sees only what the watcher itself still holds).
    /// </summary>
    public bool HoldsChangesIn(string? folderPath)
    {
        string? relative = null;
        if (folderPath is { Length: > 0 })
        {
            relative = Path.GetRelativePath(_localRoot, folderPath);
            if (relative == "." || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                relative = null;
            }
        }

        return Volatile.Read(ref _logs).Any(log => log.HoldsChangesIn(relative));
    }

    /// <summary>
    /// Whether anything here that the engine has not been told of yet may lie anywhere in the sync folder (see
    /// <see cref="HoldsChangesIn"/>). Asked by the service holding its own lock, for the folder's status: it takes no lock.
    /// </summary>
    public bool HoldsChangesBack() => Volatile.Read(ref _logs).Any(log => log.HoldsAny);

    /// <summary>
    /// What the watcher says of this computer's side, passed on in order, one batch at a time: a new file is judged before
    /// the engine hears of it, and one that is still being written is kept back until it is whole.
    /// </summary>
    /// <remarks>
    /// Nothing slow is waited for on the way: looking up the Drive's file of a new file's name and comparing the two go on
    /// beside it, the file kept back meanwhile, and what comes of them is taken up at the next batch, or tick. Waited for
    /// in line, one slow lookup (or an encrypted file fetched whole to be compared) held up every change behind it, and
    /// what queued up behind it had no bound (review of 2026-12-05). What still comes faster than it can be passed on is
    /// let go of beyond <see cref="QueuedAtMost"/> batches, and the engine told to read the whole folder again, as when
    /// the kernel drops changes.
    /// </remarks>
    private sealed class HereEventLog : IRootableEventLogClient<long>
    {
        /// <summary>How many batches may wait to be passed on before the rest are let go of for a reading of the whole folder.</summary>
        internal const int QueuedAtMost = 10_000;

        private readonly IRootableEventLogClient<long> _inner;
        private readonly LateAdoption _owner;
        private readonly Channel<EventLogEntriesReceivedEventArgs<long>?> _queue = Channel.CreateUnbounded<EventLogEntriesReceivedEventArgs<long>?>(new UnboundedChannelOptions { SingleReader = true });

        /// <summary>New files kept back: what is known of each, by file ID.</summary>
        private readonly Dictionary<long, Kept> _held = [];

        /// <summary>How many <see cref="_held"/> holds: written with it, under <see cref="_heldLock"/>; read without a lock (<see cref="HoldsAny"/>).</summary>
        private int _heldCount;

        /// <summary>
        /// Places a file was removed or moved away from a moment ago. A new file there is that file saved over (an editor
        /// writes the new content under another name and puts it in the old one's place): passed on as it is, never kept
        /// back. Kept back, the removal went on without it, and the Drive's file went to its trash instead of having a
        /// new version (found by HostileServerTests.E5, 2026-12-05).
        /// </summary>
        private readonly Dictionary<string, long> _recentlyGone = new(StringComparer.Ordinal);
        private readonly Lock _heldLock = new();
        private CancellationTokenSource? _running;
        private Timer? _timer;

        /// <summary>Whether <see cref="_timer"/> is ticking: while anything is kept back. Guarded by <see cref="_heldLock"/>.</summary>
        private bool _ticking;

        private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(1);

        /// <summary>Batches told of by the watcher and not yet passed on (queued, or being passed on).</summary>
        private int _outstanding;

        /// <summary>1 while a tick is queued: ticks are not queued again behind one not yet taken up.</summary>
        private int _tickQueued;

        /// <summary>1 from batches being let go of until the engine has been told to read the whole folder again.</summary>
        private int _overflowed;

        public HereEventLog(IRootableEventLogClient<long> inner, LateAdoption owner)
        {
            _inner = inner;
            _owner = owner;
            _inner.LogEntriesReceived += (_, args) => Queue(args);
        }

        public event EventHandler<EventLogEntriesReceivedEventArgs<long>>? LogEntriesReceived;

        /// <summary>What is known of a new file kept back.</summary>
        private sealed class Kept
        {
            public required EventLogEntry<long> Entry { get; set; }

            /// <summary>When it was first kept back.</summary>
            public long Since { get; init; }

            /// <summary>When it was last told of: written on, or given its time.</summary>
            public long Written { get; set; }

            /// <summary>Whether there is a Drive file of its name in its place it may be: until that is answered.</summary>
            public Task<bool>? Lookup { get; set; }

            /// <summary>The comparison with the Drive's file under way, of the file as it was at <see cref="JudgedAt"/>.</summary>
            public Task<(Finding Finding, long Version)>? Judging { get; set; }

            public long JudgedAt { get; set; }

            /// <summary>Not compared again before this (a comparison could not be made to the end); 0 if none is waited for.</summary>
            public long NotBefore { get; set; }

            /// <summary>
            /// The removal of the synced file this one was put in the place of (moved over it, as a file manager puts a copy
            /// in place), kept back with it: passed on just before it, whatever becomes of it.
            /// </summary>
            public EventLogEntry<long>? Replaced { get; init; }

            /// <summary>The file ID of the synced file this one replaced; 0 if none.</summary>
            public long ReplacedId { get; init; }

            /// <summary>What the engine is told when this is let go of, as <paramref name="entry"/>: the removal it came with first.</summary>
            public IEnumerable<EventLogEntry<long>> With(EventLogEntry<long> entry) => Replaced is { } replaced ? [replaced, entry] : [entry];
        }

        public void Enable(IRootDirectory<long> rootDirectory)
        {
            var running = new CancellationTokenSource();
            _running = running;
            _ = Task.Run(() => PassOnAsync(running.Token));

            // What is kept back is looked at now and then, so that one that never grows is passed on all the same: only
            // while something is kept back (Keep starts it; Settled rests it). Ticking every second for nothing, each
            // sync folder woke the service once a second, all day.
            lock (_heldLock)
            {
                _timer = new Timer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _ticking = false;
                if (_held.Count > 0)
                {
                    _timer.Change(TickEvery, TickEvery);
                    _ticking = true;
                }
            }

            _inner.Enable(rootDirectory);
        }

        public void Disable()
        {
            _inner.Disable();
            lock (_heldLock)
            {
                _timer?.Dispose();
                _timer = null;
                _ticking = false;
            }

            _running?.Cancel();
            _running = null;

            // What was kept back, or not passed on yet, is found again when the folder is next read whole, as at every start.
            while (_queue.Reader.TryRead(out _))
            {
            }

            Volatile.Write(ref _outstanding, 0);
            Volatile.Write(ref _tickQueued, 0);
            Volatile.Write(ref _overflowed, 0);
            lock (_heldLock)
            {
                foreach (var held in _held.Values)
                {
                    _owner.Waiting(held.Entry.Path, kept: false);
                }

                _held.Clear();
                Volatile.Write(ref _heldCount, 0);
            }
        }

        /// <summary>Whether a batch is on its way through, or any file is kept back. Takes no lock.</summary>
        public bool HoldsAny => Volatile.Read(ref _outstanding) > 0 || Volatile.Read(ref _heldCount) > 0;

        /// <summary>Whether a batch is on its way through, or a file kept back is in that folder (relative; anywhere if null).</summary>
        public bool HoldsChangesIn(string? relativeFolder)
        {
            if (Volatile.Read(ref _outstanding) > 0)
            {
                return true;
            }

            lock (_heldLock)
            {
                return relativeFolder is null
                    ? _held.Count > 0
                    : _held.Values.Any(held => held.Entry.Path is { } path && path.StartsWith(relativeFolder + "/", StringComparison.Ordinal));
            }
        }

        /// <summary>A batch from the watcher: queued, counted as on its way through until it is passed on.</summary>
        private void Queue(EventLogEntriesReceivedEventArgs<long> args)
        {
            if (Volatile.Read(ref _outstanding) >= QueuedAtMost)
            {
                // Coming faster than it can be passed on: let go of, and the engine told to read the whole folder again,
                // once, after what is queued. What changed meanwhile is found by that reading.
                if (Interlocked.Exchange(ref _overflowed, 1) == 0)
                {
                    _owner._logger.LogWarning("Changes here came faster than they could be passed on; the folder is read again whole");
                    Interlocked.Increment(ref _outstanding);
                    _queue.Writer.TryWrite(new EventLogEntriesReceivedEventArgs<long>([new EventLogEntry<long>(EventLogChangeType.Skipped)], null)
                    {
                        VolumeId = args.VolumeId,
                        Scope = args.Scope,
                    });
                }

                return;
            }

            Interlocked.Increment(ref _outstanding);
            if (!_queue.Writer.TryWrite(args))
            {
                Done();
            }
        }

        /// <summary>1 while a reading of the whole folder asked for by <see cref="RequestReread"/> waits to be passed on.</summary>
        private int _rereadQueued;

        /// <summary>
        /// Has the engine read the whole folder again, after what is queued: as when the watcher's changes came too fast,
        /// so that a file still to be compared with the Drive is judged anew (see <see cref="Unverified"/>). At most one
        /// waits at a time.
        /// </summary>
        public void RequestReread()
        {
            if (Interlocked.Exchange(ref _rereadQueued, 1) != 0)
            {
                return;
            }

            Interlocked.Increment(ref _outstanding);
            if (!_queue.Writer.TryWrite(new EventLogEntriesReceivedEventArgs<long>([new EventLogEntry<long>(EventLogChangeType.Skipped)], null)))
            {
                Done();
                Volatile.Write(ref _rereadQueued, 0);
            }
        }

        /// <summary>Has what is kept back looked at again soon: at most one such look waits at a time.</summary>
        private void Tick()
        {
            if (Interlocked.Exchange(ref _tickQueued, 1) == 0)
            {
                _queue.Writer.TryWrite(null);
            }
        }

        private void Done()
        {
            if (Interlocked.Decrement(ref _outstanding) < 0)
            {
                // Counted out by Disable meanwhile.
                Volatile.Write(ref _outstanding, 0);
            }
        }

        private async Task PassOnAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var args in _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    try
                    {
                        if (args is null)
                        {
                            Volatile.Write(ref _tickQueued, 0);
                        }

                        var entries = new List<EventLogEntry<long>>();
                        if (args is not null)
                        {
                            var told = args.Entries as IReadOnlyList<EventLogEntry<long>> ?? [.. args.Entries];
                            for (var i = 0; i < told.Count; i++)
                            {
                                var entry = told[i];
                                if (entry.ChangeType == EventLogChangeType.Skipped)
                                {
                                    Volatile.Write(ref _overflowed, 0);
                                    Volatile.Write(ref _rereadQueued, 0);
                                }

                                // A synced file and the file put in its place, told of together, are kept back together.
                                if (i + 1 < told.Count && TakeReplaced(entry, told[i + 1]))
                                {
                                    i++;
                                    continue;
                                }

                                entries.AddRange(Take(entry));
                            }
                        }

                        entries.AddRange(Settled());
                        if (args is null && entries.Count == 0)
                        {
                            continue;
                        }

                        LogEntriesReceived?.Invoke(this, args is not null && entries.SequenceEqual(args.Entries)
                            ? args
                            : new EventLogEntriesReceivedEventArgs<long>(entries, args is null ? null : args.ConsiderEventsProcessed)
                            {
                                VolumeId = args?.VolumeId ?? 0,
                                Scope = args?.Scope ?? string.Empty,
                            });
                    }
                    finally
                    {
                        if (args is not null)
                        {
                            Done();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        /// <summary>
        /// A synced file removed and another file put in its place at once (a copy moved over it: Dolphin writes a copy
        /// beside, then moves it into place). The engine takes the new file for an edit of the synced one, and sent it up
        /// as a new version though it held the same bytes (live, 2026-12-07: a hundred music videos copied in the Dolphin
        /// way while their folder was downloading went up again). Both are kept back, together, until the new file has
        /// been left alone, then it is compared with what the synced file held when last synced: the same, and the engine
        /// is told its content is unchanged. Kept back together, never the new file alone: the removal passed on by itself
        /// sent the Drive's file to its trash (HostileServerTests.E5, 2026-12-05).
        /// </summary>
        /// <returns>Whether the two were kept back.</returns>
        private bool TakeReplaced(EventLogEntry<long> gone, EventLogEntry<long> put)
        {
            if (gone.ChangeType is not (EventLogChangeType.DeletedOrMovedFrom or EventLogChangeType.Deleted)
                || put.ChangeType is not (EventLogChangeType.CreatedOrMovedTo or EventLogChangeType.Created)
                || gone.Attributes.HasFlag(FileAttributes.Directory) || put.Attributes.HasFlag(FileAttributes.Directory)
                || gone.Path is not { Length: > 0 } path || put.Path != path || gone.Id == put.Id || put.Id == 0
                || put.Size is not { } size || _owner._recordOf(gone.Id) is not { } record || record.Size != size)
            {
                return false;
            }

            lock (_heldLock)
            {
                // Something about either kept back already: left to the usual way.
                if (_held.ContainsKey(gone.Id) || _held.ContainsKey(put.Id) || _held.Values.Any(held => held.Entry.Path == path))
                {
                    return false;
                }
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            Keep(put.Id, new Kept { Entry = put, Since = now, Written = now, Replaced = gone, ReplacedId = gone.Id });

            return true;
        }

        /// <summary>What becomes of one entry: passed on as it is, kept back, or let go of with one kept back before it.</summary>
        private List<EventLogEntry<long>> Take(EventLogEntry<long> entry)
        {
            var isFile = !entry.Attributes.HasFlag(FileAttributes.Directory);
            var id = entry.Id;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (entry.ChangeType is EventLogChangeType.DeletedOrMovedFrom or EventLogChangeType.Deleted or EventLogChangeType.Moved)
            {
                // What was there a moment ago: a new file in its place is that one saved over. One kept back in that place
                // goes on now, after this.
                var released = new List<EventLogEntry<long>> { entry };
                lock (_heldLock)
                {
                    foreach (var gone in new[] { entry.ChangeType == EventLogChangeType.Moved ? entry.OldPath : entry.Path })
                    {
                        if (gone is { Length: > 0 })
                        {
                            _recentlyGone[gone] = now;
                            foreach (var (heldId, there) in _held.Where(pair => pair.Value.Entry.Path == gone && pair.Key != id).ToList())
                            {
                                _held.Remove(heldId);
                                Volatile.Write(ref _heldCount, _held.Count);
                                released.AddRange(there.With(there.Entry));
                                _owner.Waiting(there.Entry.Path, kept: false);
                            }
                        }
                    }
                }

                if (Forget(id) is { } kept)
                {
                    // Moved or removed while kept back: the engine hears of the file first, then of this.
                    released.InsertRange(0, kept.With(kept.Entry));
                }

                return released;
            }

            var isNew = entry.ChangeType is EventLogChangeType.CreatedOrMovedTo or EventLogChangeType.Created;
            Kept? held;
            lock (_heldLock)
            {
                held = _held.GetValueOrDefault(id);
            }

            // Kept back with the removal of the file it replaced, and told of as new again: both go on now, then this.
            if (held is { Replaced: not null } && isNew)
            {
                Forget(id);

                return [.. held.With(held.Entry), entry];
            }

            // A new file, or one never seen before first told of as changed: one found in a folder that came in with it
            // (copied in as a tree, made as the folder was), which the watcher reports only as it is written on. Judged as
            // a new file is, or the engine took it in as one of its own (live, 2026-12-05: a copy into a folder the copy
            // made, kept twice).
            // Found the same as the Drive's already, and as it was then: given that version again, at once.
            if (held is null && isFile && entry.Size is { } currentSize
                && _owner.AdoptedVersion(id, currentSize, entry.LastWriteTimeUtc) is var adopted and not 0)
            {
                return [entry with { ContentVersionHint = adopted }];
            }

            if ((held is null || isNew) && isFile && entry.Path is { Length: > 0 } path && entry.Size is { } size
                && (isNew || (entry.ChangeType == EventLogChangeType.Changed && !_owner._seenBefore(id))))
            {
                // Told of as new again while kept back: what it said before is of no more use.
                if (held is not null)
                {
                    Forget(id);
                }

                if (WasRecentlyGone(path, now))
                {
                    return [entry];
                }

                // Kept back until it has been left alone for a moment: a copy writes the content, then gives the file the
                // time it had. Judged at the first, the file went on as the Drive's, and the time set a moment later
                // made it a changed file to the engine, kept twice after all (live, 2026-12-05). Whether there is a Drive
                // file it may be is looked up beside this; most often it is known already.
                var lookup = _owner.MayBeTheDrivesAsync(path, id, size, entry.LastWriteTimeUtc, CancellationToken.None);
                if (lookup.IsCompletedSuccessfully && !lookup.Result)
                {
                    return [entry];
                }

                Keep(id, new Kept { Entry = entry, Since = now, Written = now, Lookup = lookup.IsCompletedSuccessfully ? null : lookup });
                if (!lookup.IsCompleted)
                {
                    _ = lookup.ContinueWith(_ => Tick(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }

                return [];
            }

            // A file synced before, written on: kept back until it has been left alone, then compared with what it held when
            // last synced. A copy of the same file over it is the same content again, and no edit. Kept from its first word
            // on: a copy first empties the file, and the engine, told of that, took it for an edit before it was whole.
            if (held is null && isFile && entry.ChangeType is EventLogChangeType.Changed or EventLogChangeType.ChangedOrMoved
                && entry.Path is { Length: > 0 } && entry.Size is { } written && _owner.MayBeUnchanged(id, written, entry.LastWriteTimeUtc))
            {
                Keep(id, new Kept { Entry = entry, Since = now, Written = now });

                return [];
            }

            if (held is null)
            {
                return [entry];
            }

            if (entry.ChangeType == EventLogChangeType.Changed && isFile && entry.Size is { } grown)
            {
                // Written on, or given its time: kept back as the new file it still is, as it is now. A comparison under
                // way is of what it was, and is not used.
                var before = held.Entry.Path;
                lock (_heldLock)
                {
                    held.Entry = held.Entry with
                    {
                        Name = entry.Name ?? held.Entry.Name,
                        Path = entry.Path ?? held.Entry.Path,
                        ParentId = entry.ParentId,
                        Size = grown,
                        LastWriteTimeUtc = entry.LastWriteTimeUtc,
                    };
                    held.Written = now;
                }

                if (before != held.Entry.Path)
                {
                    _owner.Waiting(before, kept: false);
                }

                _owner.Waiting(held.Entry.Path, kept: true);

                return [];
            }

            // Anything else: the engine hears of the file first, then of this.
            Forget(id);

            return [.. held.With(held.Entry), entry];
        }

        /// <summary>
        /// Those kept back whose turn has come. One is compared with the Drive's file once it has been left alone for
        /// <see cref="SettleFor"/>, beside this, and passed on once that is done: with the Drive's file's content version
        /// where they are the same. One still smaller than the Drive's is kept back on, until it has been left alone for
        /// <see cref="QuietFor"/>. And any is passed on as it is once it has been kept back for <see cref="HoldLimit"/>,
        /// written on still or not: a file written every second never reached that limit before (review of 2026-12-05).
        /// Nothing here waits.
        /// </summary>
        private List<EventLogEntry<long>> Settled()
        {
            var passed = new List<EventLogEntry<long>>();
            var toJudge = new List<(long Id, Kept Held, EventLogEntry<long> Entry, long At)>();
            lock (_heldLock)
            {
                foreach (var (id, held) in _held.ToList())
                {
                    var kept = System.Diagnostics.Stopwatch.GetElapsedTime(held.Since);
                    var quiet = System.Diagnostics.Stopwatch.GetElapsedTime(held.Written);
                    if (kept >= _owner.HoldLimit)
                    {
                        Release(id, held.Entry, passed);
                        continue;
                    }

                    if (held.Lookup is { } lookup)
                    {
                        if (!lookup.IsCompleted)
                        {
                            continue;
                        }

                        if (!lookup.IsCompletedSuccessfully || !lookup.Result)
                        {
                            // No Drive file it may be (or that could not be told): the engine does what it did before.
                            Release(id, held.Entry, passed);
                            continue;
                        }

                        held.Lookup = null;
                    }

                    if (held.Judging is { } judging)
                    {
                        if (!judging.IsCompleted)
                        {
                            continue;
                        }

                        held.Judging = null;
                        if (held.JudgedAt != held.Written)
                        {
                            // Of what it was before it was written on again: judged anew once it is left alone.
                            continue;
                        }

                        var (finding, version) = judging.IsCompletedSuccessfully ? judging.Result : (Finding.None, 0L);

                        // Found the same, but changed since it was compared (the watcher's word of it still to come):
                        // compared again once it is left alone, as it is then.
                        if (finding is Finding.Same or Finding.Moved or Finding.ChangedHere or Finding.Unread && _owner.AsItIs(held.Entry.Path ?? string.Empty, id) is { } after
                            && (after.ChangedJustNow || after.Stat.Size != held.Entry.Size || after.Stat.LastWriteTimeUtc != held.Entry.LastWriteTimeUtc))
                        {
                            held.Written = System.Diagnostics.Stopwatch.GetTimestamp();
                            continue;
                        }

                        if (finding == Finding.Shorter && quiet < QuietFor)
                        {
                            continue;
                        }

                        // Not told: compared again in a while, for as long as one still being written is waited for. Then
                        // it goes on as it is, and the engine does what it did before.
                        if (finding == Finding.MoveUnverified || (finding == Finding.NotTold && quiet < QuietFor))
                        {
                            held.NotBefore = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(TryAgainAfter.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
                            continue;
                        }

                        Release(
                            id,
                            finding switch
                            {
                                Finding.Same => held.Entry with { ContentVersionHint = version },
                                Finding.Moved or Finding.ChangedHere or Finding.Unread => held.Entry with { ContentVersionHint = version, ContentVersionHintForKnown = true },
                                Finding.Unchanged => held.Entry with { ContentUnchanged = true },
                                _ => held.Entry,
                            },
                            passed);
                        continue;
                    }

                    if (quiet >= SettleFor && System.Diagnostics.Stopwatch.GetTimestamp() >= held.NotBefore)
                    {
                        // The watcher's word comes through a queue, which a busy machine keeps waiting: by it, a copy still
                        // writing the file, or about to give it its time, had been quiet since the file was made, and it was
                        // compared with the size it was made with (full lab run of 17 December). What decides is the file's
                        // own change time, which every write and every time given moves; and it is compared as it is.
                        if (_owner.AsItIs(held.Entry.Path ?? string.Empty, id) is { } now)
                        {
                            if (now.ChangedJustNow)
                            {
                                continue;
                            }

                            held.Entry = held.Entry with { Size = now.Stat.Size, LastWriteTimeUtc = now.Stat.LastWriteTimeUtc };
                        }

                        held.NotBefore = 0;
                        held.JudgedAt = held.Written;
                        toJudge.Add((id, held, held.Entry, held.Written));
                    }
                }

                // Nothing kept back: the timer rests until something is (see Keep).
                if (_held.Count == 0 && _ticking)
                {
                    _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _ticking = false;
                }
            }

            foreach (var (_, held, entry, at) in toJudge)
            {
                var judging = _owner.JudgeAsync(entry.Path ?? string.Empty, entry.Id, entry.Size ?? 0, entry.LastWriteTimeUtc, CancellationToken.None, held.ReplacedId);
                lock (_heldLock)
                {
                    if (held.JudgedAt == at)
                    {
                        held.Judging = judging;
                    }
                }

                _ = judging.ContinueWith(_ => Tick(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            return passed;
        }

        /// <summary>Lets go of one kept back, passing <paramref name="entry"/> on. Called holding the lock.</summary>
        private void Release(long id, EventLogEntry<long> entry, List<EventLogEntry<long>> passed)
        {
            var removed = _held.Remove(id, out var held);
            Volatile.Write(ref _heldCount, _held.Count);
            if (removed && held!.Replaced is { } replaced)
            {
                passed.Add(replaced);
            }

            _owner.Waiting(entry.Path, kept: false);
            passed.Add(entry);
        }

        private bool WasRecentlyGone(string path, long now)
        {
            lock (_heldLock)
            {
                foreach (var stale in _recentlyGone.Where(pair => System.Diagnostics.Stopwatch.GetElapsedTime(pair.Value, now) > QuietFor).Select(pair => pair.Key).ToList())
                {
                    _recentlyGone.Remove(stale);
                }

                return _recentlyGone.ContainsKey(path);
            }
        }

        private void Keep(long id, Kept kept)
        {
            lock (_heldLock)
            {
                _held[id] = kept;
                Volatile.Write(ref _heldCount, _held.Count);

                // What is kept back is looked at every second from now, until nothing is.
                if (!_ticking && _timer is not null)
                {
                    _timer.Change(TickEvery, TickEvery);
                    _ticking = true;
                }
            }

            _owner.Waiting(kept.Entry.Path, kept: true);
        }

        private Kept? Forget(long id)
        {
            Kept? was;
            lock (_heldLock)
            {
                was = _held.Remove(id, out var held) ? held : null;
                Volatile.Write(ref _heldCount, _held.Count);
            }

            _owner.Waiting(was?.Entry.Path, kept: false);

            return was;
        }
    }
}
