// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>
/// The activity list's lines of what the user started: uploads, downloads and the like from the Drive page. The list told
/// of the sync folders' work alone, so a folder uploaded from the Drive page left no trace in it (the owner, 2026-12-26).
/// </summary>
/// <remarks>
/// One line for a transfer, a whole folder's too: a line for each of its files would push everything else out of the list.
/// Kept apart from the sync folders' lines, which are looked through by their folder, and from the Drive page's own list,
/// which the user clears.
/// </remarks>
public sealed partial class DADriveService
{
    /// <summary>The most lines of transfers that are over: the newest are kept.</summary>
    internal const int MaxTransferLines = 100;

    /// <summary>The longest a place on the Drive is said; of a longer one, its end.</summary>
    private const int MostPlaceShown = 300;

    /// <summary>The lines, by their transfer. Under <see cref="_lock"/>.</summary>
    private readonly Dictionary<int, TransferLine> _transferLines = [];

    /// <summary>The account the transfers listed are of. Under <see cref="_lock"/>.</summary>
    private string? _transfersOf;

    /// <summary>What the activity list says of a transfer, known when it starts.</summary>
    /// <param name="Here">The folder of this computer it is from or goes into; null where there is none to name.</param>
    /// <param name="Place">Where on the Drive the other end is, as the Drive page shows it; null where that is not known.</param>
    /// <param name="There">What to call the other end, where it is no folder of the Drive.</param>
    /// <param name="Done">What to say when it ended well and has nothing to say itself, where "Uploaded" or "Downloaded" would not say it.</param>
    internal sealed record TransferActivity(string? Here, DrivePlace? Place, string? There = null, string? Done = null, bool NewVersion = false);

    /// <param name="leftUtc">When an earlier run of DA Drive last wrote it down; null for a transfer of this run.</param>
    private sealed class TransferLine(TransferActivity activity, TransferInfo transfer, IReadOnlyList<string> archives, DateTime? leftUtc = null)
    {
        private DateTime _updatedUtc = leftUtc ?? DateTime.UtcNow;

        /// <summary>An earlier run of DA Drive left it: a folder upload that was not done.</summary>
        public bool FromBefore { get; } = leftUtc is not null;

        public TransferInfo Last { get; private set; } = transfer;

        /// <summary>The archives with a code of their own that it reads or writes in.</summary>
        public IReadOnlyList<string> Archives { get; } = archives;

        public bool IsOver => Last.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting);

        public void Update(TransferInfo transfer)
        {
            // One that is over keeps the time it ended: what is added to it later (that it can be resumed) is no news.
            if (transfer.Status != Last.Status || !IsOver)
            {
                _updatedUtc = DateTime.UtcNow;
            }

            Last = transfer;
        }

        public ActivityInfo ToInfo() => new(
            0,
            Last.Name,
            string.Empty,
            Last.Direction,
            Last.Status,
            Last.Progress,
            Last.File?.TotalBytes,
            Last.Error,
            _updatedUtc,
            NewVersion: activity.NewVersion,
            Transfer: new ActivityTransferInfo(activity.Here, activity.There ?? PlaceText(activity.Place), Said(), Last.Status == ActivityStatus.InProgress ? Last.File : null, Last.Folder));

        private string? Said() => Last.Status switch
        {
            ActivityStatus.Done => Last.Outcome ?? activity.Done,
            ActivityStatus.InProgress when Last.Pause is PauseState.Paused or PauseState.Resuming => "Paused",
            ActivityStatus.InProgress => Last.Doing,
            _ => null,
        };
    }

    private static string PlaceText(DrivePlace? place) => place?.Shown switch
    {
        null or "" => "Drive",
        { Length: > MostPlaceShown } shown => "Drive: …" + shown[^MostPlaceShown..],
        var shown => "Drive: " + shown,
    };

    /// <summary>
    /// What the activity list shows: the sync folders' lines and those of transfers that have begun, the newest first.
    /// Those under way are on top, in the order they were started: by when they were last heard of, two of them changed
    /// places several times a second. Called under <see cref="_lock"/>.
    /// </summary>
    /// <param name="hidden">The sync folders whose lines are not shown: archives whose own code is not here.</param>
    private List<ActivityInfo> ActivityToShow(HashSet<int> hidden)
    {
        var lines = _activity.Where(line => !hidden.Contains(line.FolderId)).ToList();
        var started = _transferLines
            .Where(line => line.Value.Last.Status != ActivityStatus.Waiting && line.Value.Archives.All(IsArchiveOpenHere))
            .OrderByDescending(line => line.Key)
            .Select(line => line.Value)
            .ToLookup(line => line.IsOver, line => line.ToInfo());

        // The sync folders' lines are in this order already: sorted only when there is something to put between them.
        var over = started[true].Any() ? lines.Concat(started[true]).OrderByDescending(line => line.UpdatedUtc) : lines.AsEnumerable();

        return [.. started[false], .. over];
    }

    /// <summary>
    /// The archives with a code of their own among the folders on the way down to a place: a line about one is shown
    /// only while its key is here, as its sync lines are. Called under <see cref="_lock"/>.
    /// </summary>
    private IReadOnlyList<string> OwnCodeArchivesIn(DrivePlace? place) =>
        [.. (place?.Folders ?? []).OfType<string>().Where(id => _unlocked.ContainsKey(id) || _folders.Folders.Any(f => f.RemoteFolderId == id && f.Archive is { OwnCode: true }))];

    private bool IsArchiveOpenHere(string id) => _encrypted.ContainsKey(id) || _unlocked.ContainsKey(id);

    /// <summary>
    /// Nothing more goes to or comes from the account the transfers are of, and nothing is told of them. Asked to stop
    /// without running what a stop sets off here, under the lock: a download's tidy-up on a share that no longer answers.
    /// Called under <see cref="_lock"/>.
    /// </summary>
    private void ForgetTransfers()
    {
        _transferLines.Clear();
        _transfers.Clear();
        _folderDownloads.Clear();
        ForgetUploads([.. _folderUploads.Values]);
        _folderUploads.Clear();
        foreach (var cancel in _transferCancels.Values)
        {
            StopTransfer(cancel);
        }
    }

    private void TrimTransferLines()
    {
        foreach (var old in _transferLines.Where(line => line.Value.IsOver).OrderByDescending(line => line.Key).Skip(MaxTransferLines).ToList())
        {
            _transferLines.Remove(old.Key);
        }
    }
}
