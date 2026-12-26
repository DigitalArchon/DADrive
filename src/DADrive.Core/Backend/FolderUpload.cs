// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Backend;

/// <summary>
/// A folder of this computer uploaded from the Drive page with everything below it, as one transfer. The folder is
/// looked through to the end first (what there is, and how much), then its folders are made on the Drive, then its files
/// go up. Nothing that is on the Drive is written over: where a folder of the same name is there already, nothing goes
/// into it unless the user said so (by Resume), and a file whose name is taken there is left alone, and said to be.
/// </summary>
/// <remarks>
/// Both ends are the ones the user chose, for as long as the upload is on the list. Here: the folder is opened as the
/// upload is asked for (<see cref="Open"/>), not when its turn comes, and once for a run; everything in it is opened from
/// there, no link followed, and each file is checked and sent through one open file; a run after the first is of that
/// very folder, or of none. On the Drive: the folder its content goes into is known by its ID, not by its name, and a run
/// that does not find that one where it was stops and says so. (By name, a renamed encrypted folder had an ordinary one
/// made in its place, and the files went into that one, readable by Proton's own apps: review of 26 December.) So is
/// each folder in it that a run made or added to: with one of them gone from its place, nothing more goes into that one
/// or below it. One that no run had got to, and that is there by then, is added to like any other.
/// </remarks>
/// <param name="asked">What was asked for, and what the runs before this one found.</param>
/// <param name="browser">The Drive page's view of the Drive: what goes into an encrypted folder is encrypted on the way.</param>
/// <param name="makeFolder">Makes a folder on the Drive (in a folder, by a name) as the Drive page does; answers with its ID, or throws what the Drive page's view of the Drive threw.</param>
/// <param name="upload">Uploads an open file (and the path it was opened at) into a folder of the Drive as the Drive page does.</param>
/// <param name="checkName">Throws where a file or folder of that name may not go up.</param>
/// <param name="uploadsMoved">How many signs there have been that an upload of the service moved: one waiting its turn behind them is not stuck.</param>
/// <param name="uploadMoved">Told when a file of this upload moved.</param>
/// <param name="limits">How long each kind of wait may go on with nothing moving.</param>
/// <param name="openFolder">Opens the folder of this computer by its path (<see cref="OpenFolder"/>).</param>
internal sealed class FolderUpload(
    FolderUpload.Asked asked,
    IDriveBrowser browser,
    Func<string, string, CancellationToken, Task<string>> makeFolder,
    Func<FileStream, string, string, IProgress<double>, CancellationToken, Task<UploadedFile>> upload,
    Action<string> checkName,
    Func<long> uploadsMoved,
    Action uploadMoved,
    FolderUpload.Limits limits,
    Func<string, SafeFd> openFolder)
{
    /// <param name="Local">For this computer's disk, or a share, to answer.</param>
    /// <param name="Listing">For the Drive to send the next item of a folder.</param>
    /// <param name="Upload">For any upload of the service to get further.</param>
    internal sealed record Limits(TimeSpan Local, TimeSpan Listing, TimeSpan Upload);

    /// <summary>
    /// A folder upload as the user asked for it, kept with its line on the list: what it is of and goes into, once that
    /// is known, and what the runs so far sent. Resume is another run of the same, also after DA Drive was started again
    /// (<see cref="UnfinishedUploads"/>).
    /// </summary>
    /// <param name="key">What its record is kept under; a new one's own if not given.</param>
    internal sealed class Asked(string localFolder, string name, string parentId, DADrive.Ipc.DrivePlace? place = null, string? key = null)
    {
        /// <summary>What its record is kept under.</summary>
        public string Key { get; } = key ?? Guid.NewGuid().ToString("N");

        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;

        /// <summary>The transfer that is its run, or was its last. Resumed, the line of the run before goes just after the new one is there.</summary>
        public int Line { get; set; }

        /// <summary>No run of it is going on, or waits its turn.</summary>
        public volatile bool Over;

        /// <summary>The user stopped the run: it did not end because DA Drive does.</summary>
        public volatile bool StoppedHere;

        /// <summary>It is done, or off the list: nothing of it is to be written down any more.</summary>
        public volatile bool Forgotten;

        /// <summary>What its last run came to is written down, or its record deleted.</summary>
        public volatile bool Settled;

        /// <summary>Held while its record is written, or deleted.</summary>
        public Lock Saving { get; } = new();

        /// <summary>DA Drive ends, and wrote its record for the last time: what a run of it that is still ending has to add comes too late. Under <see cref="Saving"/>.</summary>
        public bool Closed { get; set; }

        /// <summary>Resume was pressed, and its next run is not there yet: its line stays until it is, and so does its record.</summary>
        public volatile bool Resuming;

        /// <summary>An earlier run of DA Drive left it, and it was not resumed since.</summary>
        public volatile bool FromBefore;

        /// <summary>The archives with a code of their own that it goes into, for as far as they are known. Only ever added to: whether it is one cannot be told while it is closed.</summary>
        public IReadOnlyList<string> Archives { get; set; } = [];

        /// <summary>What was sent is in its record: it goes where the Drive gives no checksum to know a file by. Once so, always so, as <see cref="Archives"/>.</summary>
        public bool KeepsSent { get; set; }

        /// <summary>How far it is, as its record would say it: written again when this has changed.</summary>
        public (string? Destination, bool Begun, int Folders, int Unanswered, int Sent) HowFar => (Destination, Begun, Folders.Count, Unanswered.Count, Sent.Count);

        public string LocalFolder { get; } = localFolder;

        /// <summary>The folder's name, here and on the Drive.</summary>
        public string Name { get; } = name;

        /// <summary>The folder on the Drive it was put into.</summary>
        public string ParentId { get; } = parentId;

        /// <summary>Where that is, as the Drive page shows it: for the activity list.</summary>
        public DADrive.Ipc.DrivePlace? Place { get; } = place;

        /// <summary>This run is not the first: the user pressed Resume.</summary>
        public bool Again { get; set; }

        /// <summary>Which folder of this computer it is: another one found at its path later is not sent.</summary>
        internal (ulong Device, ulong Inode, long Id)? Here { get; set; }

        /// <summary>The same for after a restart: known from an earlier run of DA Drive, or since the folder was first opened.</summary>
        internal FolderIdentity? Before { get; set; }

        /// <summary>
        /// The folder on the Drive the content goes into: the one made for it, or the one of its name that was there and
        /// that the user was told of. Null until there is one.
        /// </summary>
        internal string? Destination { get; set; }

        /// <summary>The folders on the Drive that the folders in it go into, by their path below it: those made for them, and those that were there and were added to.</summary>
        internal ConcurrentDictionary<string, string> Folders { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The folders in it that the Drive was asked to make, and did not answer about (stopped, or the connection lost), by
        /// their path below it (nothing for the folder itself): which folder of the Drive each was to be made in. One found there by the next run is this
        /// upload's own.
        /// </summary>
        internal ConcurrentDictionary<string, string> Unanswered { get; } = new(StringComparer.Ordinal);

        /// <summary>Something may have been put there.</summary>
        internal bool Begun { get; set; }

        /// <summary>The files sent, by their ID on the Drive: which version that made, and the SHA-1 of what was sent. For where the Drive gives no checksum to go by.</summary>
        internal ConcurrentDictionary<string, (string Revision, string Sha1)> Sent { get; } = new(StringComparer.Ordinal);
    }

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

    private sealed class LocalFolder(LocalFolder? parent, string name)
    {
        public LocalFolder? Parent { get; } = parent;

        public string Name { get; } = name;

        public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

        /// <summary>Its path below the folder uploaded, for the user; the folder's own is its name.</summary>
        public string Relative => Parent is null ? Name : Parent.Below(Name);

        /// <summary>The names on the way down to it from the folder uploaded.</summary>
        public IEnumerable<string> Way => Parent is null ? [] : Parent.Way.Append(Name);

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

    private sealed class LocalFile(LocalFolder folder, string name, long size)
    {
        public LocalFolder Folder { get; } = folder;

        public string Name { get; } = name;

        public long Size { get; } = size;

        public string Relative => Folder.Below(Name);

        /// <summary>The file of its name and size on the Drive, in the folder it goes into: whether that is the same one is still to be seen.</summary>
        public DriveItem? There { get; set; }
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

    /// <summary>A folder in it is not where it was on the Drive.</summary>
    private bool _gone;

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

    /// <summary>The opening of the folder of this computer, begun as the upload was asked for; null before.</summary>
    private Task<SafeFd>? _opening;

    /// <summary>
    /// The folder of this computer, open for as long as this run goes on. What was let go of may still be at a step of its
    /// own in it (<see cref="LinuxFs.OpenDirectoryBelow(SafeFd, IEnumerable{string})"/>): it closes when that is over.
    /// </summary>
    private SafeFd? _root;

    /// <summary>
    /// Whether another run may get further. One resumed says so from the start: a run that fails before it has got
    /// anywhere, or is stopped, must not take the way back to what the runs before it did (review of 26 December).
    /// </summary>
    public bool CanResume => _canResume;

    private volatile bool _canResume = asked.Again;

    /// <summary>Whether it can be resumed was settled by how it ended: not for just any failure.</summary>
    private bool _settled;

    /// <summary>What to say of an upload that was stopped: that what went up is on the Drive. Null if nothing was put there.</summary>
    public string? StoppedNote => asked.Begun ? $"What went up is on your Drive, in \"{asked.Name}\". Resume goes on from there." : null;

    private string NothingUploaded => asked.Begun ? "Nothing more was uploaded." : "Nothing was uploaded.";

    /// <summary>What to say of an upload that ended well.</summary>
    public string Outcome
    {
        get
        {
            var there = Volatile.Read(ref _there);
            var uploaded = Volatile.Read(ref _uploaded);
            var said = there == 0 ? $"Uploaded {Counted(uploaded, "file")}"
                : $"Uploaded {Counted(uploaded, "file")}; {there:N0} {WasOrWere(there)} there already (same name and content)";

            return _leftOut == 0 ? said : $"{said}. {Counted(_leftOut, "link or special file", "links or special files")} {WasOrWere(_leftOut)} left out";
        }
    }

    /// <summary>
    /// Opens the folder on this computer, as the upload is asked for: it may wait its turn for hours, and what has the
    /// folder's name by then, a link to another folder perhaps, is not what the user chose (second review of 26 December:
    /// that went up). Kept open until the run is over, or <see cref="Close"/>.
    /// </summary>
    /// <param name="waitAtMost">How long to wait for it here: a share may not answer. The run waits for the rest of the limit there is for that.</param>
    public void Open(TimeSpan waitAtMost)
    {
        _opening = OpenRootAsync();
        Task.WaitAny([_opening], waitAtMost);
    }

    /// <summary>The opening: over when the folder is open, or cannot be opened.</summary>
    public Task Opening => _opening ?? Task.CompletedTask;

    /// <summary>Lets go of the folder on this computer: the run is over, or there will be none. Closed when it opens, if it has not yet.</summary>
    public void Close() => _opening?.ContinueWith(
        static done =>
        {
            if (done.IsCompletedSuccessfully)
            {
                done.Result.Dispose();
            }
            else
            {
                _ = done.Exception;
            }
        },
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    /// <param name="doing">Told what the upload is doing now, for its line.</param>
    /// <param name="howFar">Told how far it is, once its files are going up.</param>
    public async Task RunAsync(Action<string> doing, Action<FolderProgress> howFar, IProgress<double> progress, CancellationToken cancellationToken)
    {
        try
        {
            await UploadAllAsync(doing, howFar, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Failed on the way (the Drive or this computer did not answer): nothing says it would again.
            if (!_settled)
            {
                _canResume = true;
            }

            if (ex is StalledException)
            {
                // Before there was anything to say how far it got.
                throw new ServiceException(ex.Message);
            }

            throw;
        }
        finally
        {
            Close();
        }
    }

    /// <summary>Refused for what it is: the first time, another run would be refused too. One resumed stays resumable.</summary>
    private ServiceException Refused(string why, string whatNow = "")
    {
        _settled = true;

        return new ServiceException($"{why} {NothingUploaded}{whatNow}");
    }

    private async Task UploadAllAsync(Action<string> doing, Action<FolderProgress> howFar, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var name = asked.Name;
        _root = await (_opening ??= OpenRootAsync()).WaitAsync(cancellationToken).ConfigureAwait(false);
        var folders = await WhileMovingAsync(
            token => Task.FromResult(Look(_root, name, doing, token)),
            () => Interlocked.Read(ref _looked),
            limits.Local,
            $"The folder on this computer stopped answering while it was looked through (a share that is gone, perhaps). {NothingUploaded}",
            cancellationToken).ConfigureAwait(false);
        var top = folders[0];

        // The folder it goes into: the one it went into before, or that the user was told of; else a new one.
        var there = await ListAsync(asked.ParentId, cancellationToken).ConfigureAwait(false);
        var same = there.GetValueOrDefault(name);
        if (asked.Destination is { } destination)
        {
            // By its ID: another of its name is another folder, which nobody said anything about, and may be shared, or
            // not encrypted where that one was.
            if (same is not { IsFolder: true, ContentNotOurs: false } || same.Id != destination)
            {
                throw Refused($"The folder \"{name}\" that this goes into is not where it was on your Drive: it was renamed, moved or deleted{(same is null ? string.Empty : ", and something else has its name now")}.", " Put it back and press Resume, or upload the folder again.");
            }

            await KnowMadeAsync(top, asked.ParentId, same, cancellationToken).ConfigureAwait(false);
            Compare(top, await ListAsync(destination, cancellationToken).ConfigureAwait(false));
            top.DriveId = destination;
        }
        else if (same is not null)
        {
            if (!same.IsFolder || same.ContentNotOurs)
            {
                throw Refused($"There is already something else called \"{name}\" in that folder on your Drive, and nothing is written over it.");
            }

            asked.Destination = same.Id;
            _settled = _canResume = true;

            throw new ServiceException($"There is already a folder called \"{name}\" there on your Drive, so nothing was uploaded. Resume adds to it what it does not have; what is in it stays as it is.");
        }
        else
        {
            top.DriveId = asked.Destination = await MakeAsync(top, asked.ParentId, cancellationToken).ConfigureAwait(false);
        }

        asked.Begun = true;
        _canResume = true;
        await MakeFoldersAsync(folders, doing, cancellationToken).ConfigureAwait(false);
        await UploadFilesAsync(folders, howFar, progress, cancellationToken).ConfigureAwait(false);

        if (_filesNotUp.Count > 0 || _foldersNotUp.Count > 0)
        {
            // Nothing but names that are taken: trying again would find them taken again.
            _canResume = _filesNotUp.Count > _clashes || _foldersNotUp.Count > 0;
            _settled = true;

            throw new ServiceException(Incomplete());
        }

        // Done with: there is no run after this one.
        asked.Sent.Clear();
        asked.Folders.Clear();
        asked.Unanswered.Clear();
    }

    /// <summary>Opens a folder by its path, to look at it only. The folder chosen may itself be a link to one.</summary>
    internal static SafeFd OpenFolder(string path) => LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_PATH | Libc.O_DIRECTORY, "open");

    /// <summary>Opens the folder on this computer: the one there is at its path, the first time, and after that the same one or none.</summary>
    private async Task<SafeFd> OpenRootAsync()
    {
        try
        {
            var (root, found, lasting) = await WhileMovingAsync(
                _ =>
                {
                    var opened = openFolder(asked.LocalFolder);
                    try
                    {
                        var stat = LinuxFs.StatRaw(opened);
                        LinuxFs.TryGetId(opened.Value, out var id, out var _);

                        return Task.FromResult(new Opened(opened, (stat.Device, stat.Inode, id), new FolderIdentity(LinuxFs.GetFileSystemType(opened, out var _), LinuxFs.GetFileSystemId(opened), id, stat.Inode)));
                    }
                    catch
                    {
                        opened.Dispose();
                        throw;
                    }
                },
                static () => 0,
                limits.Local,
                $"The folder on this computer does not answer (a share that is gone, perhaps). {NothingUploaded}",
                CancellationToken.None).ConfigureAwait(false);

            // After a restart it is told by what lasts, once: from then on by what it is now, which tells more on some disks.
            if ((asked.Here is null && asked.Before is { } before && !before.CanBe(lasting)) || (asked.Here ??= found) != found)
            {
                root.Dispose();
                throw Refused("The folder at that place on this computer is not the one this upload was started with.", " Put that one back and press Resume, or upload the folder again.");
            }

            asked.Before = lasting;

            return root;
        }
        catch (LinuxIoException ex) when (ex.Errno is Libc.ENOENT or Libc.ENOTDIR)
        {
            throw Refused("The folder to upload is not there.");
        }
        catch (IOException)
        {
            throw Refused("The folder to upload cannot be read.");
        }
    }

    private sealed record Opened(SafeFd Root, (ulong Device, ulong Inode, long Id) Identity, FolderIdentity Lasting) : IDisposable
    {
        public void Dispose() => Root.Dispose();
    }

    /// <summary>Everything in the folder, each folder after the one it is in. No link in it is followed.</summary>
    private List<LocalFolder> Look(SafeFd root, string name, Action<string> doing, CancellationToken cancellationToken)
    {
        var all = new List<LocalFolder> { new(null, name) };
        var items = 0;
        for (var at = 0; at < all.Count; at++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = all[at];
            try
            {
                using var opened = LinuxFs.OpenDirectoryBelow(root, folder.Way);
                LinuxFs.VisitNames(
                    opened,
                    entry =>
                    {
                        Count();
                        Take(folder, opened, entry, all);
                    },
                    () =>
                    {
                        Count();
                        _filesNotUp.Add((folder.Below("…"), "its name is not text"));
                    },
                    cancellationToken);
            }
            catch (IOException)
            {
                if (folder.Parent is null)
                {
                    throw Refused("The folder to upload cannot be read.");
                }

                // Not to be read, or not to its end: what was read of it goes up, and it is said.
                _foldersNotUp.Add((folder.Relative, "it could not be read on this computer"));
            }
        }

        _files = all.Sum(f => f.Files.Count) + _filesNotUp.Count;

        return all;

        void Count()
        {
            Interlocked.Increment(ref _looked);
            if (++items > MostItems)
            {
                throw Refused($"This folder holds more than {MostItems:N0} items: too many to upload in one go. Sync it instead (Folders page), or upload its folders one by one.");
            }

            Say(doing, () => $"Looking through the folder: {items:N0} items so far");
        }
    }

    private void Take(LocalFolder folder, SafeFd opened, string name, List<LocalFolder> all)
    {
        try
        {
            // Not followed, and not opened for reading. Its file ID is not asked for: not every file system gives one.
            using var fd = LinuxFs.OpenPath(opened.Value, name);
            var stat = LinuxFs.Describe(fd.Value, idOnlyOnDevice: ulong.MaxValue);
            switch (stat.Kind)
            {
                case NodeKind.File:
                    folder.Files.Add(new LocalFile(folder, name, stat.Size));
                    break;
                case NodeKind.Directory when folder.Depth >= Deepest:
                    _foldersNotUp.Add((folder.Below(name), $"it is more than {Deepest} folders deep"));
                    break;
                case NodeKind.Directory:
                    var inner = new LocalFolder(folder, name);
                    folder.Folders.Add(inner);
                    all.Add(inner);
                    break;
                default:
                    _leftOut++;
                    break;
            }
        }
        catch (IOException)
        {
            // Gone since, or not to be looked at.
            _filesNotUp.Add((folder.Below(name), "it could not be looked at on this computer"));
        }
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
    /// What of a folder is in its folder on the Drive already. A file of the same name and size may be the same one, as an
    /// earlier run of this upload leaves it: its content says so, when its turn comes (<see cref="SameAsync"/>), and not
    /// its time, which an edit can leave as good as it was. Any other of its name is another file, and is not written over.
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

            if (same is { IsFolder: false, ContentNotOurs: false } && same.Size == file.Size)
            {
                file.There = same;

                return false;
            }

            _clashes++;
            _filesNotUp.Add((file.Relative, "something else of that name is there already, and nothing on your Drive is written over"));

            return true;
        });
    }

    private async Task MakeFoldersAsync(List<LocalFolder> folders, Action<string> doing, CancellationToken cancellationToken)
    {
        for (var i = 1; i < folders.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = folders[i];

            // Not tried: with the one it is in, once it was given up, or with that one full. Counted all the same: it is not there.
            if (folder.Parent!.DriveId is not { } parentId || _gaveUp is not null || (folder.Same is null && folder.Parent.TakesNoMore is not null))
            {
                folder.NotMade = folder.Parent.NotMade ?? _gaveUp ?? folder.Parent.TakesNoMore;
                _foldersNotUp.Add((folder.Relative, folder.NotMade ?? "the folder it is in is not there"));

                continue;
            }

            // By its ID, as the folder they are all in: another of its name is another folder, which may be shared.
            if (asked.Folders.TryGetValue(folder.Relative, out var before) && (folder.Same is not { IsFolder: true, ContentNotOurs: false } || folder.Same.Id != before))
            {
                _gone = true;
                folder.NotMade = $"its folder on your Drive was renamed, moved or deleted{(folder.Same is null ? string.Empty : ", and something else has its name now")}";
                _foldersNotUp.Add((folder.Relative, folder.NotMade));

                continue;
            }

            Say(doing, () => $"Making its folders: {i:N0} of {folders.Count - 1:N0}");
            try
            {
                if (folder.Same is null)
                {
                    ThrowIfNotToGoUp(folder.Name);
                    folder.DriveId = asked.Folders[folder.Relative] = await MakeAsync(folder, parentId, cancellationToken).ConfigureAwait(false);
                }
                else if (folder.Same is { IsFolder: true, ContentNotOurs: false })
                {
                    await KnowMadeAsync(folder, parentId, folder.Same, cancellationToken).ConfigureAwait(false);
                    asked.Folders[folder.Relative] = folder.Same.Id;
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

    /// <summary>Has a folder made, and remembers it where the Drive's answer to that was not heard: it may be there all the same.</summary>
    private async Task<string> MakeAsync(LocalFolder folder, string parentId, CancellationToken cancellationToken)
    {
        try
        {
            return await makeFolder(parentId, folder.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!OfItAlone(ex) || ex is FileSystemClientException { ErrorCode: FileSystemErrorCode.DuplicateName })
        {
            // The name was free a moment ago: taken now, it is most likely by this very request, sent again by Proton's
            // code as the connection was lost before the answer to it was here.
            asked.Unanswered[PathBelow(folder)] = parentId;
            throw;
        }
    }

    /// <summary>A folder found on the Drive that a run before asked for, without hearing the answer: noted as made here.</summary>
    private async Task KnowMadeAsync(LocalFolder folder, string parentId, DriveItem found, CancellationToken cancellationToken)
    {
        if (asked.Unanswered.TryRemove(PathBelow(folder), out var into) && into == parentId)
        {
            await browser.MadeHereAsync(found, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string PathBelow(LocalFolder folder) => folder.Parent is null ? string.Empty : folder.Relative;

    private async Task UploadFilesAsync(List<LocalFolder> folders, Action<FolderProgress> howFar, IProgress<double> progress, CancellationToken cancellationToken)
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

        // The smallest first (the owner, 26 December): Proton's client lets the files behind a large one in only when that
        // one is nearly sent, so that with one of 20 GB at the front the others waited for hours, and were not there if
        // the upload was stopped. Of the same size, they go as they are in the folder.
        files = [.. files.OrderBy(f => f.Size)];

        var weight = Math.Max(1, files.Aggregate(0d, (sum, f) => sum + Weight(f)));
        var meter = new FolderMeter(_files, [.. files.Select(f => f.Size)], TimeProvider.System);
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

        void SayHowFar() => Say(howFar, meter.Now);

        _inARow = 0;
        var next = -1;
        async Task WorkAsync()
        {
            while (_gaveUp is null && Interlocked.Increment(ref next) is var index && index < files.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = files[index];
                var measured = meter.Begin(file.Name, file.Size);
                var part = new Part(this, Weight(file), measured, Sent, SayHowFar);
                try
                {
                    SayHowFar();
                    if (file.There is null && file.Folder.TakesNoMore is { } full)
                    {
                        throw new NotGivenException(full);
                    }

                    if (file.There is { } there)
                    {
                        if (await SameAsync(file, there, part, cancellationToken).ConfigureAwait(false) is { } differs)
                        {
                            Interlocked.Increment(ref _clashes);
                            throw new NotGivenException(differs);
                        }

                        Interlocked.Increment(ref _there);
                    }
                    else
                    {
                        await UploadAsync(file, part, cancellationToken).ConfigureAwait(false);
                        Interlocked.Increment(ref _uploaded);
                    }

                    measured.Done();
                    Volatile.Write(ref _inARow, 0);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    measured.LeftOut();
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

        // Said once a second too, whether or not anything moves: a speed that is no more must not stay on the line.
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var saying = SayEveryAsync(TimeSpan.FromSeconds(1), SayHowFar, over.Token);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, FilesAtOnce).Select(_ => Task.Run(WorkAsync, CancellationToken.None))).ConfigureAwait(false);
        }
        finally
        {
            await over.CancelAsync().ConfigureAwait(false);
            await saying.ConfigureAwait(false);
        }
    }

    /// <summary>Says how far a transfer is, again after each while, until it is over.</summary>
    internal static async Task SayEveryAsync(TimeSpan every, Action say, CancellationToken over)
    {
        using var timer = new PeriodicTimer(every);
        try
        {
            while (await timer.WaitForNextTickAsync(over).ConfigureAwait(false))
            {
                say();
            }
        }
        catch (OperationCanceledException)
        {
            // Over.
        }
    }

    /// <summary>A file's share of the progress: its size, and something for being a file, so that many small ones show too.</summary>
    private static double Weight(LocalFile file) => file.Size + 4096d;

    /// <summary>
    /// Whether a file on the Drive is this one: null if it is, else what to say. By its content, read here once more and
    /// held against the checksum its uploader signed; where the Drive gives none (an encrypted folder's is of what was
    /// encrypted), against what this upload sent, if that made the version there is now, or else read from the Drive.
    /// </summary>
    private async Task<string?> SameAsync(LocalFile file, DriveItem there, Part part, CancellationToken cancellationToken)
    {
        var content = await OpenAsync(file, cancellationToken).ConfigureAwait(false);
        var here = await WhileMovingAsync(
            async token =>
            {
                await using (content.ConfigureAwait(false))
                {
                    try
                    {
                        return Convert.ToHexString((await ProtonAccount.ProtonDriveBrowser.Sha1Async(content, part, token).ConfigureAwait(false)).Span);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new NotGivenException("it could not be read on this computer");
                    }
                }
            },
            () => Interlocked.Read(ref _checked),
            limits.Upload,
            NoProgress,
            cancellationToken).ConfigureAwait(false);

        var onDrive = there.Sha1 ?? (asked.Sent.TryGetValue(there.Id, out var sent) && sent.Revision == there.RevisionId ? sent.Sha1 : null);
        onDrive ??= await WhileMovingAsync(
            token => browser.ContentSha1Async(there.Id, part, token),
            () => Interlocked.Read(ref _checked),
            limits.Upload,
            NoProgress,
            cancellationToken).ConfigureAwait(false);

        return onDrive is null ? "a file of that name and size is there already, and whether it is this one could not be checked"
            : string.Equals(here, onDrive, StringComparison.OrdinalIgnoreCase) ? null
            : "another file of that name is there already, and nothing on your Drive is written over";
    }

    private const string NoProgress = "It made no progress for some minutes: the Drive took nothing, or the folder on this computer stopped answering";

    /// <summary>
    /// Opens a file to be read, from the folder that is open: no link on the way is followed, and one put in the place of
    /// a folder or a file since they were looked at leads nowhere (review of 26 December: it led out of the folder).
    /// </summary>
    private Task<FileStream> OpenAsync(LocalFile file, CancellationToken cancellationToken) => WhileMovingAsync(
        _ =>
        {
            try
            {
                using var folder = LinuxFs.OpenDirectoryBelow(_root!, file.Folder.Way);

                // A pipe may have its name by now, whose opening waits for good.
                var opened = LinuxFs.OpenFileIn(folder, file.Name) ?? throw new NotGivenException("it is no longer a file");
                try
                {
                    return Task.FromResult(new FileStream(opened, FileAccess.Read, 1 << 16, isAsync: false));
                }
                catch
                {
                    opened.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new NotGivenException("it could not be read on this computer");
            }
        },
        static () => 0,
        limits.Local,
        "The folder on this computer stopped answering (a share that is gone, perhaps)",
        cancellationToken);

    private async Task UploadAsync(LocalFile file, Part part, CancellationToken cancellationToken)
    {
        ThrowIfNotToGoUp(file.Name);
        var content = await OpenAsync(file, cancellationToken).ConfigureAwait(false);

        // A small one is read in no time, which the browser does not say: it is on its way from here.
        part.StartFile(file.Size);
        var sent = await WhileMovingAsync(
            async token =>
            {
                // Closed by what reads it, when that has ended: it may be let go of before.
                await using (content.ConfigureAwait(false))
                {
                    var path = Path.Combine([asked.LocalFolder, .. file.Folder.Way, file.Name]);

                    return await upload(content, path, file.Folder.DriveId!, part, token).ConfigureAwait(false);
                }
            },
            () => uploadsMoved() + Interlocked.Read(ref _checked),
            limits.Upload,
            NoProgress,
            cancellationToken).ConfigureAwait(false);
        if (sent is { Id.Length: > 0, RevisionId.Length: > 0 })
        {
            asked.Sent[sent.Id] = (sent.RevisionId, sent.Sha1);
        }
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
    private async Task<T> WhileMovingAsync<T>(Func<CancellationToken, Task<T>> work, Func<long> moved, TimeSpan limit, string stalled, CancellationToken cancellationToken)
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
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LetGo();
                throw;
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

                LetGo();
                throw new StalledException(stalled);
            }
        }

        void LetGo()
        {
            // What it opened, if it ever does, is closed again.
            _ = running.ContinueWith(
                static done =>
                {
                    if (done.IsCompletedSuccessfully)
                    {
                        (done.Result as IDisposable)?.Dispose();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    /// <summary>One file's progress: its part of the whole, and the sign that it moved. The reading for its checksum counts as moving, not as sent.</summary>
    private sealed class Part(FolderUpload whole, double weight, FolderMeter.File measured, Action<double> sent, Action said) : IFileProgress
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

            measured.Start(checking);
        }

        public void Report(double value)
        {
            measured.Report(value);
            bool checking;
            lock (_part)
            {
                checking = _checking;
            }

            if (checking)
            {
                Interlocked.Increment(ref whole._checked);
                said();

                return;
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
    private void Say<T>(Action<T> doing, Func<T> what)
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

            // What went into a folder before that one was renamed or moved is there, and this run has not looked.
            said.Add($"{missing:N0} of {Counted(_files, "file")} did not go up{(_gone ? ", or went into a folder that is no longer where it was" : string.Empty)}{first}.");
        }

        if (_leftOut > 0)
        {
            said.Add($"{Counted(_leftOut, "link or special file", "links or special files")} {WasOrWere(_leftOut)} left out.");
        }

        if (_canResume)
        {
            said.Add(_gone
                ? "Put back what is not where it was and press Resume, or upload the folder again."
                : "Resume tries again, and does not send again what is there.");
        }

        return string.Join(' ', said);
    }

    private static string Lower(string sentence) => sentence.Length > 1 && char.IsUpper(sentence[0]) && !char.IsUpper(sentence[1]) && !sentence.StartsWith("Proton", StringComparison.Ordinal)
        ? char.ToLowerInvariant(sentence[0]) + sentence[1..]
        : sentence;

    private static string Counted(int count, string one, string? many = null) => count == 1 ? $"1 {one}" : $"{count:N0} {many ?? one + "s"}";

    private static string WasOrWere(int count) => count == 1 ? "was" : "were";
}
