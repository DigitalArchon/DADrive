// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Core.OnDemand;
using DADrive.Core.Records;
using DADrive.Core.Sync;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    // Includes opens still checking their manifests. One reader retains at most three 4 MiB blocks.
    private const int VideoSlots = 8;
    private readonly SemaphoreSlim _videoSlots = new(VideoSlots, VideoSlots);

    private bool ReleaseIdleVideoBlocks(TimeSpan idle)
    {
        if (_videoSlots.CurrentCount == VideoSlots) return false;
        MountKeeper[] mounts;
        lock (_lock) mounts = [.. _mounts.Values];
        var released = false;
        foreach (var mount in mounts) released |= mount.ReleaseIdleBlocks(idle);
        return released;
    }

    /// <summary>How long a video on a mount waits for a part of it: <see cref="MountedVideo.Limit"/> unless a test gives another.</summary>
    private TimeSpan StreamLimit => _folderOptions.StreamLimit ?? MountedVideo.Limit;

    /// <summary>
    /// Whether a stream was refused because the file's manifest came whole and in order, and its signature did not verify
    /// by Proton's own check (the one every download makes): a download would be refused too, so nothing is fetched. The
    /// words are those of DA Drive's patch of Proton's SDK (sdk-0015); should they change, the video is downloaded and
    /// refused by that download's own check, which is slower, not less safe.
    /// </summary>
    private static bool IsRefusedManifest(Exception ex) =>
        ex is Proton.Drive.Sdk.Nodes.Download.DataIntegrityException { Message: "Invalid media manifest" };

    /// <summary>Whether a file is a video by its name: the kinds the player takes, and what is streamed on a mount.</summary>
    internal static bool IsVideoName(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv" or ".webm" or ".ts";

    private async Task<MountedVideo?> OpenMountedVideoAsync(IDriveBackend session, SyncFolder folder, MountOpen open, ulong inode, CancellationToken token)
    {
        if (open.Path.Split('/').Any(part => part is "" or "." or "..")) throw new IOException();

        // Only a video is read from the Drive in parts; any other file is downloaded when it is opened, as it was before
        // there were streams. Streaming every large file made a program that opens many at once, or maps one, fail where
        // it had worked (review of 15 December).
        if (!IsVideoName(open.Path)) return null;

        var folderId = folder.Id;
        OnDemandStore store;
        FolderSync engine;
        lock (_lock)
        {
            if (!_stores.TryGetValue(folderId, out store!) || !_engines.TryGetValue(folderId, out engine!)) return NotStreamed("its folder is not syncing");
        }
        if (!Connected() || session.Browser is not ProtonDriveBrowser browser) return NotStreamed("its folder is not connected to the Drive just now");

        bool Connected()
        {
            lock (_lock)
            {
                return _backend == session && _backendReady && _otherAccount is null && !_stopping.IsCancellationRequested
                    && !SyncWaits && RecordsWaitOf(folder) is null && !_recordsLearning.Contains(folderId)
                    && _folders.AccountId == session.AccountId && store.IsConnected
                    && _stores.GetValueOrDefault(folderId) == store && _engines.GetValueOrDefault(folderId) == engine
                    && _folders.Folders.Any(f => f.Id == folderId && f.OnDemand && !f.Paused && !f.Encrypted && f.Removing is null);
            }
        }

        using var parent = OpenInStore(store.StorePath, Path.GetDirectoryName(Path.Combine(store.StorePath, open.Path))!, folder);
        var file = LinuxFs.Open(parent.Value, Path.GetFileName(open.Path), Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open");
        VideoReader? reader = null;
        var reserved = false;
        var handedOver = false;
        try
        {
            var changed = LinuxFs.ChangeTime(file.Value);
            var stat = LinuxFs.Describe(file);
            if (LinuxFs.StatRaw(file).Inode != inode || stat.Device != LinuxFs.StatRaw(parent).Device ||
                stat is not { Kind: NodeKind.File, MountRoot: false, LinkCount: 1 }) throw new IOException();

            OnDemandState state;
            lock (store.StateLockOf(stat.Id))
            {
                if (stat.Size != 0 || !OnDemandState.TryRead(file.Value, out state) || state.Keep ||
                    state.DriveSize is not > 4194304 || !state.IsInSyncAt(state.DriveSize.Value, state.DriveTimeUtc)) return NotStreamed("it is here, small, or not in sync");
            }

            var size = state.DriveSize.Value;
            var mapped = await engine.SyncedRevisionAsync(stat.Id, size, state.DriveTimeUtc, token).ConfigureAwait(false);
            if (mapped is not { } identity) return NotStreamed("the sync engine has no version of it synced at this size and time");
            var item = IdKey.Of(identity.Id);
            var version = IdKey.Of(identity.Revision);

            bool Current()
            {
                NoteVideoRead();

                return WhyNotCurrent() is null;
            }

            string? WhyNotCurrent()
            {
                if (!Connected()) return "its folder is not connected to the Drive just now";
                if (LinuxFs.ChangeTime(file.Value) != changed) return "it changed";
                if (store.IsFetching(stat.Id) || store.IsBeingWritten(stat.Id)) return "it is being fetched or written";
                if (session.HeldItems.Any(h => h.Id == identity.Id)) return "it is held";

                // Only full hydration can honour a recorded SHA-256 or record one after acceptance.
                return GateRecords(folderId)?.CanStream(item, version) == false
                    ? "change records are on, and what they hold of it is checked against the whole file" : null;
            }

            NoteVideoRead();
            if (WhyNotCurrent() is { } why) return NotStreamed(why);
            // No stream free: downloaded like any other file, not refused. (A video editor loading its clips.)
            reserved = _videoSlots.Wait(0, token);
            if (!reserved) return NotStreamed("every stream is in use");
            try
            {
                reader = await browser.OpenMountedVideoAsync(identity.Id, identity.Revision, size, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && !IsRefusedManifest(ex))
            {
                // A stream rests on answers Proton's own apps never ask for, and that Proton's API does not promise: the
                // signed block list in the file's listing (optional there), in order, a page of 150 at a time. Any other
                // answer (or the file changed meanwhile) leaves the video to be downloaded whole when it is opened, as
                // every file was before there were streams, and verified as every download is: it failed to open, where
                // the release had downloaded it (showstopper review of 17 December). Only a manifest that came whole
                // and in order, and whose signature does not verify, still fails before anything is fetched.
                _logger.LogWarning("A video on a mount could not be streamed, so it is downloaded whole: {ExceptionType}", ex.GetType().Name);
                return null;
            }

            if (reader is null) return NotStreamed("the Drive's size or checksum of it is not what was synced");
            var cache = _settings.SealedCache && _vault is { } vault ? new SealedCache(vault, session.AccountId, "blocks", 128, () => _settings.SealedCache && _backend == session) : null;
            reader.OpenFile(cache, $"{item}/{version}");
            var first = await reader.ReadAsync(0, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (first.Size != size || !Current()) throw new IOException();

            // .ts also names TypeScript and translation files. Only a format mismatch falls
            // back to a normal download. An error verifying the first block still fails the open.
            if (open.Path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && !VideoReader.IsTransportStream(first.Bytes)) return NotStreamed("it is not a video stream");

            var video = new MountedVideo(open, reader, first, Current, Release, StreamLimit);
            handedOver = true;
            return video;
        }
        finally
        {
            if (!handedOver)
            {
                reader?.Close();
                Release();
            }
        }

        void Release()
        {
            file.Dispose();
            if (reserved) _videoSlots.Release();
        }

        // Said, as downloading it whole is said: a video that never streams is otherwise seen only as a slow start.
        MountedVideo? NotStreamed(string why)
        {
            _logger.LogInformation("A video on a mount is downloaded whole, not streamed: {Why}", why);

            return null;
        }
    }
}
