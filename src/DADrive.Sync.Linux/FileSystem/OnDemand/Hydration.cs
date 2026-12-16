// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.OnDemand;

/// <summary>
/// Fetches one file's content into its placeholder, through Proton's engine (which downloads and checks it, as any
/// download), into the file's own inode: its file ID stays, which is how the engine knows it.
/// </summary>
/// <remarks>
/// <para>Order, each step chosen so that nothing sees a file that is not whole and checked:</para>
/// <list type="number">
/// <item>The watcher's reports of the file are held back (<see cref="OnDemandStore.Hold"/>).</item>
/// <item>The engine writes the content; nothing more than the Drive's size is taken.</item>
/// <item>The content is read back and checked against the Drive's SHA-1 when the engine has one it vouches for, and
/// written through to disk.</item>
/// <item>The file gets back the Drive's time, and then, in one step, the state that says its content is here: from that
/// moment the mount lets programs open it.</item>
/// </list>
/// <para>
/// The engine may not know the file yet: it is in the store a moment before the engine has written down that it made
/// it (or has caught up with a change to it), and until then the engine refuses to fetch it. It is asked again, a
/// little later each time, until it knows the file or <see cref="OnDemandStore.NotReadyLimit"/> has passed; then the
/// fetch fails as one to try again.
/// </para>
/// <para>
/// A fetch that fails empties the file again and leaves its state as it was: the file is still on the Drive only. The
/// engine gives up a fetch that is cancelled without saying so (its handler returns as if done), so whether the content
/// is whole is decided here, by what was written.
/// </para>
/// </remarks>
internal sealed class Hydration(OnDemandStore store, long id, string path, Action<long> arrived, ILogger logger)
{
    /// <summary>
    /// The engine's own refusal to fetch a file it does not have in a state to fetch (not known to it yet, not yet
    /// written down as made, changed since it last looked, or gone): its type is in an assembly the file layer does not
    /// take, so it is known by its name.
    /// </summary>
    private const string EngineRefusal = "Proton.Drive.Sdk.Sync.Adapter.OnDemandHydration.HydrationException";

    private static readonly TimeSpan NotReadyFirstWait = TimeSpan.FromMilliseconds(50);

    private static readonly TimeSpan NotReadyLongestWait = TimeSpan.FromSeconds(1);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var began = Stopwatch.GetTimestamp();
        var wait = NotReadyFirstWait;
        while (true)
        {
            try
            {
                await RunOnceAsync(cancellationToken).ConfigureAwait(false);

                return;
            }
            catch (Exception ex) when (ex.GetType().FullName == EngineRefusal)
            {
                if (Stopwatch.GetElapsedTime(began) + wait > store.NotReadyLimit)
                {
                    logger.LogWarning("The engine did not come to know a file that was to be fetched");
                    throw new FileSystemClientException<long>("The sync engine cannot fetch the file just now", FileSystemErrorCode.SharingViolation, id);
                }
            }

            // Each asking is the look at whether the engine knows the file by now: nothing else says so.
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            wait = wait + wait < NotReadyLongestWait ? wait + wait : NotReadyLongestWait;
        }
    }

    private async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var file = OpenFile();

        // Under the state lock: what makes a placeholder a file of the user's, or gives it a newer version's size, looks
        // under the same lock for a fetch under way (this one is, by now) before it changes anything. So the state read
        // here is the one the fetch ends on.
        OnDemandState state;
        bool readable;
        lock (store.StateLockOf(id))
        {
            readable = OnDemandState.TryRead(file.Value, out state);
        }

        if (!readable)
        {
            throw new FileSystemClientException<long>("What DA Drive knows of the file cannot be read", FileSystemErrorCode.IntegrityFailure, id);
        }

        if (!state.IsPlaceholder)
        {
            return;
        }

        var handler = store.Handler ?? throw new FileSystemClientException<long>("The folder is not syncing just now", FileSystemErrorCode.Offline, id);
        OnDemandStore.ThrowIfNoRoom(file, state.DriveSize!.Value, id);

        var info = new NodeInfo<long>()
            .WithId(id)
            .WithName(Path.GetFileName(path))
            .WithPath(path)
            .WithAttributes(FileAttributes.Normal | state.Marks)
            .WithSize(state.DriveSize.Value)
            .WithLastWriteTimeUtc(state.DriveTimeUtc)
            .WithPlaceholderState(OnDemandView.Of(LinuxFs.Describe(file), readable: true, state).Placeholder);

        using (store.Hold(id))
        {
            using var noProgress = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            noProgress.CancelAfter(store.NoProgressLimit);
            var demand = new Demand(store, file, info, state, bytes =>
            {
                // Something arrived: the limit starts again.
                noProgress.CancelAfter(store.NoProgressLimit);
                arrived(bytes);
            });

            try
            {
                // Whatever a fetch that was killed left in the file is not taken for a start of this one.
                OnDemandStore.Check(Libc.FTruncate(file.Value, 0), "truncate", id);
                await handler.HandleAsync(demand, noProgress.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (noProgress.IsCancellationRequested)
                {
                    throw new FileSystemClientException<long>("Nothing of the file arrived for too long", FileSystemErrorCode.TimedOut, id);
                }

                await Task.Run(() => Finish(file, demand, state, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Empty(file, state);
                throw;
            }
        }

        // One report of the file as it now is, after the hold: its state changed, and the engine reads states from reports.
        Poke(file);
    }

    private SafeFd OpenFile() => Open(store.StorePath, path, expectedInode: null, expectedId: id, out _);

    /// <summary>See <see cref="OnDemandStore.EmptyAsync"/>. The watcher reports it: it is an edit.</summary>
    internal static void Empty(OnDemandStore store, string path, ulong inode)
    {
        using var file = Open(store.StorePath, path, expectedInode: inode, expectedId: null, out var id);

        // Whether it is being fetched is looked at, and its state changed, under the state lock a fetch reads its first
        // state under: a fetch that began in between would have written the Drive's content into a file the program
        // was already writing.
        lock (store.StateLockOf(id))
        {
            if (store.IsFetching(id))
            {
                throw new FileSystemClientException<long>("The file is being fetched", FileSystemErrorCode.SharingViolation, id);
            }

            if (!OnDemandState.TryRead(file.Value, out var state))
            {
                throw new FileSystemClientException<long>("What DA Drive knows of the file cannot be read", FileSystemErrorCode.IntegrityFailure, id);
            }

            if (!state.IsPlaceholder)
            {
                return;
            }

            // Here, and no longer in sync: in one step, before the time changes, so that nothing sees an empty file that
            // still says it is the Drive's.
            (state.Here() with { Free = false, InSyncSize = null, InSyncTicks = 0 }).Write(file, id);
            OnDemandStore.Check(Libc.FTruncate(file.Value, 0), "truncate", id);
            unsafe
            {
                var times = stackalloc Libc.Timespec[2];
                times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
                times[1] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_NOW };
                OnDemandStore.Check(Libc.FUtimeNs(file.Value, times), "futimens", id);
            }
        }
    }

    /// <summary>
    /// The engine's file ID of a file of the store, by its path and what the caller knows it by: its inode number (the
    /// mount), or its file ID (the engine). Followed from the store down, never through a link.
    /// </summary>
    internal static long IdOf(string storePath, string path, ulong? expectedInode, long? expectedId)
    {
        using var file = Open(storePath, path, expectedInode, expectedId, out var id);

        return id;
    }

    private static SafeFd Open(string storePath, string path, ulong? expectedInode, long? expectedId, out long id)
    {
        var known = expectedId ?? 0;
        var below = Path.GetRelativePath(storePath, path);
        var names = below.Split('/');
        var current = Errors.Mapped(() => LinuxFs.Open(Libc.AT_FDCWD, storePath, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open"), known);
        try
        {
            for (var i = 0; i < names.Length - 1; i++)
            {
                var folder = current;
                var name = names[i];
                var next = Errors.Mapped(() => LinuxFs.Open(folder.Value, name, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open"), known);
                current.Dispose();
                current = next;
            }

            var parent = current;
            var file = Errors.Mapped(() => LinuxFs.Open(parent.Value, names[^1], Libc.O_RDWR | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open"), known);
            var raw = LinuxFs.StatRaw(file);
            if (!LinuxFs.TryGetId(file.Value, out id, out _)
                || (expectedId is { } wanted && id != wanted)
                || (expectedInode is { } inode && raw.Inode != inode)
                || LinuxFs.Describe(file).Kind != NodeKind.File)
            {
                file.Dispose();
                throw new FileSystemClientException<long>("The file is not the one that was asked for", FileSystemErrorCode.IdentityMismatch, known);
            }

            return file;
        }
        finally
        {
            current.Dispose();
        }
    }

    private void Finish(SafeFd file, Demand demand, OnDemandState state, CancellationToken cancellationToken)
    {
        var size = demand.ExpectedSize;
        var written = demand.Written;
        if (written != size)
        {
            throw new FileSystemClientException<long>($"The file did not arrive whole ({written} of {size} bytes)", FileSystemErrorCode.IntegrityFailure, id);
        }

        var hashes = LinuxFileRevision.ComputeHashes(file, id, cancellationToken);
        if (demand.Expected is { Sha1: { } sha1, Sha1Verified: true } && !hashes.Sha1.AsSpan().SequenceEqual(sha1.Span))
        {
            throw new FileSystemClientException<long>("The fetched file's SHA-1 differs from the Drive's", FileSystemErrorCode.IntegrityFailure, id);
        }

        var time = state.DriveTimeUtc;
        SetTime(file, time);
        OnDemandStore.Check(Libc.FSync(file.Value), "fsync", id);
        store.BeforeFetchEnds?.Invoke(id);

        lock (store.StateLockOf(id))
        {
            // The state as it is now, not as it was when the fetch began: "Keep" or "Free up space" chosen while the
            // content arrived stays chosen (it was written over with the marks the fetch began with).
            if (!OnDemandState.TryRead(file.Value, out var now))
            {
                throw new FileSystemClientException<long>("What DA Drive knows of the file cannot be read", FileSystemErrorCode.IntegrityFailure, id);
            }

            if (!now.IsPlaceholder || now.DriveTicks != state.DriveTicks)
            {
                // Nothing changes a file being fetched; should something have, its content is not said to be this.
                throw new FileSystemClientException<long>("The file changed while it was fetched", FileSystemErrorCode.SharingViolation, id);
            }

            // The content is here, whole and checked: in one step, so the mount never lets a program in before. A wish
            // to free its space that the fetch began with is done with (the file was opened since); one made while it
            // arrived is the newer word, and stays.
            var after = (now.Here() with { Free = now.Free && !state.Free }).InSyncAt(size, time);
            after.Write(file, id);
        }

        var stat = LinuxFs.Describe(file);
        var witness = store.ContentWitness;
        witness?.Saw(id, stat.Size, stat.LastWriteTimeUtc, hashes);
        if (store.LimitDownloads?.Invoke() == true &&
            witness?.RecordedContent(id, stat.Size, stat.LastWriteTimeUtc) is { } record && record.Sha256 == hashes.Sha256)
        {
            DownloadCache.NoteDownload(file, record.RecordedTicks);
            store.CacheChanged();
        }
        logger.LogInformation("A file of a folder with files on demand was fetched ({Size} bytes)", size);
    }

    /// <summary>
    /// A fetch that failed: the file is empty again, with the Drive's time and the state it had (and the marks it has
    /// now: they may have been changed while it was fetched).
    /// </summary>
    private void Empty(SafeFd file, OnDemandState state)
    {
        try
        {
            lock (store.StateLockOf(id))
            {
                var back = OnDemandState.TryRead(file.Value, out var now) ? state with { Keep = now.Keep, Free = now.Free } : state;
                OnDemandStore.Check(Libc.FTruncate(file.Value, 0), "truncate", id);
                SetTime(file, state.DriveTimeUtc);
                back.Write(file, id);
            }
        }
        catch (Exception ex) when (ex is FileSystemClientException or LinuxIoException)
        {
            logger.LogWarning("A file whose fetch failed could not be emptied again: {ExceptionType}", ex.GetType().Name);
        }
    }

    private unsafe void SetTime(SafeFd file, DateTime time)
    {
        var times = stackalloc Libc.Timespec[2];
        times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
        times[1] = LinuxFs.ToTimespec(time);
        OnDemandStore.Check(Libc.FUtimeNs(file.Value, times), "futimens", id);
    }

    /// <summary>Writes the file's state again as it is: the watcher sees a change of attributes, and reports the file.</summary>
    private void Poke(SafeFd file)
    {
        lock (store.StateLockOf(id))
        {
            if (OnDemandState.TryRead(file.Value, out var now))
            {
                try
                {
                    now.Write(file, id);
                }
                catch (FileSystemClientException ex)
                {
                    logger.LogWarning("A fetched file's state could not be written again: {ExceptionType}", ex.GetType().Name);
                }
            }
        }
    }

    /// <summary>What the engine is given to fetch one file: the file, and a stream into it.</summary>
    private sealed class Demand(OnDemandStore store, SafeFd file, NodeInfo<long> given, OnDemandState state, Action<long> arrived) : IFileHydrationDemand<long>
    {
        private Into? _stream;

        public NodeInfo<long> FileInfo { get; private set; } = given;

        private long Id => FileInfo.Id;

        public bool ChecksumVerificationEnabled => true;

        public FileContentChecksum? Expected { get; private set; }

        public long ExpectedSize { get; private set; } = given.Size;

        public long Written => _stream?.Position ?? 0;

        public Stream GetHydrationStream(FileContentChecksum expectedChecksum)
        {
            if (_stream is not null)
            {
                throw new InvalidOperationException("Content can be written only once");
            }

            Expected = expectedChecksum;
            _stream = new Into(file, Id, ExpectedSize, arrived);

            return _stream;
        }

        /// <summary>
        /// The engine found the Drive's file to be of another size than it said (it was written whole, and checked by the
        /// engine's download): the placeholder takes that size, so that the engine does not take it for an edit.
        /// </summary>
        public NodeInfo<long> UpdateFileSize()
        {
            var size = _stream?.Length ?? ExpectedSize;
            ExpectedSize = size;
            lock (store.StateLockOf(Id))
            {
                // With the marks it has now: they may have been changed since the fetch began.
                var marked = OnDemandState.TryRead(file.Value, out var now) ? state with { Keep = now.Keep, Free = now.Free } : state;
                marked.Placeholder(size, state.DriveTimeUtc).Write(file, Id);
            }
            FileInfo = FileInfo.Copy().WithSize(size);

            return FileInfo;
        }

        public void ThrowIfInsufficientLocalFreeSpace() => OnDemandStore.ThrowIfNoRoom(file, ExpectedSize, Id);
    }

    /// <summary>
    /// The stream the engine writes a file's content into: from the start, in order, and never more than the file's
    /// size (more is refused as a broken download, as on Windows). Its length may be made shorter, should the download be.
    /// </summary>
    private sealed class Into(SafeFd file, long id, long size, Action<long> arrived) : Stream
    {
        private readonly FdStream _inner = new(file, writable: true, id) { WriteLimit = size, Room = DiskReserve.Spare };
        private long _length = size;
        private long _position;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ThrowIfPastEnd(buffer.Length);
            _inner.Write(buffer);
            Advance(buffer.Length);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfPastEnd(buffer.Length);
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Advance(buffer.Length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void ThrowIfPastEnd(int count)
        {
            if (_position + count > _length)
            {
                throw new FileSystemClientException<long>("More arrived than the file holds", FileSystemErrorCode.IntegrityFailure, id);
            }
        }

        private void Advance(int count)
        {
            _position += count;
            arrived(_position);
        }

        public override void SetLength(long value)
        {
            if (value > _length || value < _position)
            {
                throw new NotSupportedException();
            }

            _length = value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            // The file is the fetch's, not the stream's: it stays open for the checks that follow.
            base.Dispose(disposing);
        }
    }
}
