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

    private readonly HashSet<int> _checkingCaches = [];

    internal async Task<CacheUsageInfo> CheckCacheAsync(CacheRequest request, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        try
        {
            return await Task.Run(() => ScanCache(request.FolderId, () => (long)_settings.CacheGiB << 30,
                request.Trim, inventory: true, ct), ct).WaitAsync(ct).ConfigureAwait(false)
                ?? throw new ServiceException("Check space again when this folder is mounted, up to date and idle.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_stopping.IsCancellationRequested)
        {
            throw new ServiceException("Checking space took too long. Try again when the folder is idle.");
        }
    }

    internal long TrimDownloadCache(int id, Func<long> budgetBytes, CancellationToken token) =>
        ScanCache(id, budgetBytes, trim: true, inventory: false, token)?.FreedBytes ?? 0;

    private CacheUsageInfo? ScanCache(int id, Func<long> budgetBytes, bool trim, bool inventory, CancellationToken token)
    {
        SyncFolder? folder;
        OnDemandStore? store;
        lock (_lock)
        {
            folder = _folders.Folders.FirstOrDefault(f => f.Id == id && f.OnDemand && f.Removing is null);
            if (folder is null || !_stores.TryGetValue(id, out store) || !_checkingCaches.Add(id)) return null;
        }

        long budget;
        try
        {
            budget = budgetBytes();
            if (trim && budget <= 0) return null;
            var usage = DownloadCache.Scan(store, folder.LocalFolderId, trim ? budget : null, Current, token, inventory);
            if (usage is null || (inventory && !Current())) return null;
            return new(usage.Local, usage.Kept, usage.Online, usage.Managed, budget, usage.Freed, usage.Partial);
        }
        finally
        {
            lock (_lock) _checkingCaches.Remove(id);
        }

        bool Current()
        {
            lock (_lock)
            {
                return !token.IsCancellationRequested && _backendReady && _otherAccount is null &&
                    (!trim || _settings.CacheGiB > 0) && budget == budgetBytes() && store.IsConnected &&
                    _mounts.GetValueOrDefault(id)?.Status == MountStatus.Mounted &&
                    _stores.GetValueOrDefault(id) == store && _folders.Folders.Contains(folder) &&
                    FolderStatusOf(folder) == FolderStatus.UpToDate;
            }
        }
    }
}
