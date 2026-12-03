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
public readonly record struct AdoptionProgress(int Compared, int Same);

/// <summary>
/// The files of a sync folder that were found, before its first sync, to be on both sides already and the same: the
/// file here and the file of that name in the same place on the Drive. Proton's engine knows two files to be the same
/// only once it has synced them, and takes a file that is on both sides of a newly set up folder for two: it renames
/// the one here ("Name clash"), uploads it and downloads the Drive's. So a folder added again over its own files, or
/// one "seeded" by copying the files to a second computer by hand, doubled every file.
/// </summary>
/// <remarks>
/// <para>
/// What makes a pair the same. In an ordinary folder: equal sizes, and the SHA-1 of the file here equal to the one in
/// the Drive file's signed attributes (which Proton's own check holds every download to). A Drive file without one is
/// not taken for the same. In an encrypted folder that SHA-1 is of the encrypted content, which begins with the
/// upload's own salt: the first bytes of the Drive's file are fetched, the file here is encrypted again under them
/// (in memory, kept nowhere), and the SHA-1 of that is what must equal the Drive's (<see cref="SealedDigest"/>). Equal
/// sizes and times alone never make a pair: a file changed with its size and time as they were would have been taken
/// for the same, and left different on the two sides for good.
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

    /// <summary>What an earlier run found, or null if there is nothing to use (none was made, or it cannot be read: files are then new to the engine, as before).</summary>
    public static Adoption? Load(string stateDirectory)
    {
        try
        {
            var path = Path.Combine(stateDirectory, FileName);
            if (!File.Exists(path))
            {
                return null;
            }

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

            return adoption.Count == 0 ? null : adoption;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Compares what is on both sides of a sync folder, folder by folder, and keeps what it found in the folder's
    /// records. Only where a folder is on both sides is the Drive asked what is in it, and only a file that is on both
    /// sides with one size is read. Takes as long as reading those files takes.
    /// </summary>
    /// <param name="here">The sync folder's own file client: what it lists is what the engine will see.</param>
    /// <param name="onDrive">The Drive as the engine will see it (for an encrypted folder, in plain names and sizes).</param>
    /// <param name="encrypted">For an encrypted folder: the Drive as Proton has it, and the folder's key, to compare by the encrypted content's digest.</param>
    /// <param name="witness">Told the content of each file here that was read whole and found the same.</param>
    public static async Task<Adoption?> CompareAsync(
        IFileSystemClient<long> here,
        string localRoot,
        long localRootId,
        IFileSystemClient<string> onDrive,
        string remoteRootId,
        EncryptedSide? encrypted,
        string stateDirectory,
        IContentWitness? witness,
        Action<AdoptionProgress>? progress,
        CancellationToken cancellationToken)
    {
        var adoption = new Adoption();
        var compared = 0;
        // In an encrypted folder: every pair of one size, with the Drive's file as Proton has it, compared once the
        // whole folder has been walked.
        var toCompare = new List<(NodeInfo<long> Mine, string Path, string RemoteId, string Revision, NodeInfo<string>? Stored)>();
        var pending = new Stack<(string Path, long Id, string RemoteId)>();
        pending.Push((localRoot, localRootId, remoteRootId));
        while (pending.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var local = new Dictionary<string, NodeInfo<long>>(StringComparer.Ordinal);
            await foreach (var entry in here.EnumerateAsync(NodeInfo<long>.Directory().WithId(folder.Id).WithPath(folder.Path), cancellationToken).ConfigureAwait(false))
            {
                local[entry.Name] = entry;
            }

            if (local.Count == 0)
            {
                // Nothing here that could be on both sides: the Drive is not asked.
                continue;
            }

            // In an encrypted folder: the pairs of this folder that have one size, compared together once it is listed.
            var pairs = new List<(NodeInfo<long> Mine, string Path, string RemoteId, string Revision)>();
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

                if (remote.RevisionId is not { Length: > 0 } revision || remote.Size != mine.Size)
                {
                    continue;
                }

                if (encrypted is not null)
                {
                    pairs.Add((mine, path, remoteId, revision));

                    continue;
                }

                compared++;
                if (remote.Sha1Digest is { Length: > 0 } digest)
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
            }

            if (encrypted is null || pairs.Count == 0)
            {
                continue;
            }

            // The same folder as Proton has it (its files' encrypted sizes, and the SHA-1 of what was uploaded).
            var asProtonHasIt = new Dictionary<string, NodeInfo<string>>(StringComparer.Ordinal);
            await foreach (var raw in encrypted.Raw.EnumerateAsync(NodeInfo<string>.Directory().WithId(folder.RemoteId), cancellationToken).ConfigureAwait(false))
            {
                if (raw.Id is { Length: > 0 } rawId && !raw.IsHeld)
                {
                    asProtonHasIt[rawId] = raw;
                }
            }

            foreach (var pair in pairs)
            {
                toCompare.Add((pair.Mine, pair.Path, pair.RemoteId, pair.Revision, asProtonHasIt.GetValueOrDefault(pair.RemoteId)));
            }
        }

        if (encrypted is not null && toCompare.Count > 0)
        {
            // A few at a time, across the whole folder: each comparison waits on the Drive for the start of a file, and
            // one after another a folder of a thousand files took twenty minutes on a real account. (The engine itself
            // has more transfers than this under way at once.)
            await Parallel.ForEachAsync(
                toCompare,
                new ParallelOptions { MaxDegreeOfParallelism = EncryptedSide.ComparedAtOnce, CancellationToken = cancellationToken },
                async (pair, stop) =>
                {
                    var same = pair.Stored is { } stored
                        && string.Equals(stored.RevisionId, pair.Revision, StringComparison.Ordinal)
                        && await encrypted.IsSameAsync(stored, pair.Path, pair.Mine, stop).ConfigureAwait(false);
                    AdoptionProgress now;
                    lock (adoption)
                    {
                        compared++;
                        if (same)
                        {
                            adoption.Add(pair.Mine.Id, pair.Mine.Size, pair.Mine.LastWriteTimeUtc.Ticks, pair.RemoteId, pair.Revision);
                        }

                        now = new AdoptionProgress(compared, adoption.Count);
                    }

                    progress?.Invoke(now);
                }).ConfigureAwait(false);
        }

        adoption.Save(stateDirectory);

        return adoption.Count == 0 ? null : adoption;
    }

    private void Add(long id, long size, long ticks, string remoteId, string revision)
    {
        // One number for the pair, below every number the engine gives out itself (its own start at zero and go up), and
        // the same whenever this pair is compared again.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(remoteId + "\n" + revision));
        var version = -1 - (BinaryPrimitives.ReadInt64LittleEndian(hash) & 0x3FFF_FFFF_FFFF_FFFF);
        _here[id] = (size, ticks, version);
        _onDrive[remoteId] = (revision, version);
    }

    private void Save(string stateDirectory)
    {
        // The pairs in the order they were found; the versions are made again from them when they are read.
        var here = new List<long[]>();
        var onDrive = new List<string[]>();
        var byVersion = _here.ToDictionary(pair => pair.Value.Version, pair => pair);
        foreach (var (remoteId, (revision, version)) in _onDrive)
        {
            if (byVersion.TryGetValue(version, out var local))
            {
                here.Add([local.Key, local.Value.Size, local.Value.Ticks]);
                onDrive.Add([remoteId, revision]);
            }
        }

        var path = Path.Combine(stateDirectory, FileName);
        var staged = path + ".new";
        File.WriteAllText(staged, JsonSerializer.Serialize(new Kept { Here = [.. here], OnDrive = [.. onDrive] }));
        File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
