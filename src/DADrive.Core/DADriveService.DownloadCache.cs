// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Configuration;
using DADrive.Core.OnDemand;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    private async Task MonitorDownloadCachesAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (_settings.CacheGiB == 0) continue;
                int[] folders;
                lock (_lock) folders = [.. _stores.Keys];
                foreach (var id in folders)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var freed = TrimDownloadCache(id, () => (long)_settings.CacheGiB << 30, token);
                        if (freed > 0) _logger.LogInformation("Freed {Bytes} bytes from downloads in folder {Id}", freed, id);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning("Could not check the download cache of folder {Id} ({Type})", id, ex.GetType().Name);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal long TrimDownloadCache(int id, Func<long> budgetBytes, CancellationToken token)
    {
        SyncFolder? folder;
        OnDemandStore? store;
        lock (_lock)
        {
            folder = _folders.Folders.FirstOrDefault(f => f.Id == id && f.OnDemand && f.Removing is null);
            if (folder is null || !_stores.TryGetValue(id, out store)) return 0;
        }

        var budget = budgetBytes();
        return DownloadCache.Trim(store, folder.LocalFolderId, budget, Current, token);

        bool Current()
        {
            lock (_lock)
            {
                return !token.IsCancellationRequested && _backendReady && _otherAccount is null &&
                    _settings.CacheGiB > 0 && budget == budgetBytes() && store.IsConnected &&
                    _mounts.GetValueOrDefault(id)?.Status == MountStatus.Mounted &&
                    _stores.GetValueOrDefault(id) == store && _folders.Folders.Contains(folder) &&
                    FolderStatusOf(folder) == FolderStatus.UpToDate;
            }
        }
    }
}
