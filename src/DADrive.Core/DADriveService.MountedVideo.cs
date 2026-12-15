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

namespace DADrive.Core;

public sealed partial class DADriveService
{
    // Includes opens still checking their manifests. One reader retains at most three 4 MiB blocks.
    private readonly SemaphoreSlim _videoSlots = new(8, 8);

    private async Task<MountedVideo?> OpenMountedVideoAsync(IDriveBackend session, SyncFolder folder, MountOpen open, ulong inode, CancellationToken token)
    {
        var videoName = Path.GetExtension(open.Path).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv" or ".webm" or ".ts";
        if (open.Path.Split('/').Any(part => part is "" or "." or "..")) throw new IOException();

        var folderId = folder.Id;
        OnDemandStore store;
        FolderSync engine;
        lock (_lock)
        {
            if (!_stores.TryGetValue(folderId, out store!) || !_engines.TryGetValue(folderId, out engine!)) return null;
        }
        if (!Connected() || session.Browser is not ProtonDriveBrowser browser) return null;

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
                    state.DriveSize is not > 4194304 || !state.IsInSyncAt(state.DriveSize.Value, state.DriveTimeUtc)) return null;
            }

            var size = state.DriveSize.Value;
            var mapped = await engine.SyncedRevisionAsync(stat.Id, size, state.DriveTimeUtc, token).ConfigureAwait(false);
            if (mapped is not { } identity) return null;
            var item = IdKey.Of(identity.Id);
            var version = IdKey.Of(identity.Revision);

            bool Current()
            {
                if (!Connected() || LinuxFs.ChangeTime(file.Value) != changed || store.IsFetching(stat.Id)
                    || store.IsBeingWritten(stat.Id) || session.HeldItems.Any(h => h.Id == identity.Id)) return false;

                // Only full hydration can honour a recorded SHA-256 or record one after acceptance.
                return GateRecords(folderId)?.CanStream(item, version) ?? true;
            }

            if (!Current()) return null;
            reserved = _videoSlots.Wait(0, token);
            if (!reserved) throw new IOException("Too many streamed files are open.");
            reader = await browser.OpenMountedVideoAsync(identity.Id, identity.Revision, size, token).ConfigureAwait(false);
            if (reader is null) return null;
            var cache = _settings.SealedCache && _vault is { } vault ? new SealedCache(vault, session.AccountId, "blocks", 128, () => _settings.SealedCache && _backend == session) : null;
            var first = reader.OpenFile(cache, $"{item}/{version}");
            // Other programs can start directly at the end of an archive, without reading its header.
            if (videoName) first = await reader.ReadAsync(0, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (first.Size != size || !Current()) throw new IOException();

            var video = new MountedVideo(open, reader, first, Current, Release);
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
    }
}
