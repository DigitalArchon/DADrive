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
    /// <summary>How many of the folders a check could not read are named in the state; the rest are counted.</summary>
    private const int NotCheckedListed = 10;

    /// <summary>How often a running check tells the app how far it has got.</summary>
    private static readonly TimeSpan DriveCheckReportEvery = TimeSpan.FromMilliseconds(500);

    /// <summary>How long the check waits for the next item of a folder before it gives the folder up (for now).</summary>
    internal TimeSpan DriveCheckStallLimit { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Where each held item is and whether it is a folder, as learnt while checking (kept with the held items).</summary>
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

    /// <summary>Why an item is held, as a code for the app, from the reason Proton's code gave.</summary>
    private static string HeldCode(string reason) =>
        reason.Contains("older than one seen before", StringComparison.Ordinal) ? "rolled-back"
        : reason.Contains("could not be verified", StringComparison.Ordinal) ? "unverified"
        : "unreadable";

    /// <summary>What is wrong with a held item, in words for the user, from the reason Proton's code gave.</summary>
    private static string DescribeHeld(string reason) => HeldCode(reason) switch
    {
        "rolled-back" when reason.Contains("signed details are gone", StringComparison.Ordinal) =>
            "The details signed with each version of it (its time, its size and its checksum) are missing or cannot be read, and DA Drive has seen them for this file before. Without them nothing says which version this is: a server could pass an earlier version off as the current one by taking them away. No Proton app uploads a version without them.",
        "rolled-back" => reason.Contains("its name", StringComparison.Ordinal)
            ? "Its name on the Drive is older than one DA Drive has seen for it: an earlier name has been put back. Only the server can do that without a new signature."
            : "Its version on the Drive is older than one DA Drive has seen for it: an earlier version has been put back as the current one. If you did that yourself (restoring an old version on the web), this is expected: say so with \"I put it back\", and that version is synced here as the current one. If you did not, the server did it: leave it held.",
        "unverified" => "It is not signed by any of your keys. Either it was not made by you, or it is old: signed with a key you no longer have, or made before Proton signed everything.",
        _ => "It could not be decrypted.",
    };

    /// <summary>Forgets the check and what it learnt (signing out). Called under the lock.</summary>
    private void ForgetDriveCheck()
    {
        _driveCheck?.Cancel();
        _driveCheck = null;
        _driveCheckInfo = null;
        _heldPlaces.Clear();
    }

    /// <summary>
    /// A held item as the app shows it. Why it is held goes as a code with DA Drive's own words: the reason Proton's code
    /// gave carries the item's ID, which the server chooses, so it is never shown.
    /// </summary>
    private HeldDriveItemInfo DescribeHeldItem(HeldDriveItem item)
    {
        var place = _heldPlaces.TryGetValue(item.Id, out var known) ? known : ((string Location, bool IsFolder)?)null;
        var acceptable = item.Acceptable is { Count: > 0 } && item.SaidGoneUtc is null;
        var problem = acceptable ? $"{DescribeHeld(item.Reason)} {AcceptableNote}" : DescribeHeld(item.Reason);

        if (item.SaidGoneUtc is not null)
        {
            problem += $" {Backend.ProtonAccount.HeldDriveItems.SaidGoneNote}";
        }

        return new HeldDriveItemInfo(
            item.Id,
            HeldCode(item.Reason),
            item.SinceUtc,
            problem,
            place?.Location,
            place?.IsFolder,
            Backend.ProtonAccount.HeldDriveItems.IsEarlierVersion(item.Reason) || acceptable);
    }

    /// <summary>Said of a held item the user may accept as it is.</summary>
    internal const string AcceptableNote =
        "If you know where it came from, you can use it anyway: it is taken exactly as it is now, and if anything in it changes on the Drive without your keys, it is held again. What you put into it afterwards (a new version of a file, or files in a folder) is encrypted with its keys: if the server made them, the server can read that. If you do not know it, leave it held.";

    /// <summary>The most folders one check reads, and the longest path it follows: far beyond any real Drive.</summary>
    private const int DriveCheckMostFolders = 2_000_000;

    private const int DriveCheckLongestPath = 32_768;

    /// <summary>
    /// The most items one folder is read for, and the most held items whose place is kept: far beyond any real folder.
    /// The cap on folders is looked at between folders only, and a server that sends one folder's items without end
    /// (unreadable ones need no signature) kept the check reading, and its lists growing, as long as they came.
    /// </summary>
    internal int DriveCheckMostInOneFolder { get; set; } = 1_000_000;

    private const int DriveCheckMostHeldPlaces = 100_000;

    private static string FoldersSaid(int folders) => folders == 1 ? "1 folder" : $"{folders:N0} folders";

    /// <summary>A folder holds more items than the check reads in one folder: the check stops there.</summary>
    private sealed class DriveCheckFolderTooLargeException : Exception
    {
    }

    private async Task RunDriveCheckAsync(IDriveBrowser browser, string root, CancellationTokenSource check)
    {
        var folders = 0;
        var items = 0;
        var finished = false;
        string? problem = null;
        List<string>? notChecked = null;
        var reported = Stopwatch.GetTimestamp();
        var queue = new Queue<(string Id, string Path)>([(root, "My files")]);
        var failed = new List<(string Id, string Path)>();

        try
        {
            // Every folder once; then those that failed once more (Proton may have been busy), and what is below them.
            for (var round = 0; round < 2; round++)
            {
                while (queue.TryDequeue(out var folder))
                {
                    // A Drive that never ends (a server can serve a tree without end) is not read until memory runs out.
                    if (folders >= DriveCheckMostFolders || queue.Count > DriveCheckMostFolders || folder.Path.Length > DriveCheckLongestPath)
                    {
                        _logger.LogWarning("The check of the Drive stopped: more folders, or deeper ones, than are checked in one go");
                        problem = $"Stopped after {FoldersSaid(folders)}: the Drive holds more folders, or deeper ones, than DA Drive checks in one go. What was read so far was checked.";

                        return;
                    }

                    try
                    {
                        await ReadFolderAsync(folder).ConfigureAwait(false);
                        folders++;
                        ReportNowAndThen();
                    }
                    catch (DriveCheckFolderTooLargeException)
                    {
                        _logger.LogWarning("The check of the Drive stopped: one folder holds more items than are checked in one go");
                        problem = $"Stopped after {FoldersSaid(folders)}: a folder on the Drive holds more items than DA Drive checks in one ({folder.Path}). What was read so far was checked.";

                        return;
                    }
                    catch (FileSystemClientException<string> ex) when (folder.Id == root && ex.InnerException is CryptographicException cause)
                    {
                        // Proton's client says only "Unknown"; the reason is underneath. Nothing can be read below the top.
                        _logger.LogWarning("The check of the Drive stopped: \"My files\" could not be read or verified");
                        problem = $"Stopped: \"My files\" could not be read or verified, so nothing in it could be checked ({Failures.WhatFailed(cause)}).";

                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !check.IsCancellationRequested)
                    {
                        _logger.LogWarning("A folder could not be checked ({ExceptionType}); it is tried again at the end", ex.GetType().Name);
                        failed.Add(folder);
                    }
                }

                if (round == 0)
                {
                    foreach (var folder in failed)
                    {
                        queue.Enqueue(folder);
                    }

                    failed.Clear();
                }
            }

            finished = true;
            if (failed.Count > 0)
            {
                notChecked = [.. failed.Select(f => f.Path)];
                problem = failed.Count == 1
                    ? "1 folder could not be read, even when tried again. The rest was checked."
                    : $"{failed.Count} folders could not be read, even when tried again. The rest was checked.";
            }
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            problem = "Stopped before the end.";
        }
        finally
        {
            lock (_lock)
            {
                // Not if it was forgotten meanwhile (signed out).
                if (_driveCheck == check)
                {
                    _driveCheck = null;
                    // The first few, and how many: a network drop during a check of a large Drive could otherwise make the
                    // state too large to send.
                    _driveCheckInfo = new DriveCheckInfo(false, folders, items, finished ? DateTime.UtcNow : _driveCheckInfo?.FinishedUtc, problem, notChecked is null ? null : [.. notChecked.Take(NotCheckedListed)], notChecked?.Count ?? 0);
                }
            }

            check.Dispose();
            OnChanged();
        }

        // Reads one folder item by item. It is given up on only if no item comes for a while (a large folder of old
        // items can take minutes, and that is fine); what it found counts only if it was read to the end.
        async Task ReadFolderAsync((string Id, string Path) folder)
        {
            // A reading of the whole Drive that changes nothing: not remembered by the Drive page.
            using var bulk = Encrypted.BulkListing.Begin();
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(check.Token);
            var enumerator = browser.EnumerateAsync(folder.Id, reading.Token).GetAsyncEnumerator(reading.Token);
            var counted = 0;
            var subfolders = new List<(string Id, string Path)>();
            var held = new List<(string Id, bool IsFolder)>();
            var stuck = false;

            try
            {
                while (true)
                {
                    bool more;
                    try
                    {
                        more = await enumerator.MoveNextAsync().AsTask().WaitAsync(DriveCheckStallLimit, check.Token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        stuck = true;
                        throw;
                    }

                    if (!more)
                    {
                        break;
                    }

                    var child = enumerator.Current;
                    counted++;
                    items++;
                    if (counted > DriveCheckMostInOneFolder)
                    {
                        throw new DriveCheckFolderTooLargeException();
                    }

                    if (child.Held)
                    {
                        held.Add((child.Id, child.IsFolder));
                    }
                    else if (child.IsFolder)
                    {
                        subfolders.Add((child.Id, $"{folder.Path}/{child.Name}"));
                    }

                    ReportNowAndThen();
                }
            }
            catch
            {
                items -= counted;
                throw;
            }
            finally
            {
                await reading.CancelAsync().ConfigureAwait(false);

                // A read stuck on the network is let go of, not waited for.
                if (!stuck && !check.IsCancellationRequested)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (held.Count > 0)
            {
                lock (_lock)
                {
                    foreach (var (id, isFolder) in held)
                    {
                        if (_heldPlaces.Count >= DriveCheckMostHeldPlaces && !_heldPlaces.ContainsKey(id))
                        {
                            // Where it is goes unsaid past this many: the item is held all the same.
                            break;
                        }

                        _heldPlaces[id] = (folder.Path, isFolder);
                    }
                }

                _safety?.Changed();
            }

            foreach (var subfolder in subfolders)
            {
                queue.Enqueue(subfolder);
            }
        }

        // Tells the app how far it has got, at most every so often.
        void ReportNowAndThen()
        {
            if (Stopwatch.GetElapsedTime(reported) < DriveCheckReportEvery)
            {
                return;
            }

            reported = Stopwatch.GetTimestamp();
            lock (_lock)
            {
                if (_driveCheck == check)
                {
                    _driveCheckInfo = new DriveCheckInfo(true, folders, items, _driveCheckInfo?.FinishedUtc, null);
                }
            }

            OnChanged();
        }
    }
}
