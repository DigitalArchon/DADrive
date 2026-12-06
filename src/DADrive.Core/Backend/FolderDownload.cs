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
internal sealed class FolderDownload(IDriveBrowser browser, SemaphoreSlim fileSlots, TimeSpan stallLimit, TimeSpan? downloadStallLimit = null)
{
    private readonly TimeSpan _downloadStallLimit = downloadStallLimit ?? TimeSpan.FromMinutes(5);

    /// <summary>How long a file whose content has all come is given to reach the disk: twelve times the stall limit (an hour).</summary>
    private TimeSpan FinishLimit => _downloadStallLimit * 12;
    private readonly Lock _slotsGate = new();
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

    /// <summary>What to say of a download that was stopped: where what had arrived is, or what was left. Null if nothing was.</summary>
    public string? StoppedNote => _where is not { } where ? null
        : Volatile.Read(ref _arrived) > 0 ? $"What had arrived is in {where}."
        : _workingLeft ? $"Nothing had arrived, and {LeftBehind(where)}"
        : null;

    /// <summary>The folder made for a download that brought nothing, which could not be removed (its disk may not be answering).</summary>
    private static string LeftBehind(string where) => $"{where}, was left behind: it holds nothing that arrived whole, and can be removed.";

    /// <summary>For tests: called with the download's own folder once it has made it, before the folders in it.</summary>
    internal Action<string>? AfterMakingItsFolder { get; set; }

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

    public async Task RunAsync(string folderId, string name, string localFolder, IProgress<double>? progress, CancellationToken cancellationToken)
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

        if (File.Exists(working) || Directory.Exists(working))
        {
            throw new ServiceException($"There is already something called \"{workingName}\" in that folder: what an earlier download of \"{name}\" left when it did not all arrive, or something else of that name. Move it away or remove it, then download again.");
        }

        // A reading of whole trees that changes nothing on the Drive: not remembered by the Drive page.
        using var bulk = Encrypted.BulkListing.Begin();

        // The whole of it read first: nothing is made on this computer for a folder that cannot be read to the end.
        var plan = await ReadAsync(folderId, cancellationToken).ConfigureAwait(false);
        ThrowIfNoRoom(plan, localFolder);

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
        var made = new List<(string Path, long Id)>();
        Made(made, working);
        AfterMakingItsFolder?.Invoke(working);
        var where = _where = $"\"{workingName}\", in the folder you chose";
        try
        {
            // A folder that cannot be made here (its path is longer than this computer takes, most often) takes what
            // is in it with it, and nothing else: the rest of the download goes on. Each folder comes after the one it is in.
            var notMade = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var folder in plan.Folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Path.GetDirectoryName(folder) is { Length: > 0 } parent && notMade.TryGetValue(parent, out var why))
                {
                    notMade[folder] = why;

                    continue;
                }

                // Only a folder of its own: on a disk that does not tell names apart by case (a vfat or exFAT stick), "A"
                // and "a" from the Drive were one folder here, and what was in both went into it (third review, U23).
                if (!MadeNew(Path.Combine(working, folder), out var folderErrno))
                {
                    notMade[folder] = folderErrno == DADrive.Sync.Linux.Interop.Libc.EEXIST
                        ? "A folder of the same name, but for upper and lower case, is there already: this disk does not tell such names apart."
                        : Why(ExceptionOf(folderErrno));
                }
                else
                {
                    Made(made, Path.Combine(working, folder));
                }
            }

            var failed = await FetchAsync(plan, working, notMade, progress, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (failed.Files.Count > 0 || failed.GaveUp || plan.LeftOut > 0 || notMade.Count > 0)
            {
                throw new NotAllArrivedException(failed, notMade);
            }

            // All of it is there: its real name, which must still be free.
            if (File.Exists(target) || Directory.Exists(target))
            {
                throw new ServiceException($"All of it arrived, and is in {where}: something called \"{name}\" appeared there meanwhile, and DA Drive does not write over it.");
            }

            try
            {
                Directory.Move(working, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ServiceException($"All of it arrived, and is in {where}, but it could not be given its name \"{name}\" there.");
            }

            try
            {
                DownloadTemporary.WriteThrough(target);
            }
            catch (IOException)
            {
                throw new ServiceException($"All of it arrived, and has its name \"{name}\", but the disk did not say it was written through: after a power cut it could be back under its working name.");
            }

            _where = null;
        }
        catch (Exception ex)
        {
            // What arrived stays where it is. A download that brought nothing leaves nothing: the empty folders it made
            // go, once the files' downloads let go of have ended and taken their temporaries with them.
            if (Volatile.Read(ref _arrived) == 0)
            {
                _workingLeft = !await RemoveEmptyAsync(made, working).ConfigureAwait(false);
            }

            if (ex is NotAllArrivedException notAll)
            {
                throw new ServiceException(Incomplete(plan, notAll.Failed, notAll.NotMade, Volatile.Read(ref _arrived), where, _workingLeft));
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
    private sealed class Plan
    {
        public List<string> Folders { get; } = [];

        public List<PlannedFile> Files { get; } = [];

        /// <summary>Items that could not be read (their names are not known here).</summary>
        public int Unreadable { get; set; }

        /// <summary>Items in an encrypted folder that DA Drive did not make for it.</summary>
        public int NotOurs { get; set; }

        /// <summary>Items whose names this computer cannot hold, or that have the name of another item beside them.</summary>
        public int BadNames { get; set; }

        /// <summary>Folders deeper than <see cref="Deepest"/>, or met a second time (a Drive that says a folder is inside itself).</summary>
        public int TooDeep { get; set; }

        public int LeftOut => Unreadable + NotOurs + BadNames + TooDeep;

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
            file.Write(System.Text.Encoding.UTF8.GetBytes(DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.Note));
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    private sealed record PlannedFile(string Id, string Relative, long Size, bool LooksLikeDocument = false);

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
                }
                else if (item.NotEncrypted || item.ContentNotOurs)
                {
                    plan.NotOurs++;
                }
                else if (!NameValidator.IsValid(item.Name) || !names.Add(item.Name))
                {
                    // A name with "/" in it, "..", one too long for a disk here, or the same name twice in one folder:
                    // no place on this computer that is this item's and no other's.
                    plan.BadNames++;
                }
                else if (!item.IsFolder)
                {
                    var size = Math.Max(0, item.Size ?? 0);

                    // A placeholder only for what the Drive itself calls a Proton Doc or Sheet. The name and an empty
                    // or unknown size are not enough: a file of the user's can have both (one with no signed details
                    // has no size known here), and its content would not have been fetched. Asked when its turn comes.
                    var looksLikeDocument = ProtonDocuments.LooksLike(item.Name, item.Size, isFolder: false) is not null;
                    plan.Files.Add(new PlannedFile(item.Id, Path.Combine(folder.Relative, item.Name), size, looksLikeDocument));
                    plan.Bytes = Added(plan.Bytes, size);
                }
                else if (folder.Depth >= Deepest || !seen.Add(item.Id))
                {
                    plan.TooDeep++;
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
    private async Task<List<DriveItem>> ListAsync(string folderId, int most, CancellationToken cancellationToken)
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

    private static void ThrowIfNoRoom(Plan plan, string localFolder)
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

        // The same room each file's download is held to as it is written (a download never fills a disk): passed
        // here and refused there, every file failed one after another.
        if (plan.Bytes > free - DiskRoom.LeftFree(whole))
        {
            throw new ServiceException($"This folder is {Size(plan.Bytes)} on the Drive, and the disk you chose has {Size(free)} free, of which a download leaves {Size(DiskRoom.LeftFree(whole))}. Nothing was downloaded.");
        }
    }

    /// <summary>
    /// A sum of sizes that stops at the largest there is: sizes are the server's word, and ones that sum past it ended
    /// the download in "It did not work (OverflowException)", after its folders were made. Too large is refused as that.
    /// </summary>
    private static long Added(long sum, long more) => sum > long.MaxValue - more ? long.MaxValue : sum + more;

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.#} GB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, bytes >> 10)} KB"),
    };

    /// <summary>Why a file did not arrive, in words that fit after its name.</summary>
    internal const string NoProgressText = "It made no progress for some minutes: nothing came from the Drive, or the folder it was being written to stopped answering.";

    /// <summary>Makes a folder that is not there yet (0777 less the user's umask); false, with the error, if it cannot.</summary>
    /// <summary>Notes a folder this download has just made, by its file ID; one that cannot be looked at is not noted (and stays).</summary>
    private static void Made(List<(string Path, long Id)> made, string path)
    {
        try
        {
            using var fd = DADrive.Sync.Linux.FileSystem.LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path);
            made.Add((path, DADrive.Sync.Linux.FileSystem.LinuxFs.Describe(fd).Id));
        }
        catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
        {
        }
    }

    private static bool MadeNew(string path, out int errno)
    {
        if (Encoding.UTF8.GetByteCount(path) > 4095)
        {
            errno = 36; // ENAMETOOLONG

            return false;
        }

        errno = DADrive.Sync.Linux.Interop.Libc.MkdirAt(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path, 0x1FF) == 0 ? 0 : System.Runtime.InteropServices.Marshal.GetLastPInvokeError();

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
    private async Task<Failed> FetchAsync(Plan plan, string working, Dictionary<string, string> notMade, IProgress<double>? progress, CancellationToken cancellationToken)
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
            try
            {
                try
                {
                    if (file.LooksLikeDocument && await IsDocumentAsync(file, stalled.Token).ConfigureAwait(false))
                    {
                        // A Proton Doc or Sheet has no content on the Drive: what a sync folder holds for one is
                        // written, the line that says what it is, read-only. It opens nothing from here (see the line).
                        await Task.Run(() => WritePlaceholder(Path.Combine(working, file.Relative)), stalled.Token).WaitAsync(stalled.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // Not waited for beyond the limit: a write to a share that has gone never returns. The file then
                        // counts as failed and its place is given back; the download checks the same token before it
                        // gives the file its name, so whatever it does later comes to nothing.
                        var running = browser.DownloadAsync(file.Id, Path.Combine(working, file.Relative), new StallWatch(part, stalled, _downloadStallLimit, FinishLimit), stalled.Token);
                        _ = running.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        lock (_downloads)
                        {
                            _downloads.RemoveAll(d => d.IsCompleted);
                            _downloads.Add(running);
                        }

                        await running.WaitAsync(stalled.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ServiceException(NoProgressText);
                }

                part.Report(1);
                Interlocked.Increment(ref _arrived);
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
                GiveSlotBack();
            }
        }

        async Task WorkAsync()
        {
            while (!Volatile.Read(ref gaveUp) && Interlocked.Increment(ref next) is var index && index < files.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await FetchOneAsync(files[index], again: false).ConfigureAwait(false);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, FilesAtOnce).Select(_ => Task.Run(WorkAsync, CancellationToken.None))).ConfigureAwait(false);

        // What failed is asked for once more, one by one: a request that went wrong on the way is not a file that is gone. At
        // most so many files: past that number none at all was, and one failure more left the twenty before it missing too
        // (review of 2026-12-05).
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

        return new Failed([.. noPlace.Concat(failed).Select(f => (f.File.Relative, f.Why))], gaveUp);
    }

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
    private static string Incomplete(Plan plan, Failed failed, Dictionary<string, string> notMade, int arrived, string where, bool workingLeft)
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

        said.Add(arrived > 0 ? $"What did arrive is in {where}: it keeps that name because it is not the whole folder."
            : workingLeft ? $"Nothing arrived, and {LeftBehind(where)}"
            : "Nothing arrived, and nothing was left on this computer.");

        return string.Join(' ', said);
    }

    private static string Counted(int count, string what) => count == 1 ? $"1 {what}" : $"{count:N0} {what}s";

    private static string WasOrWere(int count) => count == 1 ? "was" : "were";

    /// <summary>
    /// Removes the folders this download made, once the files' downloads let go of have ended (briefly waited for);
    /// whether the download's own folder is gone. Never on the caller's thread, which may be the one that pressed
    /// Stop, and never waited for long: on a share that no longer answers neither the downloads nor the removing ends.
    /// </summary>
    private async Task<bool> RemoveEmptyAsync(List<(string Path, long Id)> made, string working)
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

        var removing = Task.Run(() => RemoveEmpty(made, working), CancellationToken.None);
        _ = removing.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        await Task.WhenAny(removing, Task.Delay(RemoveWait)).ConfigureAwait(false);

        return removing.IsCompletedSuccessfully && removing.Result;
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
