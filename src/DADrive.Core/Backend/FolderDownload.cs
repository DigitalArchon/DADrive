// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem.Client;

namespace DADrive.Core.Backend;

/// <summary>
/// A folder of the Drive downloaded from the Drive page with everything below it, as one transfer. The folder is read
/// from the Drive to the end first (what there is, and how much), then built on this computer under a name of its own
/// (<see cref="WorkingEnding"/>), and given its real name only when all of it has arrived: a folder under its real
/// name is the whole folder. Nothing that is on this computer is written over, and nothing is removed from it but
/// folders this download made and put nothing into.
/// </summary>
/// <param name="browser">The Drive page's view of the Drive: what is in an encrypted folder comes out of it in plain, or not at all.</param>
/// <param name="fileSlots">How many files of folder downloads are fetched at once, all folder downloads together.</param>
/// <param name="stallLimit">How long the Drive may take to send the next item of a folder before the reading is given up.</param>
/// <param name="downloadStallLimit">How long a file's download may bring nothing before it is given up (and counts as a file that could not be fetched).</param>
/// <param name="records">Where what a download has brought is kept, so that one that did not all arrive can be resumed; none, not resumed.</param>
internal sealed class FolderDownload(IDriveBrowser browser, SemaphoreSlim fileSlots, TimeSpan stallLimit, TimeSpan? downloadStallLimit = null, FolderDownloadRecords? records = null)
{
    private readonly TimeSpan _downloadStallLimit = downloadStallLimit ?? TimeSpan.FromMinutes(5);

    /// <summary>How long a file whose content has all come is given to reach the disk: twelve times the stall limit (an hour).</summary>
    private TimeSpan FinishLimit => _downloadStallLimit * 12;
    private readonly Lock _slotsGate = new();

    /// <summary>Told once a second how far it is, once its files are coming, for its line.</summary>
    internal Action<DADrive.Ipc.FolderProgress>? HowFar { get; set; }

    internal TimeSpan HowFarEvery { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Told after each part read of a file an earlier run brought: for the tests.</summary>
    internal Action? KeptRead { get; init; }

    private int _slotsHeld;
    private bool _letGo;

    /// <summary>
    /// How long the downloads let go of at a stop are given to end before the empty folders are removed: each takes
    /// its temporary file with it as it ends, and Proton's client gives a write half a second after a stop.
    /// </summary>
    internal static readonly TimeSpan LetGoEndWait = TimeSpan.FromSeconds(1);

    /// <summary>How long removing the empty folders is waited for: on a share that no longer answers it never ends.</summary>
    internal static readonly TimeSpan RemoveWait = TimeSpan.FromSeconds(1);

    /// <summary>Each file's download, while it runs: one let go of is waited for briefly before its folder is removed.</summary>
    private readonly List<Task> _downloads = [];

    /// <summary>Nothing arrived, and the folder made for the download could not be removed.</summary>
    private volatile bool _workingLeft;

    /// <summary>
    /// The download was stopped and has not ended (a write stuck on a share that no longer answers never returns): it
    /// is let go of, and the places it holds among the files fetched at once are given back now. They were given back
    /// only when the stuck calls returned, which on a dead mount is never: every later folder download, to anywhere,
    /// then waited at nothing until the service was started again.
    /// </summary>
    public void LetGo()
    {
        int held;
        lock (_slotsGate)
        {
            _letGo = true;
            held = _slotsHeld;
            _slotsHeld = 0;
        }

        if (held > 0)
        {
            fileSlots.Release(held);
        }
    }

    private async Task TakeSlotAsync(CancellationToken cancellationToken)
    {
        await fileSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        var giveBack = false;
        lock (_slotsGate)
        {
            if (_letGo)
            {
                giveBack = true;
            }
            else
            {
                _slotsHeld++;
            }
        }

        if (giveBack)
        {
            fileSlots.Release();

            throw new OperationCanceledException();
        }
    }

    private void GiveSlotBack()
    {
        lock (_slotsGate)
        {
            if (_letGo || _slotsHeld == 0)
            {
                // Given back already, when the download was let go of.
                return;
            }

            _slotsHeld--;
        }

        fileSlots.Release();
    }

    /// <summary>What the folder's name ends with on this computer until all of it has arrived.</summary>
    internal const string WorkingEnding = ".part";

    /// <summary>The most items one download takes: more is a Drive to be synced, not fetched in one go.</summary>
    internal const int MostItems = 500_000;

    /// <summary>The deepest a folder in it may be; what is deeper is left out, and said to be.</summary>
    internal const int Deepest = 100;

    /// <summary>How many files are fetched at once.</summary>
    internal const int FilesAtOnce = 3;

    /// <summary>After this many files in a row that could not be fetched, the rest are not asked for: the Drive is not answering.</summary>
    internal const int GivenUpAfter = 10;

    /// <summary>Up to this many files that could not be fetched are asked for once more at the end.</summary>
    private const int TriedAgainAtMost = 20;

    private const int LongestId = 256;

    private volatile string? _where;
    private int _arrived;

    /// <summary>The folder's own name, from the moment it has it: nothing is under the working name any more, and nothing is left to resume.</summary>
    private volatile string? _named;

    /// <summary>
    /// Whether the folder has its own name: all of it arrived. A run that ends otherwise than well after that (the
    /// disk did not say the folder was written through, or was stopped before it had) left the whole folder, under its
    /// name: not one to resume.
    /// </summary>
    public bool Named => _named is not null;

    /// <summary>The folder has its name and the disk said it was written through: the download ended well.</summary>
    private volatile bool _writtenThrough;

    /// <summary>Files that have their names, whose folders the disk did not say were written through.</summary>
    private int _notWrittenThrough;

    /// <summary>For tests: a disk that stalls as the folder, under its name, is written through.</summary>
    internal Action? BeforeWrittenThrough { get; set; }

    /// <summary>What a download says when all of it is there under its name, and the disk did not say all of it was written through.</summary>
    internal static string NotWrittenThroughText(string name) =>
        $"All of it arrived, and has its name \"{name}\", but the disk did not say that all of it was written through: after a power cut some of it could be missing, or the folder back under its working name.";

    /// <summary>How a download that kept what it brought says that it can go on from there.</summary>
    private const string ResumeNote = ". Resume, or a download of it into the same folder again, goes on from there";

    /// <summary>What to say of a download that was stopped: where what had arrived is, or what was left. Null if nothing was.</summary>
    public string? StoppedNote => _named is { } named ? _writtenThrough ? null : $"All of it had arrived, and has its name \"{named}\"; the disk had not yet said it was written through."
        : _where is not { } where ? null
        : Volatile.Read(ref _arrived) > 0 ? $"What had arrived is in {where}{(CanResume ? ResumeNote : string.Empty)}."
        : _workingLeft ? $"Nothing had arrived, and {LeftBehind(where)}"
        : null;

    /// <summary>The folder made for a download that brought nothing, which could not be removed (its disk may not be answering).</summary>
    private static string LeftBehind(string where) => $"{where}, was left behind: it holds nothing that arrived whole, and can be removed.";

    /// <summary>For tests: called with the download's own folder once it has made it, before the folders in it.</summary>
    internal Action<string>? AfterMakingItsFolder { get; set; }

    /// <summary>
    /// For tests: called once the empty folders of a download that brought nothing have been tried the first time, and
    /// not removed, with the end of the downloads that were still running then.
    /// </summary>
    internal Func<Task, Task>? AfterFirstRemoval { get; set; }

    /// <summary>The name the folder has on this computer while it is being downloaded, and keeps if it does not all arrive.</summary>
    internal static string WorkingName(string name)
    {
        // A name may be 255 bytes: the folder's own gives way, by whole characters.
        var kept = new StringInfo(name);
        for (var length = kept.LengthInTextElements; length > 1 && Encoding.UTF8.GetByteCount(kept.String + WorkingEnding) > NameValidator.MaxNameBytes; length--)
        {
            kept = new StringInfo(kept.SubstringByTextElements(0, length - 1));
        }

        return kept.String + WorkingEnding;
    }

    /// <summary>Whether a download that did not all arrive left what lets it be resumed: its folder, and the record of what is in it.</summary>
    public bool CanResume => _canResume && !_removedLate;

    private volatile bool _canResume;

    /// <summary>The download's own folder, left at first, was removed later, and its record forgotten: nothing is left of it.</summary>
    private volatile bool _removedLate;

    /// <summary>Called when the download's own folder, said to be left behind, was removed after all (see <see cref="AsItIsNow"/>).</summary>
    public Action? RemovedLate { get; set; }

    /// <summary>For tests: called once the empty folders have been tried again, late, or not tried because another download had taken the folder up.</summary>
    internal Action? AfterLateTry { get; set; }

    /// <summary>
    /// The download's line on the list as it is to read now: once its folder, said to be left behind, has been removed
    /// after all, it says nothing is left, and offers no Resume. It said the folder "was left behind… can be removed",
    /// and offered to resume a folder that was gone (review of 10 December).
    /// </summary>
    public TransferInfo AsItIsNow(TransferInfo line)
    {
        if (!_removedLate || _where is not { } where)
        {
            return line;
        }

        var error = line.Error == $"Nothing had arrived, and {LeftBehind(where)}"
            ? null
            : line.Error?.Replace($"Nothing arrived, and {LeftBehind(where)}", "Nothing arrived, and nothing was left on this computer.", StringComparison.Ordinal);

        return line with { Error = error, CanResume = false };
    }

    /// <summary>How many files an earlier run of this download had brought, which were kept: none if it was not resumed.</summary>
    public int Kept => Volatile.Read(ref _kept);

    private int _kept;

    /// <summary>How many files arrived (or were kept from an earlier run).</summary>
    public int Arrived => Volatile.Read(ref _arrived);

    private IReadOnlyList<(string Relative, string Why)> _notFetched = [];

    private IReadOnlyList<(string Relative, string Why)> _foldersNotMade = [];

    /// <summary>
    /// For a download that did not all arrive: every file that did not, with why (the message names only the first),
    /// and, where it was given up, those not asked for after that. A file that was stopped is not among them.
    /// </summary>
    public IReadOnlyList<(string Relative, string Why)> NotFetched => Volatile.Read(ref _notFetched);

    /// <summary>For a download that did not all arrive: every folder that could not be made here, with why.</summary>
    public IReadOnlyList<(string Relative, string Why)> FoldersNotMade => Volatile.Read(ref _foldersNotMade);

    private readonly List<string> _leftFromEarlier = [];

    private readonly List<string> _movedToTrash = [];

    /// <summary>
    /// For a download taken up again that has all arrived: the files an earlier run brought that the plan no longer
    /// has, in a folder of which the plan is not whole (<see cref="Plan.NotWhole"/>). They are not known to be gone,
    /// and were left where they are.
    /// </summary>
    public IReadOnlyList<string> LeftFromEarlier
    {
        get
        {
            lock (_leftFromEarlier)
            {
                return [.. _leftFromEarlier];
            }
        }
    }

    /// <summary>For a download taken up again that has all arrived: the files an earlier run brought that are known to be gone, and went to the Trash.</summary>
    public IReadOnlyList<string> MovedToTrash
    {
        get
        {
            lock (_movedToTrash)
            {
                return [.. _movedToTrash];
            }
        }
    }

    private readonly List<(string Relative, string Why)> _notToBeHad = [];

    /// <summary>The files there was no way to have (see <see cref="NotToBeHadException"/>), with why: the folder is whole without them.</summary>
    public IReadOnlyList<(string Relative, string Why)> NotToBeHad
    {
        get
        {
            lock (_notToBeHad)
            {
                return [.. _notToBeHad];
            }
        }
    }

    public Task RunAsync(string folderId, string name, string localFolder, IProgress<double>? progress, CancellationToken cancellationToken) =>
        RunAsync(folderId, ct => ReadAsync(folderId, ct), name, localFolder, progress, cancellationToken);

    /// <summary>
    /// A folder brought from what <paramref name="read"/> says is in it, rather than from the Drive as it is now: a copy
    /// of a sync folder as it was at a moment, say, whose files are fetched its own way (<see cref="Plan.Fetch"/>).
    /// </summary>
    /// <param name="key">What the record of a run that did not all arrive is kept under, with the folder it was made in: the same key and place, and it is taken up again.</param>
    public async Task RunAsync(string key, Func<CancellationToken, Task<Plan>> read, string name, string localFolder, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(localFolder))
        {
            throw new ServiceException("The folder to download into is not there");
        }

        var target = Path.Combine(localFolder, name);
        var workingName = WorkingName(name);
        var working = Path.Combine(localFolder, workingName);
        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new ServiceException($"There is already something called \"{name}\" in that folder, and DA Drive does not write over it. Download into another folder.");
        }

        // One download at a time into one working folder: a second of the same folder into the same place would take
        // up the first one's record and fetch beside it.
        if (!Claim(working))
        {
            throw new ServiceException($"A download of \"{name}\" into that folder is under way already.");
        }

        FolderDownloadRecord? record = null;
        OwnFolder? own = null;
        try
        {
            // What an earlier run of this download left, when it did not all arrive: taken up again, if the folder of
            // that name is the one it made (by its file ID). Anything else of that name is not this download's.
            if (File.Exists(working) || Directory.Exists(working))
            {
                record = records?.Resume(key, working);
                if (record is null)
                {
                    throw new ServiceException($"There is already something called \"{workingName}\" in that folder: what an earlier download of \"{name}\" left when it did not all arrive (one DA Drive cannot take up again, from before it kept what it brought, or with another account), or something else of that name. Move it away or remove it, then download again.");
                }
            }

            var earlier = record;

            // A reading of whole trees that changes nothing on the Drive: not remembered by the Drive page.
            using var bulk = Encrypted.BulkListing.Begin();

            // The whole of it read first: nothing is made on this computer for a folder that cannot be read to the end.
            var plan = await read(cancellationToken).ConfigureAwait(false);
            ThrowIfNoRoom(plan, localFolder, earlier);

            var made = new List<(string Path, long Id)>();
            record ??= MakeWorkingFolder(key, working, name, made);
            own = OwnFolder.Open(working, record);
            await FillAsync(plan, target, working, own, made, record, earlier, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Downloads stopped as they ended are given a moment to name their files and say so (see FetchAsync), so
            // that the record knows every file there is. One that takes longer is let go of: its file, if it comes,
            // is unknown to the record, and fetched again by a resume.
            await WhenDownloadsEndedAsync().ConfigureAwait(false);
            record?.Dispose();

            // What is still running holds its own file's folder open, and writes there or nowhere.
            own?.Dispose();
            Unclaim(working);
        }
    }

    /// <summary>What a file or folder is said to be when the way to its place in the download's folder is not the download's own.</summary>
    private const string NotThroughText = "On the way to its place in the download's folder is something other than a folder the download made (a link, or another disk mounted there), and DA Drive does not write through it.";

    private const string FolderGoneText = "The folder it goes into is no longer in the download's folder.";

    /// <summary>
    /// The download's own folder, held open for as long as the download runs. Every folder made in it, every file
    /// written to it and every name given in it goes through this handle, down one name at a time and never through a
    /// link, onto another file system or into a folder mounted there: it lands in the folder the download made, or
    /// nowhere, whatever has been put at that folder's path meanwhile.
    /// </summary>
    /// <remarks>
    /// Each file was written by its path, and only the folder's name was checked, at the start and before the last
    /// rename. A working folder moved aside while files were coming, with another made at its path, had the rest of
    /// the download written into the other one: for a copy of an encrypted folder, its files in plain, in a folder
    /// the user did not choose (review of the changes since 1.0.0-beta.3, finding 1). A file's place is now given to
    /// what fetches it as a path through its folder's handle (<see cref="PathIn"/>), which the kernel takes to that
    /// folder itself, wherever it is by now.
    /// </remarks>
    private sealed class OwnFolder : IDisposable
    {
        private const int Step = DADrive.Sync.Linux.Interop.Libc.O_PATH | DADrive.Sync.Linux.Interop.Libc.O_DIRECTORY | DADrive.Sync.Linux.Interop.Libc.O_NOFOLLOW;

        private readonly DADrive.Sync.Linux.FileSystem.SafeFd _root;
        private readonly (ulong Device, ulong Inode) _identity;

        private OwnFolder(DADrive.Sync.Linux.FileSystem.SafeFd root, (ulong Device, ulong Inode) identity)
        {
            _root = root;
            _identity = identity;
        }

        /// <param name="record">The record made for the folder, when there is one: the folder opened must be the one it names (by its file ID and file system).</param>
        public static OwnFolder Open(string working, FolderDownloadRecord? record)
        {
            var moved = new ServiceException($"The working folder \"{Path.GetFileName(working)}\" has moved, changed or cannot be checked. Look for it before trying again.");
            DADrive.Sync.Linux.FileSystem.SafeFd root;
            try
            {
                root = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, working, Step, "open");
            }
            catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
            {
                throw moved;
            }

            try
            {
                if (record is not null
                    && (!DADrive.Sync.Linux.FileSystem.LinuxFs.TryGetId(root.Value, out var id, out _) || id != record.WorkingId
                        || DADrive.Sync.Linux.FileSystem.LinuxFs.GetFileSystemId(root) != record.WorkingFs))
                {
                    throw moved;
                }

                var raw = DADrive.Sync.Linux.FileSystem.LinuxFs.StatRaw(root);
                var own = new OwnFolder(root, (raw.Device, raw.Inode));

                // A path through the handle must lead to the folder itself: where it does not (no /proc), nothing is
                // written, rather than written by a path that may be another folder's by then.
                if (!own.IsAt(PathIn(root, ".")))
                {
                    throw new ServiceException("This computer does not give DA Drive a way to write into a folder it holds open (/proc is not there), so nothing was downloaded.");
                }

                return own;
            }
            catch
            {
                root.Dispose();
                throw;
            }
        }

        /// <summary>A path that leads into a folder held open, wherever that folder is: for what takes a path to write to.</summary>
        public static string PathIn(DADrive.Sync.Linux.FileSystem.SafeFd folder, string name) =>
            string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{folder.Value}/{name}");

        /// <summary>Whether what is at a path is this folder: the path still names it.</summary>
        public bool IsAt(string path)
        {
            try
            {
                using var fd = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path, DADrive.Sync.Linux.Interop.Libc.O_PATH | DADrive.Sync.Linux.Interop.Libc.O_DIRECTORY, "open");
                var raw = DADrive.Sync.Linux.FileSystem.LinuxFs.StatRaw(fd);

                return (raw.Device, raw.Inode) == _identity;
            }
            catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
            {
                return false;
            }
        }

        /// <summary>
        /// A folder of the download, by its path in it ("" for the download's own), opened for the caller to do things
        /// in and to close; null if it, or one on the way to it, is not there.
        /// </summary>
        /// <exception cref="DADrive.Sync.Linux.FileSystem.LinuxIoException">Something other than a folder of the download's is on the way (a link, another file system, a mount), or the download is over.</exception>
        public DADrive.Sync.Linux.FileSystem.SafeFd? Folder(string relative)
        {
            var names = relative.Length == 0 ? [] : relative.Split('/');
            if (names.Any(n => n is "" or "." or ".."))
            {
                throw new DADrive.Sync.Linux.FileSystem.LinuxIoException(DADrive.Sync.Linux.Interop.Libc.EINVAL, "open");
            }

            // Held for the length of the walk: a download let go of may come here after its run has closed the folder,
            // and must not be handed whatever has that descriptor's number by then.
            var held = false;
            try
            {
                try
                {
                    _root.DangerousAddRef(ref held);
                }
                catch (ObjectDisposedException)
                {
                    throw new DADrive.Sync.Linux.FileSystem.LinuxIoException(DADrive.Sync.Linux.Interop.Libc.EBADF, "open");
                }

                var current = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(_root.Value, ".", Step, "open");
                try
                {
                    foreach (var name in names)
                    {
                        DADrive.Sync.Linux.FileSystem.SafeFd next;
                        try
                        {
                            next = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(current.Value, name, Step, "open");
                        }
                        catch (DADrive.Sync.Linux.FileSystem.LinuxIoException ex) when (ex.Errno == DADrive.Sync.Linux.Interop.Libc.ENOENT)
                        {
                            current.Dispose();

                            return null;
                        }

                        current.Dispose();
                        current = next;

                        // By device and mount, not by file ID: a disk that gives no file IDs (a FUSE mount, some
                        // shares) is downloaded to as well, without a record.
                        if (DADrive.Sync.Linux.FileSystem.LinuxFs.StatRaw(current).Device != _identity.Device
                            || DADrive.Sync.Linux.FileSystem.LinuxFs.IsMountRoot(current) == true)
                        {
                            throw new DADrive.Sync.Linux.FileSystem.LinuxIoException(DADrive.Sync.Linux.Interop.Libc.EXDEV, "open");
                        }
                    }

                    return current;
                }
                catch
                {
                    current.Dispose();
                    throw;
                }
            }
            finally
            {
                if (held)
                {
                    _root.DangerousRelease();
                }
            }
        }

        /// <summary>The folder a file of the download goes into, and the file's name in it: as <see cref="Folder"/>.</summary>
        public (DADrive.Sync.Linux.FileSystem.SafeFd? Folder, string Name) PlaceOf(string relative)
        {
            var name = Path.GetFileName(relative);
            if (name is "" or "." or "..")
            {
                throw new DADrive.Sync.Linux.FileSystem.LinuxIoException(DADrive.Sync.Linux.Interop.Libc.EINVAL, "open");
            }

            return (Folder(Path.GetDirectoryName(relative) ?? string.Empty), name);
        }

        public void Dispose() => _root.Dispose();
    }

    private readonly Lock _claimGate = new();

    /// <summary>How many of this download's own hold its working folder: the run, and a late removal of its empty folders. Under <see cref="_claimGate"/>.</summary>
    private int _claims;

    /// <summary>
    /// Takes the working folder for this download, or shares its own hold on it: false if another download has it.
    /// The late removal of the empty folders shares the run's hold, or takes one of its own once the run has let go:
    /// run after it, it took the folder from under a Resume pressed in that instant (review of 10 December).
    /// </summary>
    private bool Claim(string working)
    {
        if (records is null)
        {
            return true;
        }

        lock (_claimGate)
        {
            if (_claims == 0 && !records.Claim(working))
            {
                return false;
            }

            _claims++;

            return true;
        }
    }

    private void Unclaim(string working)
    {
        if (records is null)
        {
            return;
        }

        lock (_claimGate)
        {
            if (--_claims == 0)
            {
                records.Release(working);
            }
        }
    }

    private async Task WhenDownloadsEndedAsync()
    {
        Task[] downloads;
        lock (_downloads)
        {
            downloads = [.. _downloads.Where(d => !d.IsCompleted)];
        }

        if (downloads.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(downloads), Task.Delay(LetGoEndWait)).ConfigureAwait(false);
        }
    }

    private FolderDownloadRecord? MakeWorkingFolder(string key, string working, string name, List<(string Path, long Id)> made)
    {
        var workingName = Path.GetFileName(working);

        // Made here, and only if nothing is there: checked above, but the whole Drive folder was read since, and
        // another download of it into this folder may have claimed the name meanwhile (third review, U23).
        if (!MadeNew(working, out var errno))
        {
            throw errno == DADrive.Sync.Linux.Interop.Libc.EEXIST
                ? new ServiceException($"There is already something called \"{workingName}\" in that folder: what an earlier download of \"{name}\" left when it did not all arrive, another download of it under way, or something else of that name. Move it away or remove it, then download again.")
                : new ServiceException($"The folder \"{workingName}\" could not be made in that folder ({Why(ExceptionOf(errno))})");
        }

        // The folders this download made, by place and file ID: only these are removed again if nothing arrives. One that
        // could not be made (something of its name there already) is not the download's, and neither is one put in the
        // place of one it made: an empty folder of someone else's was removed with the rest (review of 2026-12-05).
        Made(made, working);
        try
        {
            return records?.Begin(key, working);
        }
        catch (IOException)
        {
            // Not resumable then, and downloaded all the same.
            return null;
        }
    }

    private async Task FillAsync(Plan plan, string target, string working, OwnFolder own, List<(string Path, long Id)> made, FolderDownloadRecord? record, FolderDownloadRecord? earlier, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(target);
        var workingName = Path.GetFileName(working);
        AfterMakingItsFolder?.Invoke(working);
        var where = _where = $"\"{workingName}\", in the folder you chose";
        var notMade = new Dictionary<string, string>(StringComparer.Ordinal);
        void CheckWorkingFolder()
        {
            if (!own.IsAt(working))
            {
                _where = null;
                throw new ServiceException($"The working folder \"{workingName}\" has moved, changed or cannot be checked. Look for it before trying again.");
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            // A resume may have spent a long time reading the Drive since opening the record.
            CheckWorkingFolder();

            // A folder that cannot be made here (its path is longer than this computer takes, most often) takes what
            // is in it with it, and nothing else: the rest of the download goes on. Each folder comes after the one it is in.
            // Each is made in the folder it is in, through that folder's handle (see OwnFolder); the one the last was
            // made in stays open for the next, which is most often beside it.
            (string Relative, DADrive.Sync.Linux.FileSystem.SafeFd Fd)? inside = null;
            try
            {
                foreach (var folder in plan.Folders)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var parent = Path.GetDirectoryName(folder) ?? string.Empty;
                    if (parent.Length > 0 && notMade.TryGetValue(parent, out var why))
                    {
                        notMade[folder] = why;

                        continue;
                    }

                    if (inside is not { } open || open.Relative != parent)
                    {
                        inside?.Fd.Dispose();
                        inside = null;
                        try
                        {
                            if (own.Folder(parent) is not { } opened)
                            {
                                notMade[folder] = FolderGoneText;

                                continue;
                            }

                            inside = open = (parent, opened);
                        }
                        catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
                        {
                            notMade[folder] = NotThroughText;

                            continue;
                        }
                    }

                    // Only a folder of its own: on a disk that does not tell names apart by case (a vfat or exFAT stick), "A"
                    // and "a" from the Drive were one folder here, and what was in both went into it (third review, U23).
                    // Resumed, a folder the earlier run made is its own still (and one it did not make, a case twin of one,
                    // is not).
                    var folderName = Path.GetFileName(folder);
                    if (!MadeNew(open.Fd, folderName, Path.Combine(working, folder), out var folderErrno))
                    {
                        if (folderErrno == DADrive.Sync.Linux.Interop.Libc.EEXIST && earlier is not null && earlier.Folders.Contains(folder) && IsFolderHere(open.Fd, folderName))
                        {
                            continue;
                        }

                        notMade[folder] = folderErrno == DADrive.Sync.Linux.Interop.Libc.EEXIST
                            ? "A folder of the same name, but for upper and lower case, is there already: this disk does not tell such names apart."
                            : Why(ExceptionOf(folderErrno));
                    }
                    else
                    {
                        Made(made, open.Fd, folderName, Path.Combine(working, folder));
                        record?.Made(folder);
                    }
                }
            }
            finally
            {
                inside?.Fd.Dispose();
            }

            var failed = await FetchAsync(plan, working, own, notMade, progress, record, earlier, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Resumed: what the earlier run brought that is no longer in the folder on the Drive (removed or renamed
            // there since) goes to the Trash, as it came; a file changed here since is the user's, and stays.
            if (earlier is not null && failed.Files.Count == 0 && !failed.GaveUp)
            {
                await TrashGoneAsync(plan, working, own, earlier, cancellationToken).ConfigureAwait(false);
            }

            if (failed.Files.Count > 0 || failed.GaveUp || plan.LeftOut > 0 || notMade.Count > 0)
            {
                throw new NotAllArrivedException(failed, notMade);
            }

            // All of it is there: its real name, which must still be free.
            if (File.Exists(target) || Directory.Exists(target))
            {
                throw new ServiceException($"All of it arrived, and is in {where}: something called \"{name}\" appeared there meanwhile, and DA Drive does not write over it.");
            }

            // The folder may have been moved and another put in its place while files arrived.
            CheckWorkingFolder();
            try
            {
                Directory.Move(working, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ServiceException($"All of it arrived, and is in {where}, but it could not be given its name \"{name}\" there.");
            }

            // It has its name: nothing is under the working name any more, and nothing is left to resume, whatever
            // the disk says next. Noted only once the folder was written through, a disk that did not confirm it (a
            // folder that cannot be opened to be flushed, a share that stopped answering just then) left a download
            // that said it could be resumed, of a folder that had its name already; the resume then failed on that
            // name (review of the changes since 1.0.0-beta.3, finding 3).
            _named = name;
            _where = null;
            record?.Forget();

            // Written through off this thread and within the limit a file is given: a share that stops answering here
            // is not waited for without end. Not confirmed is said as that, not as a download that failed.
            var through = Task.Run(
                () =>
                {
                    BeforeWrittenThrough?.Invoke();
                    DownloadTemporary.WriteThrough(target);
                },
                CancellationToken.None);
            _ = through.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var confirmed = true;
            try
            {
                await through.WaitAsync(_downloadStallLimit, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
            {
                confirmed = false;
            }

            if (!confirmed || Volatile.Read(ref _notWrittenThrough) > 0)
            {
                throw new ServiceException(NotWrittenThroughText(name));
            }

            _writtenThrough = true;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _foldersNotMade, [.. plan.Folders.Where(notMade.ContainsKey).Select(f => (f, notMade[f]))]);
            if (Named)
            {
                // All of it is there, under its name: nothing to remove, and nothing to resume.
                throw;
            }

            // What arrived stays where it is. A download that brought nothing leaves nothing: the empty folders it made
            // go, once the files' downloads let go of have ended and taken their temporaries with them.
            if (Volatile.Read(ref _arrived) == 0 && earlier is null)
            {
                if (await RemoveEmptyAsync(made, working, record).ConfigureAwait(false))
                {
                    record?.Forget();
                }
            }

            // What it holds is kept, and so is the record of it: downloading the folder again into the same place
            // goes on from there.
            _canResume = _where is not null && record is not null && (earlier is not null || Volatile.Read(ref _arrived) > 0 || _workingLeft);

            if (ex is NotAllArrivedException notAll)
            {
                throw new ServiceException(Incomplete(plan, notAll.Failed, notAll.NotMade, Volatile.Read(ref _arrived), where, _workingLeft, CanResume));
            }

            throw;
        }

        progress?.Report(1);
    }

    /// <summary>Not every file arrived: said once what was left on this computer is known.</summary>
    private sealed class NotAllArrivedException(Failed failed, Dictionary<string, string> notMade) : Exception
    {
        public Failed Failed { get; } = failed;

        public Dictionary<string, string> NotMade { get; } = notMade;
    }

    /// <summary>What is to be fetched: folders (each after the one it is in) and files, by their paths below the folder.</summary>
    internal sealed class Plan
    {
        public List<string> Folders { get; } = [];

        public List<PlannedFile> Files { get; } = [];

        /// <summary>How the files marked <see cref="PlannedFile.AsItWas"/> are fetched: one way for all of them.</summary>
        public Fetcher? Fetch { get; init; }

        /// <summary>Told of a file that was given the oldest version kept, with what is said of it: as it arrives, or kept from an earlier run that gave it.</summary>
        public Action<PlannedFile, string>? UsedOldest { get; init; }

        /// <summary>Items that could not be read (their names are not known here).</summary>
        public int Unreadable { get; set; }

        /// <summary>Items in an encrypted folder that DA Drive did not make for it.</summary>
        public int NotOurs { get; set; }

        /// <summary>Items whose names this computer cannot hold, or that have the name of another item beside them.</summary>
        public int BadNames { get; set; }

        /// <summary>Folders deeper than <see cref="Deepest"/>, or met a second time (a Drive that says a folder is inside itself).</summary>
        public int TooDeep { get; set; }

        public int LeftOut => Unreadable + NotOurs + BadNames + TooDeep;

        /// <summary>
        /// The folders (by their paths below the download's; "" for its own) of which something was left out: what the
        /// Drive lists in them is not all there is in them, and what is missing from the listing is not known to be gone.
        /// </summary>
        public HashSet<string> NotWhole { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether a file of an earlier run that this plan does not have is known to be gone from the Drive: the nearest
        /// folder above it that is in the plan (whatever is between went with it) was listed whole. One the Drive holds
        /// back, or a folder of it held back, is still listed, and taken for nothing (review of 6 December, finding 10).
        /// </summary>
        public bool IsGone(string relative, IReadOnlySet<string> folders)
        {
            var folder = Path.GetDirectoryName(relative) ?? string.Empty;
            while (folder.Length > 0 && !folders.Contains(folder))
            {
                folder = Path.GetDirectoryName(folder) ?? string.Empty;
            }

            return !NotWhole.Contains(folder);
        }

        public long Bytes { get; set; }
    }

    /// <param name="LooksLikeDocument">
    /// Named and sized as a Proton Doc or Sheet is: whether it is one is asked of the Drive when its turn comes (a
    /// document has nothing to fetch, and its placeholder is written).
    /// </param>
    private static void WritePlaceholder(string path)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(PlaceholderBytes);
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    /// <summary>
    /// How a file of a folder brought from elsewhere than the Drive as it is now is fetched: to the local path, which it
    /// gives the file only once complete, telling <c>named</c> the SHA-1 of what it wrote the moment it has. It throws
    /// <see cref="NotToBeHadException"/> for a file there is no way to have (a version the Drive no longer keeps).
    /// </summary>
    internal delegate Task Fetcher(PlannedFile file, string localPath, IProgress<double> progress, CancellationToken cancellationToken, VersionNamed named);

    internal delegate void VersionNamed(string sha1, long size, string revision, string? oldestNote);

    /// <summary>A file of the folder there is no way to have, for the reason given (in words that fit after its name): not tried again, and not a failure.</summary>
    internal sealed class NotToBeHadException(string why) : Exception(why);

    /// <param name="RevisionId">The version fetched, as the Drive names it: what a resumed download tells the file it brought by.</param>
    /// <param name="AsItWas">
    /// Fetched by the plan's own way (<see cref="Plan.Fetch"/>), at the version named: a file of a folder as it was at
    /// a moment. Otherwise as it is on the Drive now. The way is the plan's, one for all its files: each file had two
    /// delegates of its own, which for a folder of half a million files kept a million of them, and what they held,
    /// for as long as the download ran (review of the changes since 1.0.0-beta.3, performance finding 1).
    /// </param>
    /// <param name="OldestIfGone">The user's word for this download: a file whose version is gone may be given the oldest kept.</param>
    /// <param name="LastWriteTimeUtc">For a file fetched as it was: the time it had then, which goes with its content from then.</param>
    internal sealed record PlannedFile(string Id, string Relative, long Size, bool LooksLikeDocument = false, string? RevisionId = null, bool AsItWas = false, bool OldestIfGone = false, DateTime? LastWriteTimeUtc = null)
    {
        /// <summary>
        /// What tells this version of the file from another, for a resumed download: the Drive's name for the version.
        /// A Proton Doc or Sheet whose version the Drive does not name has only its placeholder, which is always the same.
        /// </summary>
        public string? Version => RevisionId ?? (LooksLikeDocument ? "document" : null);

        // Older historical-copy records identified substitutes as exact matches. Verify those by fetching again.
        public bool Accepts(FolderDownloadRecord.Line was) => was.L == Id && Version is { } version
            && (!AsItWas ? was.R == version : was.Requested == version && (was.OldestNote is null || OldestIfGone));
    }

    private sealed record Failed(List<(string Relative, string Why)> Files, bool GaveUp);

    private async Task<Plan> ReadAsync(string folderId, CancellationToken cancellationToken)
    {
        var plan = new Plan();
        var seen = new HashSet<string>(StringComparer.Ordinal) { folderId };
        var folders = new Queue<(string Id, string Relative, int Depth)>();
        folders.Enqueue((folderId, string.Empty, 0));
        var items = 0;
        while (folders.TryDequeue(out var folder))
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in await ListAsync(folder.Id, MostItems - items, cancellationToken).ConfigureAwait(false))
            {
                items++;
                if (item.Held || item.Id.Length is 0 or > LongestId)
                {
                    plan.Unreadable++;
                    plan.NotWhole.Add(folder.Relative);
                }
                else if (item.NotEncrypted || item.ContentNotOurs)
                {
                    plan.NotOurs++;
                    plan.NotWhole.Add(folder.Relative);
                }
                else if (!NameValidator.IsValid(item.Name) || !names.Add(item.Name))
                {
                    // A name with "/" in it, "..", one too long for a disk here, or the same name twice in one folder:
                    // no place on this computer that is this item's and no other's.
                    plan.BadNames++;
                    plan.NotWhole.Add(folder.Relative);
                }
                else if (!item.IsFolder)
                {
                    var size = Math.Max(0, item.Size ?? 0);

                    // A placeholder only for what the Drive itself calls a Proton Doc or Sheet. The name and an empty
                    // or unknown size are not enough: a file of the user's can have both (one with no signed details
                    // has no size known here), and its content would not have been fetched. Asked when its turn comes.
                    var looksLikeDocument = ProtonDocuments.LooksLike(item.Name, item.Size, isFolder: false) is not null;
                    plan.Files.Add(new PlannedFile(item.Id, Path.Combine(folder.Relative, item.Name), size, looksLikeDocument, item.RevisionId));
                    plan.Bytes = Added(plan.Bytes, size);
                }
                else if (folder.Depth >= Deepest || !seen.Add(item.Id))
                {
                    plan.TooDeep++;
                    plan.NotWhole.Add(folder.Relative);
                }
                else
                {
                    var relative = Path.Combine(folder.Relative, item.Name);
                    plan.Folders.Add(relative);
                    folders.Enqueue((item.Id, relative, folder.Depth + 1));
                }
            }
        }

        return plan;
    }

    /// <summary>A folder's items, read to the end; the Drive is given <see cref="stallLimit"/> for each next item.</summary>
    internal async Task<List<DriveItem>> ListAsync(string folderId, int most, CancellationToken cancellationToken)
    {
        var listed = new List<DriveItem>();
        var enumerator = browser.EnumerateAsync(folderId, cancellationToken).GetAsyncEnumerator(cancellationToken);
        Task<bool>? next = null;
        try
        {
            while (true)
            {
                next = enumerator.MoveNextAsync().AsTask();
                bool more;
                try
                {
                    more = await next.WaitAsync(stallLimit, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new ServiceException("The Drive stopped sending the folder's items, so nothing was downloaded. Try again later.");
                }

                if (!more)
                {
                    return listed;
                }

                if (listed.Count >= most)
                {
                    throw new ServiceException($"This folder holds more than {MostItems:N0} items: too many to download in one go. Sync it instead, or download its folders one by one.");
                }

                listed.Add(enumerator.Current);
            }
        }
        finally
        {
            if (next is { IsCompleted: true })
            {
                try
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or NotSupportedException)
                {
                }
            }
            else
            {
                // A read stuck on the network is let go of, not waited for; what it says later is not used.
                _ = next?.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }
    }

    /// <param name="earlier">What an earlier run of this download brought: the files it holds of the same versions need no room again.</param>
    private static void ThrowIfNoRoom(Plan plan, string localFolder, FolderDownloadRecord? earlier)
    {
        long free, whole;
        try
        {
            var drive = new DriveInfo(localFolder);
            (free, whole) = (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Not to be learnt here: each file is held to the room there as it is written.
            return;
        }

        if (whole <= 0)
        {
            // The disk gives no size (a FUSE file system without the call, a desktop mount): nothing to go by.
            return;
        }

        // Resumed: what is there already, of the versions the Drive has now, is not fetched again (when it is as it
        // came): a disk with room for one copy of the folder is enough to resume on.
        var needed = plan.Bytes;
        if (earlier is not null)
        {
            foreach (var file in plan.Files)
            {
                if (earlier.Files.TryGetValue(file.Relative, out var was) && file.Accepts(was))
                {
                    needed -= Math.Min(needed, Math.Max(0, file.Size));
                }
            }
        }

        // The same room each file's download is held to as it is written (a download never fills a disk): passed
        // here and refused there, every file failed one after another.
        if (needed > free - DiskRoom.LeftFree(whole))
        {
            throw new ServiceException(earlier is null
                ? $"This folder is {Size(plan.Bytes)} on the Drive, and the disk you chose has {Size(free)} free, of which a download leaves {Size(DiskRoom.LeftFree(whole))}. Nothing was downloaded."
                : $"What is still to come of this folder is {Size(needed)}, and the disk you chose has {Size(free)} free, of which a download leaves {Size(DiskRoom.LeftFree(whole))}. Nothing more was downloaded.");
        }
    }

    /// <summary>
    /// A sum of sizes that stops at the largest there is: sizes are the server's word, and ones that sum past it ended
    /// the download in "It did not work (OverflowException)", after its folders were made. Too large is refused as that.
    /// </summary>
    private static long Added(long sum, long more) => sum > long.MaxValue - more ? long.MaxValue : sum + more;

    internal static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.#} GB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, bytes >> 10)} KB"),
    };

    /// <summary>Why a file did not arrive, in words that fit after its name.</summary>
    internal const string NoProgressText = "It made no progress for some minutes: nothing came from the Drive, or the folder it was being written to stopped answering.";

    /// <summary>Makes a folder that is not there yet (0777 less the user's umask); false, with the error, if it cannot.</summary>
    /// <summary>Notes a folder this download has just made, by its file ID; one that cannot be looked at is not noted (and stays).</summary>
    private static void Made(List<(string Path, long Id)> made, string path) =>
        Made(made, null, path, path);

    /// <param name="folder">The folder it was made in, held open; none, by its path.</param>
    private static void Made(List<(string Path, long Id)> made, DADrive.Sync.Linux.FileSystem.SafeFd? folder, string name, string path)
    {
        try
        {
            using var fd = DADrive.Sync.Linux.FileSystem.LinuxFs.OpenPath(folder?.Value ?? DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, name);
            made.Add((path, DADrive.Sync.Linux.FileSystem.LinuxFs.Describe(fd).Id));
        }
        catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
        {
        }
    }

    private static bool MadeNew(string path, out int errno) => MadeNew(null, path, path, out errno);

    /// <param name="folder">The folder to make it in, held open; none, by its path.</param>
    /// <param name="path">The path it will have, which must be one this computer takes.</param>
    private static bool MadeNew(DADrive.Sync.Linux.FileSystem.SafeFd? folder, string name, string path, out int errno)
    {
        if (Encoding.UTF8.GetByteCount(path) > 4095)
        {
            errno = 36; // ENAMETOOLONG

            return false;
        }

        errno = DADrive.Sync.Linux.Interop.Libc.MkdirAt(folder?.Value ?? DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, name, 0x1FF) == 0 ? 0 : System.Runtime.InteropServices.Marshal.GetLastPInvokeError();

        return errno == 0;
    }

    /// <summary>A folder that could not be made, as the exception .NET would have given.</summary>
    private static Exception ExceptionOf(int errno) => errno switch
    {
        36 => new PathTooLongException(),
        1 or 13 or 30 => new UnauthorizedAccessException(),
        _ => new IOException($"mkdir: error {errno}"),
    };

    private static string Why(Exception exception) =>
        exception is PathTooLongException ? "Its path is longer than this computer takes." : Failures.Describe(exception, toDrive: false);

    /// <param name="notMade">The folders that could not be made on this computer, each with the reason: what is in them is not asked for.</param>
    /// <param name="record">Where each file that arrives is noted, for a resumed download; none, not noted.</param>
    /// <param name="earlier">What an earlier run of this download brought, when it is resumed: a file of it that is as it came, and of the version the Drive has now, is kept.</param>
    private async Task<Failed> FetchAsync(Plan plan, string working, OwnFolder own, Dictionary<string, string> notMade, IProgress<double>? progress, FolderDownloadRecord? record, FolderDownloadRecord? earlier, CancellationToken cancellationToken)
    {
        var meter = new Meter(plan.Files.Aggregate(0L, (sum, f) => Added(sum, Math.Max(1, f.Size))), progress);
        var failed = new List<(PlannedFile File, string Why)>();
        var noPlace = new List<(PlannedFile File, string Why)>();
        var files = plan.Files;
        if (notMade.Count > 0)
        {
            files = [];
            foreach (var file in plan.Files)
            {
                if (Path.GetDirectoryName(file.Relative) is { Length: > 0 } folder && notMade.TryGetValue(folder, out var why))
                {
                    noPlace.Add((file, why));
                }
                else
                {
                    files.Add(file);
                }
            }
        }

        // Of the bytes, only of what there is a place for: the rest are never fetched, and would be waited for to the end.
        var measure = new FolderMeter(plan.Files.Count, [.. files.Select(f => f.Size)], TimeProvider.System);
        var next = -1;
        var inARow = 0;
        var gaveUp = false;

        async Task<bool> FetchOneAsync(PlannedFile file, bool again)
        {
            var part = meter.For(file);
            await TakeSlotAsync(cancellationToken).ConfigureAwait(false);

            // Given up when nothing comes for a while, not after a fixed time: a large file takes as long as it takes.
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stalled.CancelAfter(_downloadStallLimit);
            var countedByDownload = false;
            var measured = measure.Begin(Path.GetFileName(file.Relative), file.Size);
            try
            {
                try
                {
                    // One the earlier run brought is read here first, which takes a while for a large one and fetches nothing.
                    measured.Start(checking: earlier is not null);
                    var kept = earlier is not null && await KeptAsync(file, working, own, earlier, measured, stalled).ConfigureAwait(false);
                    if (!kept)
                    {
                        measured.Start(checking: false);
                    }

                    if (kept)
                    {
                        // Brought by the earlier run, and as it came: not fetched again.
                        if (earlier!.Files[file.Relative].OldestNote is { } note && file.OldestIfGone)
                        {
                            plan.UsedOldest?.Invoke(file, note);
                        }

                        Interlocked.Increment(ref _kept);
                    }
                    else if (file.LooksLikeDocument && await IsDocumentAsync(file, stalled.Token).ConfigureAwait(false))
                    {
                        // A Proton Doc or Sheet has no content on the Drive: what a sync folder holds for one is
                        // written, the line that says what it is, read-only. It opens nothing from here (see the line).
                        var (folder, local) = PlaceToWrite(own, file);
                        await Closing(folder, Task.Run(() => WritePlaceholder(local), stalled.Token)).WaitAsync(stalled.Token).ConfigureAwait(false);
                        record?.Arrived(file.Relative, file.Id, file.Version, PlaceholderSha1, PlaceholderBytes.Length, file.AsItWas ? file.Version : null);
                    }
                    else
                    {
                        // Not waited for beyond the limit: a write to a share that has gone never returns. The file then
                        // counts as failed and its place is given back; the download checks the same token before it
                        // gives the file its name, so whatever it does later comes to nothing.
                        // Counted and recorded the moment the file has its name, from the download itself: a stop that
                        // came as it ended left the file named and neither counted nor recorded, and the download said
                        // nothing had arrived (seen on the lab machine), and on resuming took the file for a stranger's.
                        void Named(string sha1, long size, string? revision, string? oldestNote)
                        {
                            record?.Arrived(file.Relative, file.Id, revision, sha1, size, file.AsItWas ? file.Version : null, oldestNote);
                            if (oldestNote is not null && file.OldestIfGone)
                            {
                                plan.UsedOldest?.Invoke(file, oldestNote);
                            }

                            Interlocked.Increment(ref _arrived);
                        }

                        var watch = new StallWatch(new Both(part, measured), stalled, _downloadStallLimit, FinishLimit);
                        var (folder, local) = PlaceToWrite(own, file);
                        Task running;
                        try
                        {
                            running = file.AsItWas
                                ? (plan.Fetch ?? throw new InvalidOperationException("A plan with files as they were says how they are fetched"))(file, local, watch, stalled.Token, Named)
                                : browser.DownloadAsync(file.Id, local, watch, stalled.Token, sha1 => Named(sha1, file.Size, file.Version, null));
                        }
                        catch
                        {
                            folder.Dispose();
                            throw;
                        }

                        // Its folder stays open for as long as it runs, however long after it was let go of: closed
                        // sooner, the descriptor's number could be another folder's by the time it writes.
                        _ = Closing(folder, running);
                        _ = running.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        lock (_downloads)
                        {
                            _downloads.RemoveAll(d => d.IsCompleted);
                            _downloads.Add(running);
                        }

                        await running.WaitAsync(stalled.Token).ConfigureAwait(false);
                        countedByDownload = true;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ServiceException(NoProgressText);
                }

                part.Report(1);
                measured.Done();
                if (!countedByDownload)
                {
                    Interlocked.Increment(ref _arrived);
                }

                Volatile.Write(ref inARow, 0);

                return true;
            }
            catch (NamedNotWrittenThroughException)
            {
                // It has its name, and was counted and recorded as it got it: only the disk's word that its folder was
                // written through is missing, which is said once the whole download is there. Taken for a failure, it
                // was asked for again, and failed on its own name.
                part.Report(1);
                measured.Done();
                Interlocked.Increment(ref _notWrittenThrough);
                Volatile.Write(ref inARow, 0);

                return true;
            }
            catch (NotToBeHadException ex)
            {
                // Done with, as far as there is anything to fetch: the Drive answered.
                part.Report(1);
                measured.LeftOut();
                lock (_notToBeHad)
                {
                    _notToBeHad.Add((file.Relative, ex.Message));
                }

                Volatile.Write(ref inARow, 0);

                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                part.Report(0);
                if (!again)
                {
                    lock (failed)
                    {
                        failed.Add((file, Why(ex)));
                    }

                    if (Interlocked.Increment(ref inARow) >= GivenUpAfter)
                    {
                        Volatile.Write(ref gaveUp, true);
                    }
                }

                return false;
            }
            finally
            {
                // Not there, and not left out for good: it may be tried once more.
                measured.Failed();
                GiveSlotBack();
            }
        }

        // Where a file is written: its name in its folder, through that folder's handle (see OwnFolder).
        static (DADrive.Sync.Linux.FileSystem.SafeFd Folder, string Local) PlaceToWrite(OwnFolder own, PlannedFile file)
        {
            try
            {
                var (folder, name) = own.PlaceOf(file.Relative);

                return folder is null ? throw new ServiceException(FolderGoneText) : (folder, OwnFolder.PathIn(folder, name));
            }
            catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
            {
                throw new ServiceException(NotThroughText);
            }
        }

        // Closes a file's folder once what writes into it has ended, whenever that is.
        static Task Closing(DADrive.Sync.Linux.FileSystem.SafeFd folder, Task work)
        {
            _ = work.ContinueWith(static (_, held) => ((IDisposable)held!).Dispose(), folder, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            return work;
        }

        async Task WorkAsync()
        {
            while (!Volatile.Read(ref gaveUp) && Interlocked.Increment(ref next) is var index && index < files.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await FetchOneAsync(files[index], again: false).ConfigureAwait(false);
            }
        }

        Failed FailuresSoFar() => new([.. noPlace.Concat(failed).Select(f => (f.File.Relative, f.Why))], gaveUp);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var saying = FolderUpload.SayEveryAsync(HowFarEvery, () => HowFar?.Invoke(measure.Now()), over.Token);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, FilesAtOnce).Select(_ => Task.Run(WorkAsync, CancellationToken.None))).ConfigureAwait(false);

            // Retry the first failures one by one. Only remove a file once its retry succeeds.
            if (!gaveUp && failed.Count > 0)
            {
                foreach (var (file, _) in failed.Take(TriedAgainAtMost).ToList())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (await FetchOneAsync(file, again: true).ConfigureAwait(false))
                    {
                        failed.RemoveAll(f => ReferenceEquals(f.File, file));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stop interrupts this pass, but completed failures still belong in the report.
            Volatile.Write(ref _notFetched, FailuresSoFar().Files);
            throw;
        }
        finally
        {
            await over.CancelAsync().ConfigureAwait(false);
            await saying.ConfigureAwait(false);
        }

        var result = FailuresSoFar();
        if (gaveUp && next + 1 < files.Count)
        {
            // Workers claim consecutive indices. Once they have all ended, only this suffix was
            // never asked for. Keep it separate from the actual failures used by Incomplete.
            var why = $"Not asked for: the download was given up after {GivenUpAfter} files in a row could not be fetched.";
            Volatile.Write(ref _notFetched, [.. result.Files, .. files.Skip(next + 1).Select(f => (f.Relative, why))]);
        }
        else
        {
            Volatile.Write(ref _notFetched, result.Files);
        }

        return result;
    }

    private static readonly byte[] PlaceholderBytes = Encoding.UTF8.GetBytes(DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.Note);

#pragma warning disable CA5350 // What the record knows a file by, as the Drive does: against corruption, not tampering.
    private static readonly string PlaceholderSha1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(PlaceholderBytes));
#pragma warning restore CA5350

    /// <summary>
    /// Whether a file of a resumed download is there as the earlier run brought it, and of the version the Drive has
    /// now: then it is kept. One the earlier run brought that is not (changed here since, or the Drive has another version)
    /// goes to the Trash, and the file is fetched again; nothing is written over. A file at its place that DA Drive did
    /// not bring is the user's: it stays, and the file is not fetched (review of 6 December, finding 11). Reading it is
    /// held to the file's limit, which each part read puts off: a disk that stops answering fails the file, not the download.
    /// </summary>
    private async Task<bool> KeptAsync(PlannedFile file, string working, OwnFolder own, FolderDownloadRecord earlier, FolderMeter.File measured, CancellationTokenSource stalled)
    {
        var looking = Task.Run(() => IsAsCame(file, working, own, earlier, ReadTo, stalled.Token), CancellationToken.None);
        _ = looking.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        return await looking.WaitAsync(stalled.Token).ConfigureAwait(false);

        void ReadTo(double part)
        {
            measured.Report(part);
            KeptRead?.Invoke();
            try
            {
                stalled.CancelAfter(_downloadStallLimit);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>What a file at the place of one still to come is said to be, when it is not one DA Drive brought.</summary>
    internal const string NotBroughtText = "A file DA Drive did not bring is at its place in the download's folder, and is left as it is: move it out of the way, then resume.";

    private const string NotAFileText = "Something that is not a file is at its place in the download's folder, and DA Drive does not write over it.";

    private bool IsAsCame(PlannedFile file, string working, OwnFolder own, FolderDownloadRecord earlier, Action<double> readTo, CancellationToken cancellationToken)
    {
        DADrive.Sync.Linux.FileSystem.SafeFd? folder;
        string name;
        try
        {
            (folder, name) = own.PlaceOf(file.Relative);
        }
        catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
        {
            throw new ServiceException(NotThroughText);
        }

        if (folder is null)
        {
            return false;
        }

        using (folder)
        {
            DADrive.Sync.Linux.FileSystem.SafeFd fd;
            try
            {
                // Never a link's target, and never left waiting at a pipe.
                fd = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(
                    folder.Value, name, DADrive.Sync.Linux.Interop.Libc.O_RDONLY | DADrive.Sync.Linux.Interop.Libc.O_NOFOLLOW | DADrive.Sync.Linux.Interop.Libc.O_NONBLOCK, "open");
            }
            catch (DADrive.Sync.Linux.FileSystem.LinuxIoException ex) when (ex.Errno == DADrive.Sync.Linux.Interop.Libc.ENOENT)
            {
                return false;
            }
            catch (DADrive.Sync.Linux.FileSystem.LinuxIoException ex) when (ex.Errno is DADrive.Sync.Linux.Interop.Libc.ELOOP or DADrive.Sync.Linux.Interop.Libc.EISDIR)
            {
                throw new ServiceException(NotAFileText);
            }

            DADrive.Sync.Linux.FileSystem.NodeStat stat;
            using (fd)
            {
                stat = DADrive.Sync.Linux.FileSystem.LinuxFs.Describe(fd);
                if (stat.Kind != DADrive.Sync.Linux.FileSystem.NodeKind.File)
                {
                    throw new ServiceException(NotAFileText);
                }

                if (!earlier.Files.TryGetValue(file.Relative, out var was))
                {
                    // Not known to be DA Drive's: put there by the user, or brought by a run whose line of it was lost.
                    // Either way it is not this download's to move.
                    throw new ServiceException(NotBroughtText);
                }

                if (file.Accepts(was) && was.N == stat.Size
                    && Sha1Of(fd, stat.Size, readTo, cancellationToken) == was.S)
                {
                    return true;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                records!.Trash.MoveToTrash(folder, name, Path.Combine(working, file.Relative), stat.Device, expectedId: stat.Id);
            }
            catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
            {
                throw new ServiceException("What is at its place in the download's folder is not as it came, and could not be moved to the Trash to make room for it.");
            }

            return false;
        }
    }

    /// <summary>The SHA-1 of an open file's content (lowercase hex), read in parts, after each of which it is said how much of it that is (0 to 1).</summary>
    private static string Sha1Of(DADrive.Sync.Linux.FileSystem.SafeFd fd, long size, Action<double> readTo, CancellationToken cancellationToken)
    {
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(fd.DangerousGetHandle(), ownsHandle: false);
#pragma warning disable CA5350 // What the record knows a file by, as the Drive does: against corruption, not tampering.
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
#pragma warning restore CA5350
        var buffer = new byte[1 << 20];
        for (long at = 0; ;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = RandomAccess.Read(handle, buffer, at);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            at += read;
            readTo(size > 0 ? (double)at / size : 1);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// What an earlier run of a resumed download brought that the folder on the Drive no longer has at that place
    /// (removed or renamed there since) goes to the Trash, if it is as it came: the folder is to be the Drive's as it is
    /// now. Only where the Drive's listing is whole: what it holds back is not gone. One changed here since is the user's,
    /// and stays; so does anything DA Drive did not bring.
    /// </summary>
    private async Task TrashGoneAsync(Plan plan, string working, OwnFolder own, FolderDownloadRecord earlier, CancellationToken cancellationToken)
    {
        var planned = plan.Files.Select(f => f.Relative).ToHashSet(StringComparer.Ordinal);
        var folders = plan.Folders.ToHashSet(StringComparer.Ordinal);
        foreach (var (relative, was) in earlier.Files)
        {
            if (planned.Contains(relative))
            {
                continue;
            }

            if (!plan.IsGone(relative, folders))
            {
                // Not known to be gone: left where it is, and said to have been.
                lock (_leftFromEarlier)
                {
                    _leftFromEarlier.Add(relative);
                }

                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_downloadStallLimit);
            var trashing = Task.Run(() => TrashIfAsCame(working, own, relative, was, _ => limit.CancelAfter(_downloadStallLimit), limit.Token), CancellationToken.None);
            _ = trashing.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            try
            {
                if (await trashing.WaitAsync(limit.Token).ConfigureAwait(false))
                {
                    lock (_movedToTrash)
                    {
                        _movedToTrash.Add(relative);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Left where it is: the folder holds a file more than the Drive's, which is no loss.
            }
        }
    }

    /// <returns>Whether it went to the Trash.</returns>
    private bool TrashIfAsCame(string working, OwnFolder own, string relative, FolderDownloadRecord.Line was, Action<double> readTo, CancellationToken cancellationToken)
    {
        DADrive.Sync.Linux.FileSystem.SafeFd? folder;
        string name;
        try
        {
            (folder, name) = own.PlaceOf(relative);
        }
        catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
        {
            // Not the download's folder, or not reached through its own folders: left where it is.
            return false;
        }

        if (folder is null)
        {
            return false;
        }

        using (folder)
        {
            DADrive.Sync.Linux.FileSystem.SafeFd fd;
            try
            {
                fd = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(
                    folder.Value, name, DADrive.Sync.Linux.Interop.Libc.O_RDONLY | DADrive.Sync.Linux.Interop.Libc.O_NOFOLLOW | DADrive.Sync.Linux.Interop.Libc.O_NONBLOCK, "open");
            }
            catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
            {
                return false;
            }

            DADrive.Sync.Linux.FileSystem.NodeStat stat;
            using (fd)
            {
                stat = DADrive.Sync.Linux.FileSystem.LinuxFs.Describe(fd);
                if (stat.Kind != DADrive.Sync.Linux.FileSystem.NodeKind.File || stat.Size != was.N || Sha1Of(fd, stat.Size, readTo, cancellationToken) != was.S)
                {
                    return false;
                }
            }

            records!.Trash.MoveToTrash(folder, name, Path.Combine(working, relative), stat.Device, expectedId: stat.Id);

            return true;
        }
    }

    /// <summary>Whether a folder (not a link to one) has a name in a folder held open.</summary>
    private static bool IsFolderHere(DADrive.Sync.Linux.FileSystem.SafeFd folder, string name) =>
        DADrive.Sync.Linux.FileSystem.LinuxFs.TryDescribeAt(folder.Value, name, out var stat) && stat.Kind == DADrive.Sync.Linux.FileSystem.NodeKind.Directory;

    /// <summary>The most files one download asks the Drive about, whether each is a Proton Doc or Sheet.</summary>
    internal const int MostDocumentQuestions = 1000;

    private int _documentQuestions;

    /// <summary>
    /// Whether a file that looks like a Proton Doc or Sheet is one, by the Drive's word: within the file's own limit
    /// (the question had none, and one answer that stalled left the download at nought until Stop). A question that
    /// fails fails the file: taken for "no", a real document came down as an empty, writable file, and the download
    /// said Done. A server can have many such questions asked; past <see cref="MostDocumentQuestions"/> none is.
    /// </summary>
    private async Task<bool> IsDocumentAsync(PlannedFile file, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _documentQuestions) > MostDocumentQuestions)
        {
            throw new ServiceException("This folder holds more items that look like Proton Docs or Sheets than DA Drive asks the Drive about in one download.");
        }

        try
        {
            return await browser.DocumentKindAsync(file.Id, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ServiceException("The Drive could not be asked whether it is a Proton Doc or Sheet.");
        }
    }

    /// <summary>Why the folder keeps its working name: what is missing from it, in words for the user.</summary>
    private static string Incomplete(Plan plan, Failed failed, Dictionary<string, string> notMade, int arrived, string where, bool workingLeft, bool resumable)
    {
        var said = new List<string>();
        if (notMade.Count > 0)
        {
            // The first that could not be made: the ones inside it follow from it.
            var first = plan.Folders.First(notMade.ContainsKey);
            said.Add($"{Counted(notMade.Count, "folder")} in it could not be made on this computer, and what is in {(notMade.Count == 1 ? "it" : "them")} was left out{(notMade.Count == 1 ? string.Empty : "; the first")}: \"{first}\" ({notMade[first].TrimEnd('.')}).");
        }

        if (failed.GaveUp)
        {
            said.Add($"The download was given up after {GivenUpAfter} files in a row could not be fetched (the last: {failed.Files[^1].Why.TrimEnd('.')}). {Counted(arrived, "file")} of {plan.Files.Count:N0} arrived.");
        }
        else if (failed.Files.Count > 0)
        {
            var (relative, why) = failed.Files[0];
            said.Add($"{Counted(failed.Files.Count, "file")} of {plan.Files.Count:N0} could not be downloaded{(failed.Files.Count == 1 ? string.Empty : "; the first")}: \"{relative}\" ({why.TrimEnd('.')}).");
        }

        if (plan.Unreadable > 0)
        {
            said.Add($"{Counted(plan.Unreadable, "item")} in it cannot be read here and {WasOrWere(plan.Unreadable)} left out: held, or in an encrypted folder that this computer does not have the code for.");
        }

        if (plan.NotOurs > 0)
        {
            said.Add($"{Counted(plan.NotOurs, "item")} in it {WasOrWere(plan.NotOurs)} not made by DA Drive for its encrypted folder and {WasOrWere(plan.NotOurs)} left out: the Drive page marks them, and downloads each by itself.");
        }

        if (plan.BadNames > 0)
        {
            said.Add($"{Counted(plan.BadNames, "item")} in it {(plan.BadNames == 1 ? "has" : "have")} a name that cannot be used on this computer, or the name of another item beside it, and {WasOrWere(plan.BadNames)} left out.");
        }

        if (plan.TooDeep > 0)
        {
            said.Add($"{Counted(plan.TooDeep, "folder")} in it {(plan.TooDeep == 1 ? "lies" : "lie")} more than {Deepest} folders deep, or inside {(plan.TooDeep == 1 ? "itself" : "themselves")}, and {WasOrWere(plan.TooDeep)} left out.");
        }

        said.Add(arrived > 0 ? $"What did arrive is in {where}: it keeps that name because it is not the whole folder{(resumable ? ResumeNote : string.Empty)}."
            : workingLeft ? $"Nothing arrived, and {LeftBehind(where)}"
            : "Nothing arrived, and nothing was left on this computer.");

        return string.Join(' ', said);
    }

    private static string Counted(int count, string what) => count == 1 ? $"1 {what}" : $"{count:N0} {what}s";

    private static string WasOrWere(int count) => count == 1 ? "was" : "were";

    /// <summary>
    /// Removes the folders this download made, once the files' downloads let go of have ended (briefly waited for);
    /// whether the download's own folder is gone, which it also notes. Never on the caller's thread, which may be the
    /// one that pressed Stop, and never waited for long: on a share that no longer answers neither the downloads nor
    /// the removing ends.
    /// </summary>
    /// <param name="record">The record of what the download brought: forgotten if the folder goes later, as it is when it goes at once.</param>
    private async Task<bool> RemoveEmptyAsync(List<(string Path, long Id)> made, string working, FolderDownloadRecord? record)
    {
        Task[] downloads;
        lock (_downloads)
        {
            downloads = [.. _downloads.Where(d => !d.IsCompleted)];
        }

        var ended = Task.WhenAll(downloads);
        if (downloads.Length > 0)
        {
            await Task.WhenAny(ended, Task.Delay(LetGoEndWait)).ConfigureAwait(false);
        }

        var removing = Task.Run(() => RemoveEmpty(made, working), CancellationToken.None);
        _ = removing.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        await Task.WhenAny(removing, Task.Delay(RemoveWait)).ConfigureAwait(false);
        var gone = removing.IsCompletedSuccessfully && removing.Result;

        // Noted here, before a later removal can take it back: noted after, by the caller, it could stand over that.
        _workingLeft = !gone;
        if (!gone && AfterFirstRemoval is { } after)
        {
            await after(ended).ConfigureAwait(false);
        }

        // Downloads that took longer to end (a disk that is slow just now) still had their temporaries in the folders,
        // or the removing itself took longer: the folders are tried again once both have ended, not left for good. That
        // holds when they ended an instant after the first try, before this line: the try comes at once then. Asked
        // only when something was still running: with nothing running, what stopped the first try is still there. One
        // stuck for good (a share that has gone) never ends, and holds nothing: the folders then stay, as said. The try
        // holds the working folder while it runs, and is not made if another download (a Resume) has taken it up since.
        if (!gone && (downloads.Length > 0 || !removing.IsCompleted))
        {
            _ = Task.WhenAll(ended, removing).ContinueWith(
                _ =>
                {
                    if (!Claim(working))
                    {
                        AfterLateTry?.Invoke();

                        return;
                    }

                    try
                    {
                        if (RemoveEmpty(made, working))
                        {
                            _workingLeft = false;
                            record?.Forget();
                            _removedLate = true;
                            RemovedLate?.Invoke();
                        }
                    }
                    finally
                    {
                        Unclaim(working);
                    }

                    AfterLateTry?.Invoke();
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }

        return gone;
    }

    /// <summary>
    /// Removes the folders this download made, if nothing was put into them: each only if it is empty, and still the folder
    /// it made (by its file ID). Whether its own folder is gone.
    /// </summary>
    private static bool RemoveEmpty(List<(string Path, long Id)> made, string working)
    {
        // Each folder was made after the one it is in: backwards, the inner ones go first.
        for (var i = made.Count - 1; i >= 0; i--)
        {
            try
            {
                using (var fd = DADrive.Sync.Linux.FileSystem.LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, made[i].Path))
                {
                    if (DADrive.Sync.Linux.FileSystem.LinuxFs.Describe(fd) is not { Kind: DADrive.Sync.Linux.FileSystem.NodeKind.Directory } now || now.Id != made[i].Id)
                    {
                        // Another in its place since: not this download's.
                        continue;
                    }
                }

                Directory.Delete(made[i].Path, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DADrive.Sync.Linux.FileSystem.LinuxIoException)
            {
                // Gone already, or something is in it after all, or it cannot be removed: left as it is.
            }
        }

        return !Directory.Exists(working);
    }

    /// <summary>Passes a file's progress on, and puts off the limit each time some comes.</summary>
    private sealed class StallWatch(IProgress<double> inner, CancellationTokenSource limit, TimeSpan stallLimit, TimeSpan finishLimit) : IProgress<double>
    {
        private bool _allCame;

        public void Report(double value)
        {
            try
            {
                // Once all of the content has come, what is left is the disk's part, which gets longer: a large file
                // takes minutes to reach a slow disk with nothing to show meanwhile.
                _allCame |= value >= 1;
                limit.CancelAfter(_allCame ? finishLimit : stallLimit);
            }
            catch (ObjectDisposedException)
            {
                // Over already.
            }

            inner.Report(value);
        }
    }

    /// <summary>A file's progress, for the whole's bar and for what its line says.</summary>
    private sealed class Both(IProgress<double> part, FolderMeter.File measured) : IProgress<double>
    {
        public void Report(double value)
        {
            measured.Report(value);
            part.Report(value);
        }
    }

    /// <summary>How far the whole download is, from how far each file is; a file counts by its size (an empty one as one byte).</summary>
    private sealed class Meter(long total, IProgress<double>? progress)
    {
        private readonly Lock _gate = new();
        private double _done;

        public IProgress<double> For(PlannedFile file) => new Part(this, Math.Max(1, file.Size));

        private void Add(double weight)
        {
            double done;
            lock (_gate)
            {
                done = _done += weight;
            }

            // Never "all of it" from here: that is said when the folder has its name.
            progress?.Report(total <= 0 ? 0 : Math.Clamp(done / total, 0, 0.999));
        }

        private sealed class Part(Meter meter, long weight) : IProgress<double>
        {
            private readonly Lock _gate = new();
            private double _last;

            public void Report(double value)
            {
                double change;
                lock (_gate)
                {
                    change = (Math.Clamp(value, 0, 1) - _last) * weight;
                    _last = Math.Clamp(value, 0, 1);
                }

                if (change != 0)
                {
                    meter.Add(change);
                }
            }
        }
    }
}
