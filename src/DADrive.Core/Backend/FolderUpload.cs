// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Backend;

/// <summary>
/// A folder of this computer uploaded from the Drive page with everything below it, as one transfer. The folder is
/// looked through to the end first (what there is, and how much), then its folders are made on the Drive, then its files
/// go up. Nothing that is on the Drive is written over: where a folder of the same name is there already, nothing goes
/// into it unless the user said so (<c>addTo</c>), and a file whose name is taken there is left alone, and said to be.
/// </summary>
/// <param name="browser">The Drive page's view of the Drive: what goes into an encrypted folder is encrypted on the way.</param>
/// <param name="makeFolder">Makes a folder on the Drive (in a folder, by a name) as the Drive page does; answers with its ID, or throws what the Drive page's view of the Drive threw.</param>
/// <param name="upload">Uploads a file (its path) into a folder of the Drive as the Drive page does.</param>
/// <param name="checkName">Throws where a file or folder of that name may not go up.</param>
/// <param name="uploadsMoved">How many signs there have been that an upload of the service moved: one waiting its turn behind them is not stuck.</param>
/// <param name="uploadMoved">Told when a file of this upload moved.</param>
/// <param name="limits">How long each kind of wait may go on with nothing moving.</param>
internal sealed class FolderUpload(
    IDriveBrowser browser,
    Func<string, string, CancellationToken, Task<string>> makeFolder,
    Func<string, string, IProgress<double>, CancellationToken, Task> upload,
    Action<string> checkName,
    Func<long> uploadsMoved,
    Action uploadMoved,
    FolderUpload.Limits limits)
{
    /// <param name="Local">For this computer's disk, or a share, to answer.</param>
    /// <param name="Listing">For the Drive to send the next item of a folder.</param>
    /// <param name="Upload">For any upload of the service to get further.</param>
    internal sealed record Limits(TimeSpan Local, TimeSpan Listing, TimeSpan Upload);

    /// <summary>The most items one upload takes: more is a folder to be synced, not sent in one go.</summary>
    internal const int MostItems = 100_000;

    /// <summary>The deepest a folder in it may be; what is deeper is left out, and said to be.</summary>
    internal const int Deepest = 100;

    /// <summary>How many of its files go up at once.</summary>
    internal const int FilesAtOnce = 3;

    /// <summary>
    /// After this many things in a row that the Drive did not take, the rest are not tried: it is not answering, or is
    /// full. Those refused for what they are themselves (<see cref="OfItAlone"/>) are not counted: ten such at the start
    /// would have every run, resumed ones too, given up at the same place, and the rest never tried.
    /// </summary>
    internal const int GivenUpAfter = 10;

    /// <summary>How often the line says how far it is, at most.</summary>
    private const int SaidEveryMs = 250;

    private sealed class LocalFolder(LocalFolder? parent, string name, string path)
    {
        public LocalFolder? Parent { get; } = parent;

        public string Name { get; } = name;

        public string Path { get; } = path;

        public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

        /// <summary>Its path below the folder uploaded, for the user; the folder's own is its name.</summary>
        public string Relative => Parent is null ? Name : Parent.Below(Name);

        public List<LocalFolder> Folders { get; } = [];

        public List<LocalFile> Files { get; } = [];

        /// <summary>What has its name on the Drive already, in the folder it goes into.</summary>
        public DriveItem? Same { get; set; }

        /// <summary>The folder on the Drive its content goes into; null while there is none.</summary>
        public string? DriveId { get; set; }

        /// <summary>Why there is none.</summary>
        public string? NotMade { get; set; }

        private volatile string? _takesNoMore;

        /// <summary>The Drive takes no more items in it, in words: the rest of it is not asked for one by one.</summary>
        public string? TakesNoMore
        {
            get => _takesNoMore;
            set => _takesNoMore = value;
        }

        /// <summary>The path of something in it, below the folder uploaded.</summary>
        public string Below(string name) => Parent is null ? name : $"{Relative}/{name}";
    }

    private sealed record LocalFile(LocalFolder Folder, string Name, long Size, DateTime ModifiedUtc)
    {
        public string Path => System.IO.Path.Combine(Folder.Path, Name);

        public string Relative => Folder.Below(Name);
    }

    /// <summary>Nothing moved for as long as is waited: said as that, and nothing more is tried.</summary>
    private sealed class StalledException(string message) : Exception(message);

    /// <summary>A file this computer does not give (or whose name cannot go up): says nothing of whether the Drive answers.</summary>
    private sealed class NotGivenException(string why) : Exception(why);

    private readonly Lock _gate = new();

    // What did not go up, with why: the first of each kind is named.
    private readonly List<(string Relative, string Why)> _filesNotUp = [];
    private readonly List<(string Relative, string Why)> _foldersNotUp = [];
    private int _clashes;

    private int _files;
    private int _leftOut;
    private int _uploaded;
    private int _there;
    private int _inARow;
    private volatile string? _gaveUp;

    private long _looked;
    private long _listed;
    private long _checked;
    private long _said;

    private volatile string? _on;

    /// <summary>Whether starting it again would go on from there: its folder is on the Drive, and something may still go into it.</summary>
    public bool CanResume => _canResume;

    private volatile bool _canResume;

    /// <summary>What to say of an upload that was stopped: that what went up is on the Drive. Null if nothing was put there.</summary>
    public string? StoppedNote => _on is { } name ? $"What went up is on your Drive, in \"{name}\". Resume goes on from there." : null;

    /// <summary>What to say of an upload that ended well.</summary>
    public string Outcome
    {
        get
        {
            var there = Volatile.Read(ref _there);
            var uploaded = Volatile.Read(ref _uploaded);
            var said = there == 0 ? $"Uploaded {Counted(uploaded, "file")}"
                : $"Uploaded {Counted(uploaded, "file")}; {there:N0} {WasOrWere(there)} there already (same name, size and time)";

            return _leftOut == 0 ? said : $"{said}. {Counted(_leftOut, "link or special file", "links or special files")} {WasOrWere(_leftOut)} left out";
        }
    }

    /// <param name="addTo">
    /// The user knows that a folder of that name may be there already, and wants what it does not have put into it. Not
    /// taken for granted: that folder may be shared, or another one altogether.
    /// </param>
    /// <param name="doing">Told what the upload is doing now, for its line.</param>
    public async Task RunAsync(string localFolder, string name, string parentId, bool addTo, Action<string> doing, IProgress<double> progress, CancellationToken cancellationToken)
    {
        try
        {
            await UploadAllAsync(localFolder, name, parentId, addTo, doing, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (StalledException ex)
        {
            // Before there was anything to say how far it got.
            throw new ServiceException(ex.Message);
        }
    }

    private async Task UploadAllAsync(string localFolder, string name, string parentId, bool addTo, Action<string> doing, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var folders = await WhileMovingAsync(
            token => Task.FromResult(Look(localFolder, name, doing, token)),
            () => Interlocked.Read(ref _looked),
            limits.Local,
            "The folder on this computer stopped answering while it was looked through (a share that is gone, perhaps), so nothing was uploaded.",
            cancellationToken).ConfigureAwait(false);
        var top = folders[0];

        // The folder itself: a new one, or the one there, if the user said so.
        var there = await ListAsync(parentId, cancellationToken).ConfigureAwait(false);
        if (there.TryGetValue(name, out var same))
        {
            if (!same.IsFolder || same.ContentNotOurs)
            {
                throw new ServiceException($"There is already something else called \"{name}\" in that folder on your Drive, and nothing is written over it. Nothing was uploaded.");
            }

            if (!addTo)
            {
                _canResume = true;

                throw new ServiceException($"There is already a folder called \"{name}\" there on your Drive, so nothing was uploaded. Resume adds to it what it does not have; what is in it stays as it is.");
            }

            Compare(top, await ListAsync(same.Id, cancellationToken).ConfigureAwait(false));
            top.DriveId = same.Id;
        }
        else
        {
            top.DriveId = await makeFolder(parentId, name, cancellationToken).ConfigureAwait(false);
        }

        _on = name;
        _canResume = true;
        await MakeFoldersAsync(folders, doing, cancellationToken).ConfigureAwait(false);
        await UploadFilesAsync(folders, doing, progress, cancellationToken).ConfigureAwait(false);

        if (_filesNotUp.Count > 0 || _foldersNotUp.Count > 0)
        {
            // Nothing but names that are taken: trying again would find them taken again.
            _canResume = _filesNotUp.Count > _clashes || _foldersNotUp.Count > 0;

            throw new ServiceException(Incomplete());
        }
    }

    /// <summary>Everything in the folder, each folder after the one it is in. The folder chosen may be a link to one; no link in it is followed.</summary>
    private List<LocalFolder> Look(string localFolder, string name, Action<string> doing, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(localFolder))
        {
            throw new ServiceException("The folder to upload is not there.");
        }

        var all = new List<LocalFolder> { new(null, name, localFolder) };
        var items = 0;
        for (var at = 0; at < all.Count; at++)
        {
            var folder = all[at];
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(folder.Path, "*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.None }))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref _looked);
                    if (++items > MostItems)
                    {
                        throw new ServiceException($"This folder holds more than {MostItems:N0} items: too many to upload in one go. Sync it instead (Folders page), or upload its folders one by one. Nothing was uploaded.");
                    }

                    Take(folder, path, all);
                    Say(doing, () => $"Looking through the folder: {items:N0} items so far");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (folder.Parent is null)
                {
                    throw new ServiceException("The folder to upload cannot be read. Nothing was uploaded.");
                }

                // Not to be read, or not to its end: what was read of it goes up, and it is said.
                _foldersNotUp.Add((folder.Relative, "it could not be read on this computer"));
            }
        }

        _files = all.Sum(f => f.Files.Count) + _filesNotUp.Count;

        return all;
    }

    private void Take(LocalFolder folder, string path, List<LocalFolder> all)
    {
        var name = Path.GetFileName(path);
        try
        {
            switch (KindOf(path))
            {
                case Libc.S_IFREG:
                    var file = new FileInfo(path);
                    folder.Files.Add(new LocalFile(folder, name, file.Length, file.LastWriteTimeUtc));
                    break;
                case Libc.S_IFDIR when folder.Depth >= Deepest:
                    _foldersNotUp.Add((folder.Below(name), $"it is more than {Deepest} folders deep"));
                    break;
                case Libc.S_IFDIR:
                    var inner = new LocalFolder(folder, name, path);
                    folder.Folders.Add(inner);
                    all.Add(inner);
                    break;
                default:
                    _leftOut++;
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone since, or a name that is not text (it cannot be opened by what .NET makes of it).
            _filesNotUp.Add((folder.Below(name), "it could not be looked at on this computer"));
        }
    }

    /// <summary>What kind of thing is at a path (S_IFREG and so on), a link not followed, and nothing opened for reading.</summary>
    private static uint KindOf(string path)
    {
        using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_PATH | Libc.O_NOFOLLOW, "open");

        return LinuxFs.StatRaw(fd).Mode & Libc.S_IFMT;
    }

    /// <summary>What a folder of the Drive holds, by name. What cannot be read, or was not made by DA Drive for its encrypted folder, has no name to go by.</summary>
    private Task<Dictionary<string, DriveItem>> ListAsync(string folderId, CancellationToken cancellationToken) => WhileMovingAsync(
        async token =>
        {
            var there = new Dictionary<string, DriveItem>(StringComparer.Ordinal);
            await foreach (var item in browser.EnumerateAsync(folderId, token).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _listed);
                if (!item.Held && !item.NotEncrypted)
                {
                    there.TryAdd(item.Name, item);
                }
            }

            return there;
        },
        () => Interlocked.Read(ref _listed),
        limits.Listing,
        "The Drive stopped sending what is in the folder there. Try again in a moment.",
        cancellationToken);

    /// <summary>
    /// What of a folder is in its folder on the Drive already. A file of the same name, size and time (to the second, as
    /// some keep no more) is taken for the same one, as an earlier run of this upload leaves it; any other of its name
    /// is another file, and is not written over.
    /// </summary>
    private void Compare(LocalFolder folder, Dictionary<string, DriveItem> there)
    {
        foreach (var inner in folder.Folders)
        {
            inner.Same = there.GetValueOrDefault(inner.Name);
        }

        folder.Files.RemoveAll(file =>
        {
            if (!there.TryGetValue(file.Name, out var same))
            {
                return false;
            }

            if (same is { IsFolder: false, ContentNotOurs: false, ModifiedUtc: { } modified } && same.Size == file.Size
                && Math.Abs((modified - file.ModifiedUtc).TotalSeconds) < 1)
            {
                _there++;
            }
            else
            {
                _clashes++;
                _filesNotUp.Add((file.Relative, "something else of that name is there already, and nothing on your Drive is written over"));
            }

            return true;
        });
    }

    private async Task MakeFoldersAsync(List<LocalFolder> folders, Action<string> doing, CancellationToken cancellationToken)
    {
        for (var i = 1; i < folders.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = folders[i];
            if (folder.Parent!.DriveId is not { } parentId)
            {
                // It goes with the one it is in, which was said.
                folder.NotMade = folder.Parent.NotMade;

                continue;
            }

            if (_gaveUp is { } gaveUp)
            {
                folder.NotMade = gaveUp;

                continue;
            }

            if (folder.Same is null && folder.Parent.TakesNoMore is { } full)
            {
                folder.NotMade = full;
                _foldersNotUp.Add((folder.Relative, full));

                continue;
            }

            Say(doing, () => $"Making its folders: {i:N0} of {folders.Count - 1:N0}");
            try
            {
                if (folder.Same is null)
                {
                    ThrowIfNotToGoUp(folder.Name);
                    folder.DriveId = await makeFolder(parentId, folder.Name, cancellationToken).ConfigureAwait(false);
                }
                else if (folder.Same is { IsFolder: true, ContentNotOurs: false })
                {
                    Compare(folder, await ListAsync(folder.Same.Id, cancellationToken).ConfigureAwait(false));
                    folder.DriveId = folder.Same.Id;
                }
                else
                {
                    folder.NotMade = "something else of that name is there already";
                    _foldersNotUp.Add((folder.Relative, folder.NotMade));

                    continue;
                }

                _inARow = 0;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                folder.NotMade = Why(ex);
                _foldersNotUp.Add((folder.Relative, folder.NotMade));
                if (IsFull(ex))
                {
                    folder.Parent.TakesNoMore = folder.NotMade;
                }

                if (ex is StalledException || (!OfItAlone(ex) && ++_inARow >= GivenUpAfter))
                {
                    _gaveUp = folder.NotMade;
                }
            }
        }
    }

    private async Task UploadFilesAsync(List<LocalFolder> folders, Action<string> doing, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var files = new List<LocalFile>();
        foreach (var folder in folders)
        {
            if (folder.DriveId is not null)
            {
                files.AddRange(folder.Files);
            }
            else
            {
                _filesNotUp.AddRange(folder.Files.Select(f => (f.Relative, folder.NotMade ?? "its folder is not there")));
            }
        }

        var weight = Math.Max(1, files.Aggregate(0d, (sum, f) => sum + Weight(f)));
        var sent = 0d;
        void Sent(double more)
        {
            lock (_gate)
            {
                sent += more;
                progress.Report(Math.Min(1, sent / weight));
            }

            // Here too, not only as a file starts: while the last few large ones go up, none does.
            SayHowFar();
        }

        void SayHowFar() => Say(doing, () => $"{Volatile.Read(ref _uploaded) + Volatile.Read(ref _there):N0} of {_files:N0} files are on your Drive");

        _inARow = 0;
        var next = -1;
        async Task WorkAsync()
        {
            while (_gaveUp is null && Interlocked.Increment(ref next) is var index && index < files.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                var part = new Part(this, Weight(file), Sent);
                try
                {
                    SayHowFar();
                    if (file.Folder.TakesNoMore is { } full)
                    {
                        throw new NotGivenException(full);
                    }

                    await UploadAsync(file, part, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref _uploaded);
                    Volatile.Write(ref _inARow, 0);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    var why = Why(ex);
                    lock (_gate)
                    {
                        _filesNotUp.Add((file.Relative, why));
                    }

                    if (IsFull(ex))
                    {
                        file.Folder.TakesNoMore = why;
                    }

                    if (ex is StalledException || (!OfItAlone(ex) && Interlocked.Increment(ref _inARow) >= GivenUpAfter))
                    {
                        _gaveUp ??= why;
                    }
                }

                // Gone up or not, it is done with.
                part.Over();
            }
        }

        await Task.WhenAll(Enumerable.Range(0, FilesAtOnce).Select(_ => Task.Run(WorkAsync, CancellationToken.None))).ConfigureAwait(false);
    }

    /// <summary>A file's share of the progress: its size, and something for being a file, so that many small ones show too.</summary>
    private static double Weight(LocalFile file) => file.Size + 4096d;

    private async Task UploadAsync(LocalFile file, Part part, CancellationToken cancellationToken)
    {
        // Looked at again: a folder of many files takes a while, and what has the name now may be a pipe, whose opening
        // waits for good, or a link out of the folder.
        await WhileMovingAsync(
            _ =>
            {
                try
                {
                    if (KindOf(file.Path) != Libc.S_IFREG)
                    {
                        throw new NotGivenException("it is no longer a file");
                    }

                    ThrowIfNotToGoUp(file.Name);
                    using var readable = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new NotGivenException("it could not be read on this computer");
                }

                return Task.FromResult(true);
            },
            static () => 0,
            limits.Local,
            "The folder on this computer stopped answering (a share that is gone, perhaps)",
            cancellationToken).ConfigureAwait(false);

        await WhileMovingAsync(
            async token =>
            {
                await upload(file.Path, file.Folder.DriveId!, part, token).ConfigureAwait(false);

                return true;
            },
            () => uploadsMoved() + Interlocked.Read(ref _checked),
            limits.Upload,
            "It made no progress for some minutes: the Drive took nothing, or the folder on this computer stopped answering",
            cancellationToken).ConfigureAwait(false);
    }

    private void ThrowIfNotToGoUp(string name)
    {
        try
        {
            checkName(name);
        }
        catch (ServiceException ex)
        {
            throw new NotGivenException(ex.Message);
        }
    }

    /// <summary>The folder on the Drive has as many items as Proton takes in one.</summary>
    private static bool IsFull(Exception ex) => ex is FileSystemClientException { ErrorCode: FileSystemErrorCode.TooManyChildren };

    /// <summary>Whether a failure is of that file or folder alone (its name, its place, its content here), and says nothing of whether the Drive would take the next.</summary>
    private static bool OfItAlone(Exception ex) => ex is NotGivenException or FileSystemClientException
    {
        ErrorCode: FileSystemErrorCode.TooManyChildren or FileSystemErrorCode.InvalidName or FileSystemErrorCode.DuplicateName
            or FileSystemErrorCode.TransferAbortedDueToFileChange or FileSystemErrorCode.IntegrityFailure or FileSystemErrorCode.LocalStorageError,
    };

    /// <summary>
    /// Runs work for as long as something moves: with nothing for the limit, it is told to stop and let go of, whether or
    /// not it takes notice (a read from a share that is gone never returns). What it does after that is not used.
    /// </summary>
    private static async Task<T> WhileMovingAsync<T>(Func<CancellationToken, Task<T>> work, Func<long> moved, TimeSpan limit, string stalled, CancellationToken cancellationToken)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = Task.Run(() => work(stop.Token), CancellationToken.None);
        _ = running.ContinueWith(
            static (done, held) =>
            {
                _ = done.Exception;
                ((CancellationTokenSource)held!).Dispose();
            },
            stop,
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        var seen = moved();
        while (true)
        {
            try
            {
                return await running.WaitAsync(limit, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (running.IsCompleted)
                {
                    // It ended as the wait did, or the timeout is its own: what became of it counts, not the wait.
                    return await running.ConfigureAwait(false);
                }

                var now = moved();
                if (now != seen)
                {
                    seen = now;

                    continue;
                }

                try
                {
                    _ = stop.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    // It ended just now: too late all the same.
                }

                throw new StalledException(stalled);
            }
        }
    }

    /// <summary>One file's progress: its part of the whole, and the sign that it moved. The reading for its checksum counts as moving, not as sent.</summary>
    private sealed class Part(FolderUpload whole, double weight, Action<double> sent) : IFileProgress
    {
        private readonly Lock _part = new();
        private bool _checking;
        private double _reached;

        public void StartFile(long size, bool checking = false)
        {
            lock (_part)
            {
                _checking = checking;
            }
        }

        public void Report(double value)
        {
            lock (_part)
            {
                if (_checking)
                {
                    Interlocked.Increment(ref whole._checked);

                    return;
                }
            }

            if (value > 0)
            {
                whole.UploadMovedOn();
                Reach(value);
            }
        }

        public void Over() => Reach(1);

        private void Reach(double value)
        {
            double more;
            lock (_part)
            {
                more = Math.Clamp(value, 0, 1) - _reached;
                if (!(more > 0))
                {
                    return;
                }

                _reached += more;
            }

            sent(more * weight);
        }
    }

    private void UploadMovedOn() => uploadMoved();

    /// <summary>Says what is being done, a few times a second at most: each saying of it sends the app the state.</summary>
    private void Say(Action<string> doing, Func<string> what)
    {
        var now = Environment.TickCount64;
        var said = Interlocked.Read(ref _said);
        if ((said == 0 || now - said >= SaidEveryMs) && Interlocked.CompareExchange(ref _said, now, said) == said)
        {
            doing(what());
        }
    }

    private static string Why(Exception exception) =>
        (exception is StalledException or NotGivenException ? exception.Message : Failures.Describe(exception, toDrive: true)).TrimEnd('.');

    /// <summary>What did not go up, and why: the first of each kind by name, and how many there are.</summary>
    private string Incomplete()
    {
        var said = new List<string>();
        if (_gaveUp is { } gaveUp)
        {
            said.Add($"The upload was given up: {Lower(gaveUp)}.");
        }

        if (_foldersNotUp.Count > 0)
        {
            var (relative, why) = _foldersNotUp[0];
            said.Add($"{Counted(_foldersNotUp.Count, "folder")} did not go up, or not whole{(_foldersNotUp.Count == 1 ? string.Empty : "; the first")}: \"{relative}\" ({Lower(why)}).");
        }

        // Those never tried, once it was given up, count too: they are not on the Drive.
        var missing = _files - _uploaded - _there;
        if (missing > 0)
        {
            var first = _filesNotUp.Count > 0 ? $"{(missing == 1 ? string.Empty : "; the first")}: \"{_filesNotUp[0].Relative}\" ({Lower(_filesNotUp[0].Why)})" : string.Empty;
            said.Add($"{missing:N0} of {Counted(_files, "file")} did not go up{first}.");
        }

        if (_leftOut > 0)
        {
            said.Add($"{Counted(_leftOut, "link or special file", "links or special files")} {WasOrWere(_leftOut)} left out.");
        }

        if (_canResume)
        {
            said.Add("Resume tries again, and does not send again what is there.");
        }

        return string.Join(' ', said);
    }

    private static string Lower(string sentence) => sentence.Length > 1 && char.IsUpper(sentence[0]) && !char.IsUpper(sentence[1]) && !sentence.StartsWith("Proton", StringComparison.Ordinal)
        ? char.ToLowerInvariant(sentence[0]) + sentence[1..]
        : sentence;

    private static string Counted(int count, string one, string? many = null) => count == 1 ? $"1 {one}" : $"{count:N0} {many ?? one + "s"}";

    private static string WasOrWere(int count) => count == 1 ? "was" : "were";
}
