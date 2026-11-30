// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using DADrive.Core.Backend;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>Checking the whole Drive: every item read the way syncing reads it, without syncing anything.</summary>
public sealed partial class DADriveService
{
    /// <summary>How often a running check tells the app how far it has got.</summary>
    private static readonly TimeSpan DriveCheckReportEvery = TimeSpan.FromMilliseconds(500);

    /// <summary>Where each held item is and whether it is a folder, as learnt while checking (in memory only).</summary>
    private readonly Dictionary<string, (string Location, bool IsFolder)> _heldPlaces = [];

    private CancellationTokenSource? _driveCheck;
    private DriveCheckInfo? _driveCheckInfo;

    /// <summary>
    /// Starts reading every folder and item on the Drive, one folder at a time, and returns at once. Each item goes
    /// through the same checks as when syncing, so one that cannot be decrypted or verified is held, and the state lists
    /// it with the folder it is in. Nothing is synced, downloaded or changed. Meant to be run before syncing an older
    /// account, whose early items may not pass DA Drive's checks.
    /// </summary>
    public void StartDriveCheck()
    {
        var browser = Browser();
        var root = DriveRoot();

        CancellationTokenSource check;
        lock (_lock)
        {
            if (_driveCheck is not null)
            {
                return;
            }

            check = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            _driveCheck = check;
            _driveCheckInfo = new DriveCheckInfo(true, 0, 0, _driveCheckInfo?.FinishedUtc, null);
        }

        OnChanged();
        _ = Task.Run(() => RunDriveCheckAsync(browser, root, check));
    }

    /// <summary>Stops a running check; it ends within one folder's reading.</summary>
    public void StopDriveCheck()
    {
        lock (_lock)
        {
            _driveCheck?.Cancel();
        }
    }

    /// <summary>What is wrong with a held item, in words for the user, from the reason Proton's code gave.</summary>
    private static string DescribeHeld(string reason) => reason.Contains("could not be verified", StringComparison.Ordinal)
        ? "It is not signed by any of your keys. Either it was not made by you, or it is old: signed with a key you no longer have, or made before Proton signed everything."
        : "It could not be decrypted.";

    /// <summary>Forgets the check and what it learnt (signing out). Called under the lock.</summary>
    private void ForgetDriveCheck()
    {
        _driveCheck?.Cancel();
        _driveCheck = null;
        _driveCheckInfo = null;
        _heldPlaces.Clear();
    }

    private HeldDriveItemInfo DescribeHeldItem(HeldDriveItem item)
    {
        var place = _heldPlaces.TryGetValue(item.Id, out var known) ? known : ((string Location, bool IsFolder)?)null;

        return new HeldDriveItemInfo(item.Id, item.Reason, item.SinceUtc, DescribeHeld(item.Reason), place?.Location, place?.IsFolder);
    }

    private async Task RunDriveCheckAsync(IDriveBrowser browser, string root, CancellationTokenSource check)
    {
        var folders = 0;
        var items = 0;
        var finished = false;
        string? problem = null;
        var reported = Stopwatch.GetTimestamp();
        var queue = new Queue<(string Id, string Path)>([(root, "My files")]);
        var at = "My files";

        try
        {
            while (queue.TryDequeue(out var folder))
            {
                at = folder.Path;
                var children = await browser.ListAsync(folder.Id, check.Token).WaitAsync(BrowserCallLimit, check.Token).ConfigureAwait(false);
                folders++;

                foreach (var child in children)
                {
                    items++;
                    if (child.Held)
                    {
                        lock (_lock)
                        {
                            _heldPlaces[child.Id] = (folder.Path, child.IsFolder);
                        }
                    }
                    else if (child.IsFolder)
                    {
                        queue.Enqueue((child.Id, $"{folder.Path}/{child.Name}"));
                    }
                }

                if (Stopwatch.GetElapsedTime(reported) >= DriveCheckReportEvery)
                {
                    reported = Stopwatch.GetTimestamp();
                    Report(running: true);
                }
            }

            finished = true;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            problem = "Stopped before the end.";
        }
        catch (TimeoutException)
        {
            problem = "Stopped: the Drive did not answer in time.";
        }
        catch (FileSystemClientException<string> ex) when (ex.InnerException is CryptographicException cause)
        {
            // Proton's client says only "Unknown"; the reason is underneath. (A folder below the top that fails is held and
            // never listed, so in practice this is "My files" itself.)
            _logger.LogWarning("The check of the Drive stopped: a folder could not be read or verified");
            problem = $"Stopped: \"{at}\" could not be read or verified, so nothing in it could be checked ({cause.Message}).";
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The check of the Drive stopped: {ExceptionType}", ex.GetType().Name);
            problem = $"Stopped: {ex.Message}";
        }

        lock (_lock)
        {
            // Not if it was forgotten meanwhile (signed out).
            if (_driveCheck == check)
            {
                _driveCheck = null;
                _driveCheckInfo = new DriveCheckInfo(false, folders, items, finished ? DateTime.UtcNow : _driveCheckInfo?.FinishedUtc, problem);
            }
        }

        check.Dispose();
        OnChanged();

        void Report(bool running)
        {
            lock (_lock)
            {
                if (_driveCheck == check)
                {
                    _driveCheckInfo = new DriveCheckInfo(running, folders, items, _driveCheckInfo?.FinishedUtc, null);
                }
            }

            OnChanged();
        }
    }
}
