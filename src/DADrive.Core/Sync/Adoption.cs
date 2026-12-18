// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Sync;

/// <summary>How a comparison is going, for whoever shows it.</summary>
/// <param name="Compared">Files on both sides looked at so far.</param>
/// <param name="Same">Of those, the ones found to be the same.</param>
/// <param name="Waiting">The comparison could not be finished (the Drive could not be asked) and is waiting to go on.</param>
public readonly record struct AdoptionProgress(int Compared, int Same, bool Waiting = false);

/// <summary>
/// A comparison that could not be finished: a folder could not be listed, or what was found could not be saved. What
/// was compared is kept, and the comparison goes on from there when made again. The engine must not be started on the
/// strength of it: every file not yet compared would be taken for two.
/// </summary>
internal sealed class ComparisonIncompleteException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The files of a plain sync folder that were found, before its first sync, to be on both sides already and the same:
/// the file here and the file of that name in the same place on the Drive. Proton's engine knows two files to be the
/// same only once it has synced them, and takes a file that is on both sides of a newly set up folder for two: it
/// renames the one here ("Name clash"), uploads it and downloads the Drive's. So a folder added again over its own
/// files, or one "seeded" by copying the files to a second computer by hand, doubled every file.
/// </summary>
/// <remarks>
/// <para>
/// What makes a pair the same: equal sizes, and the SHA-1 of the file here equal to the one in the Drive file's signed
/// attributes (which Proton's own check holds every download to). A Drive file without one is not taken for the same.
/// Equal sizes and times alone never make a pair: a file changed with its size and time as they were would have been
/// taken for the same, and left different on the two sides for good.
/// </para>
/// <para>
/// Never made for an encrypted folder (the owner's decision of 2026-12-04): its SHA-1 on the Drive is of content
/// encrypted under each upload's own salt, which cannot be had without fetching part of every file. An encrypted folder
/// is added only with one side empty (<see cref="DADriveService"/>, when it is added), so nothing is on both sides.
/// </para>
/// <para>
/// How the engine is told: each pair is given one content version, handed to the engine with the file on either side
/// when it lists the folders (a DA Drive patch lets a listing carry one for a file that is new to the engine). A
/// file here is given its pair's only while it has the ID, size and time it was compared with, and a Drive file only
/// in the version that was compared: anything changed since is new to the engine, as before.
/// </para>
/// </remarks>
internal sealed class Adoption
{
    private const string FileName = "same-on-both-sides.json";

    /// <summary>What a comparison that is not finished has found so far, kept so that it goes on from there.</summary>
    private const string SoFarName = FileName + ".so-far";

    /// <summary>How often a comparison under way saves what it has found.</summary>
    private static readonly TimeSpan SavedEvery = TimeSpan.FromSeconds(30);

    private readonly Dictionary<long, (long Size, long Ticks, long Version)> _here = [];
    private readonly Dictionary<string, (string Revision, long Version)> _onDrive = new(StringComparer.Ordinal);

    public int Count => _onDrive.Count;

    /// <summary>The content version for a file here as a folder's listing describes it; 0 if it is not one of a pair as it is now.</summary>
    public long HintFor(NodeInfo<long> file) =>
        _here.TryGetValue(file.Id, out var pair) && pair.Size == file.Size && pair.Ticks == file.LastWriteTimeUtc.Ticks ? pair.Version : 0;

    /// <summary>The same for a file on the Drive.</summary>
    public long HintFor(NodeInfo<string> file) =>
        file.Id is { } id && file.RevisionId is { } revision && _onDrive.TryGetValue(id, out var pair) && string.Equals(pair.Revision, revision, StringComparison.Ordinal) ? pair.Version : 0;

    /// <summary>Whether a file in a sync folder's records is this one's (and so says nothing of whether the engine has synced the folder).</summary>
    public static bool IsItsFile(string path) => Path.GetFileName(path).StartsWith(FileName, StringComparison.Ordinal);

    /// <summary>Whether a sync folder's first comparison has been made (its result is in the folder's records).</summary>
    public static bool WasMade(string stateDirectory) => File.Exists(Path.Combine(stateDirectory, FileName));

    /// <summary>Whether a comparison was under way and not finished: what it had found so far was kept.</summary>
    public static bool WasStarted(string stateDirectory) => File.Exists(Path.Combine(stateDirectory, SoFarName));

    /// <summary>
    /// What an earlier comparison found. False if it was made and what it found cannot be read (the file is damaged):
    /// the comparison is then to be made again, as nothing says which files are the same.
    /// </summary>
    /// <param name="adoption">What it found; null if none was made, or it found nothing the same.</param>
    public static bool TryLoad(string stateDirectory, out Adoption? adoption)
    {
        adoption = null;
        var path = Path.Combine(stateDirectory, FileName);
        if (!File.Exists(path))
        {
            return true;
        }

        if (Read(path) is not { } read)
        {
            return false;
        }

        adoption = read.Count == 0 ? null : read;

        return true;
    }

    /// <summary>The pairs a file of this class holds; null if it cannot be read as one.</summary>
    private static Adoption? Read(string path)
    {
        try
        {
            var kept = JsonSerializer.Deserialize<Kept>(File.ReadAllText(path));
            if (kept is not { Here: not null, OnDrive: not null } || kept.Here.Length != kept.OnDrive.Length)
            {
                return null;
            }

            var adoption = new Adoption();
            foreach (var (here, onDrive) in kept.Here.Zip(kept.OnDrive))
            {
                if (here is not { Length: 3 } || onDrive is not { Length: 2 } || onDrive[0] is not { Length: > 0 } id || onDrive[1] is not { Length: > 0 } revision)
                {
                    return null;
                }

                adoption.Add(here[0], here[1], here[2], id, revision);
            }

            return adoption;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether this pair was found the same before, as both files are now: it need not be read again.</summary>
    private bool Holds(NodeInfo<long> mine, string remoteId, string revision) =>
        HintFor(mine) is var version and not 0 && _onDrive.TryGetValue(remoteId, out var pair) && pair.Version == version && string.Equals(pair.Revision, revision, StringComparison.Ordinal);

    /// <summary>
    /// Compares what is on both sides of a sync folder, folder by folder, and keeps what it found in the folder's
    /// records. Only where a folder is on both sides is the Drive asked what is in it, and only a file that is on both
    /// sides with one size is read. Takes as long as reading those files takes.
    /// </summary>
    /// <param name="here">The sync folder's own file client: what it lists is what the engine will see.</param>
    /// <param name="onDrive">The Drive as the engine will see it.</param>
    /// <param name="witness">Told the content of each file here that was read whole and found the same.</param>
    /// <exception cref="ComparisonIncompleteException">It could not be finished. What was found is kept, and the next call goes on from there.</exception>
    public static async Task<Adoption?> CompareAsync(
        IFileSystemClient<long> here,
        string localRoot,
        long localRootId,
        IFileSystemClient<string> onDrive,
        string remoteRootId,
        string stateDirectory,
        IContentWitness? witness,
        Action<AdoptionProgress>? progress,
        CancellationToken cancellationToken,
        Func<string, bool, bool>? exclude = null)
    {
        // What a go that did not finish found: those pairs are not read again, as long as both files are as they were.
        var earlier = Read(Path.Combine(stateDirectory, SoFarName)) is { Count: > 0 } found ? found : null;
        var adoption = new Adoption();
        var saved = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return await CompareAsync(here, localRoot, localRootId, onDrive, remoteRootId, stateDirectory, witness, progress, adoption, earlier, () =>
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(saved) >= SavedEvery)
                {
                    adoption.TrySaveSoFar(stateDirectory, earlier);
                    saved = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }, cancellationToken, exclude).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Stopped or failed: what was found is kept for the next go, with what the go before had found and this one
            // did not get to.
            adoption.TrySaveSoFar(stateDirectory, earlier);

            if (ex is OperationCanceledException or ComparisonIncompleteException)
            {
                throw;
            }

            throw new ComparisonIncompleteException("What is on both sides could not be compared", ex);
        }
    }

    private static async Task<Adoption?> CompareAsync(
        IFileSystemClient<long> here,
        string localRoot,
        long localRootId,
        IFileSystemClient<string> onDrive,
        string remoteRootId,
        string stateDirectory,
        IContentWitness? witness,
        Action<AdoptionProgress>? progress,
        Adoption adoption,
        Adoption? earlier,
        Action saveSoFar,
        CancellationToken cancellationToken,
        Func<string, bool, bool>? exclude)
    {
        var compared = 0;
        var pending = new Stack<(string Path, long Id, string RemoteId)>();
        pending.Push((localRoot, localRootId, remoteRootId));
        while (pending.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var local = new Dictionary<string, NodeInfo<long>>(StringComparer.Ordinal);
            await foreach (var entry in here.EnumerateAsync(NodeInfo<long>.Directory().WithId(folder.Id).WithPath(folder.Path), cancellationToken).ConfigureAwait(false))
            {
                // By its path from the sync folder's top, as the folder's rules are written.
                if (exclude is not null)
                {
                    var above = Path.GetRelativePath(localRoot, folder.Path);
                    if (exclude(above == "." ? entry.Name : above + "/" + entry.Name, entry.Attributes.HasFlag(FileAttributes.Directory)))
                    {
                        continue;
                    }
                }
                local[entry.Name] = entry;
            }

            if (local.Count == 0)
            {
                // Nothing here that could be on both sides: the Drive is not asked.
                continue;
            }

            await foreach (var remote in onDrive.EnumerateAsync(NodeInfo<string>.Directory().WithId(folder.RemoteId), cancellationToken).ConfigureAwait(false))
            {
                if (remote.IsHeld || remote.Id is not { Length: > 0 } remoteId || !local.TryGetValue(remote.Name, out var mine))
                {
                    continue;
                }

                var path = Path.Combine(folder.Path, mine.Name);
                if (remote.IsDirectory() != mine.IsDirectory())
                {
                    continue;
                }

                if (remote.IsDirectory())
                {
                    pending.Push((path, mine.Id, remoteId));

                    continue;
                }

                // A Proton Doc or Sheet's placeholder: an empty item on the Drive (its size 0, or not known: a real
                // document has no signed details), and here the line DA Drive gives it (DocumentPlaceholders.Note). They are the same item, though their sizes are not: taken for one,
                // or the placeholder would be kept beside the document as a file of its own. Not a file with content
                // whose size is not known (an old upload without signed details): it was taken for one, and its
                // content never came down (fifth review, D10). A document has nothing stored.
                if (remote is { Size: <= 0, RevisionId: { Length: > 0 } documentRevision } && remote.SizeOnStorage is null or 0
                    && await Task.Run(() => IsDocumentPlaceholder(path, mine), cancellationToken).ConfigureAwait(false))
                {
                    compared++;
                    adoption.Add(mine.Id, mine.Size, mine.LastWriteTimeUtc.Ticks, remoteId, documentRevision);
                    progress?.Invoke(new AdoptionProgress(compared, adoption.Count));
                    saveSoFar();

                    continue;
                }

                if (remote.RevisionId is not { Length: > 0 } revision || remote.Size != mine.Size)
                {
                    continue;
                }

                compared++;
                if (earlier?.Holds(mine, remoteId, revision) == true)
                {
                    adoption.Add(mine.Id, mine.Size, mine.LastWriteTimeUtc.Ticks, remoteId, revision);
                }
                else if (remote.Sha1Digest is { Length: > 0 } digest)
                {
                    // Read off the caller's thread pool turn by turn: a large file takes a while.
                    var reading = await Task.Run(() => ContentReader.Read(path, ReadRate.Unlimited, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (reading is { Outcome: ReadOutcome.Read, Hashes: { } hashes }
                        && reading.Stat.Id == mine.Id
                        && reading.Stat.Size == mine.Size
                        && string.Equals(Convert.ToHexString(hashes.Sha1), digest, StringComparison.OrdinalIgnoreCase))
                    {
                        adoption.Add(mine.Id, mine.Size, mine.LastWriteTimeUtc.Ticks, remoteId, revision);
                        witness?.Saw(mine.Id, mine.Size, mine.LastWriteTimeUtc, hashes);
                    }
                }

                progress?.Invoke(new AdoptionProgress(compared, adoption.Count));
                saveSoFar();
            }
        }

        // Saved for good before the engine is given any of it: a comparison whose result is not kept is not finished.
        adoption.Save(stateDirectory);
        try
        {
            File.Delete(Path.Combine(stateDirectory, SoFarName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left: it is not looked at once the comparison is made.
        }

        return adoption.Count == 0 ? null : adoption;
    }

    /// <summary>
    /// Keeps what this go has found so far, with what the go before found and this one has not got to yet. Not kept
    /// if it cannot be written: the next go then reads those files again.
    /// </summary>
    private void TrySaveSoFar(string stateDirectory, Adoption? earlier)
    {
        try
        {
            Save(stateDirectory, SoFarName, earlier);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Add(long id, long size, long ticks, string remoteId, string revision)
    {
        var version = VersionOf(remoteId, revision);
        _here[id] = (size, ticks, version);
        _onDrive[remoteId] = (revision, version);
    }

    /// <summary>
    /// The content version of a Drive file in one of its versions, for the engine: below every number the engine gives
    /// out itself (its own start at zero and go up), and the same whenever it is made again, here or by
    /// <see cref="LateAdoption"/>, which gives it to every Drive file the engine first hears of.
    /// </summary>
    internal static long VersionOf(string remoteId, string revision)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(remoteId + "\n" + revision));

        return -1 - (BinaryPrimitives.ReadInt64LittleEndian(hash) & 0x3FFF_FFFF_FFFF_FFFF);
    }

    /// <param name="also">Pairs of another to keep with these, where this one has nothing on either file.</param>
    private void Save(string stateDirectory, string name = FileName, Adoption? also = null)
    {
        // The pairs in the order they were found; the versions are made again from them when they are read.
        var here = new List<long[]>();
        var onDrive = new List<string[]>();
        foreach (var from in also is null ? [this] : (Adoption[])[this, also])
        {
            var byVersion = from._here.ToDictionary(pair => pair.Value.Version, pair => pair);
            foreach (var (remoteId, (revision, version)) in from._onDrive)
            {
                if (byVersion.TryGetValue(version, out var local) && (from == this || (!_here.ContainsKey(local.Key) && !_onDrive.ContainsKey(remoteId))))
                {
                    here.Add([local.Key, local.Value.Size, local.Value.Ticks]);
                    onDrive.Add([remoteId, revision]);
                }
            }
        }

        // Written whole and flushed to the disk before it has its name: a power cut leaves the file before, or this one.
        var path = Path.Combine(stateDirectory, name);
        var staged = path + ".new";
        using (var stream = new FileStream(staged, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
        {
            JsonSerializer.Serialize(stream, new Kept { Here = [.. here], OnDrive = [.. onDrive] });
            stream.Flush(flushToDisk: true);
        }

        File.Move(staged, path, overwrite: true);
    }

    /// <summary>Hands the content version of its pair with each file a folder's listing finds; everything else passes through.</summary>
    public IFileSystemClient<long> Over(IFileSystemClient<long> here) => new Hinting<long>(here, HintFor);

    /// <inheritdoc cref="Over(IFileSystemClient{long})"/>
    public IFileSystemClient<string> Over(IFileSystemClient<string> onDrive) => new Hinting<string>(onDrive, HintFor);

    private sealed class Kept
    {
        public long[][]? Here { get; set; }

        public string[][]? OnDrive { get; set; }
    }

    /// <summary>
    /// Whether a local file is a document's placeholder as DA Drive made it: the ending, and exactly the line it is
    /// given; or empty, as builds before the line made it (and as nothing of a file's content is, to be lost).
    /// </summary>
    private static bool IsDocumentPlaceholder(string path, NodeInfo<long> file) => IsDocumentPlaceholder(path, file.Name, file.Size);

    /// <inheritdoc cref="IsDocumentPlaceholder(string, NodeInfo{long})"/>
    internal static bool IsDocumentPlaceholder(string path, string name, long size)
    {
        var note = System.Text.Encoding.UTF8.GetBytes(DocumentPlaceholders.Note);
        if (!DocumentPlaceholders.HasEnding(name) || (size != note.Length && size != 0))
        {
            return false;
        }

        if (size == 0)
        {
            return true;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var content = new byte[note.Length + 1];

            return stream.ReadAtLeast(content, content.Length, throwOnEndOfStream: false) == note.Length && content.AsSpan(0, note.Length).SequenceEqual(note);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class Hinting<TId>(IFileSystemClient<TId> inner, Func<NodeInfo<TId>, long> hintFor) : FileSystemClientDecoratorBase<TId>(inner)
        where TId : IEquatable<TId>
    {
        public override async IAsyncEnumerable<NodeInfo<TId>> EnumerateAsync(NodeInfo<TId> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var entry in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
            {
                yield return !entry.IsDirectory() && !entry.IsHeld && hintFor(entry) is var hint and not 0 ? entry.WithContentVersionHint(hint) : entry;
            }
        }
    }
}
