// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text.Json;
using DADrive.Core.Integrity;
using DADrive.Sync.Safety;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Configuration;

/// <summary>A file found damaged in a sync folder, waiting for the user to choose Restore or Keep.</summary>
public sealed record DamagedFileRecord(int FolderId, long FileId, string Path, IntegrityProblem Problem, DateTime FoundUtc, long? SavedOverBy = null);

/// <summary>An item on the Drive that could not be read or verified and is held, with where it is when that is known.</summary>
public sealed record HeldItemRecord(
    string Id,
    string? ParentId,
    string Reason,
    DateTime SinceUtc,
    string? Location = null,
    bool? IsFolder = null,
    DateTime? SaidGoneUtc = null,
    IReadOnlyList<UnverifiedPartRecord>? Acceptable = null);

/// <summary>A part of an item whose signature does not check out, by a fingerprint of what was signed in it.</summary>
public sealed record UnverifiedPartRecord(string Name, string Fingerprint);

/// <summary>A part of an item the user accepted as it is, although its signature does not check out.</summary>
public sealed record AcceptedPartRecord(string Id, string Name, string Fingerprint);

/// <summary>
/// Everything DA Drive holds for the user's answer, kept so that a restart never lets it through: removals held by the
/// removal gate, damaged files, and Drive items that could not be read or verified (with the account they belong to).
/// </summary>
public sealed record SafetyRecord
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;

    public RemovalGateState Removals { get; init; } = RemovalGateState.Empty;

    public IReadOnlyList<DamagedFileRecord> DamagedFiles { get; init; } = [];

    /// <summary>The account <see cref="HeldDriveItems"/> are on.</summary>
    public string? HeldItemsAccountId { get; init; }

    public IReadOnlyList<HeldItemRecord> HeldDriveItems { get; init; } = [];

    /// <summary>The parts of items, on the same account, that the user accepted as they are.</summary>
    public IReadOnlyList<AcceptedPartRecord> AcceptedParts { get; init; } = [];

    /// <summary>
    /// The sync folders whose files are all to be checked for damage again at their next start: those set up when the
    /// record before this one could not be read. Kept until that check has been made.
    /// </summary>
    public IReadOnlyList<int> RecheckContent { get; init; } = [];

    /// <summary>
    /// Whether this record is kept with a mark of being whole beside it (see <see cref="SafetyStore.EndedUnsaved"/>): a
    /// record written by an earlier version has none, and is not taken to be missing what it does not keep.
    /// </summary>
    public bool KeepsSavedMark { get; init; }
}

/// <summary>
/// Keeps the <see cref="SafetyRecord"/> in a file readable only by the user. A change is saved a moment later, in the
/// background, one save at a time; stopping saves what is left, waiting a few seconds at most.
/// </summary>
/// <remarks>
/// The file holds IDs and the names of held items, as the sync engine's own records do, so like them it is not
/// encrypted: it has to work without the keyring too, as letting removals through is the greater harm.
/// </remarks>
internal sealed class SafetyStore : IAsyncDisposable
{
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(5);

    private readonly string _path;
    private readonly Func<SafetyRecord> _snapshot;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private bool _dirty;
    private bool _saveScheduled;

    /// <param name="snapshot">What to save, taken when the save happens.</param>
    /// <param name="saveDelay">How long after a change it is saved; a second if not given (tests shorten it).</param>
    /// <param name="spareMark">
    /// Where a second mark of a change not saved is kept, on another disk than the record (the runtime folder): a disk
    /// that will not take the record will not take a mark beside it either (review of 2e7d00a, finding 4).
    /// </param>
    public SafetyStore(string path, Func<SafetyRecord> snapshot, ILogger logger, TimeSpan? saveDelay = null, string? spareMark = null)
    {
        _path = path;
        _snapshot = snapshot;
        _logger = logger;
        SaveDelay = saveDelay ?? TimeSpan.FromSeconds(1);
        _marks = spareMark is null ? [UnsavedMarker(path)] : [UnsavedMarker(path), spareMark];
    }

    private readonly string[] _marks;

    private static string UnsavedMarker(string path) => path + ".unsaved";

    /// <summary>
    /// The mark of a record that holds every change: made after a save with nothing changed since, taken away at the
    /// first change after it. Taking a file away needs no room, so this is done where the marks of a change not saved
    /// cannot be made (a full disk): a start that finds no such mark beside a record that keeps one does not know what
    /// was held. The runtime folder's mark goes at a reboot or a logout; a disk with room again by then let the older
    /// record be taken up as whole (review of c844157, finding 4).
    /// </summary>
    private static string SavedMark(string path) => path + ".saved";

    /// <summary>
    /// Whether the last run ended with a change to the record not saved: killed, a crash or a power cut before a save, or
    /// a save that failed (a full disk, a folder that could not be written), which is only tried again. The record may
    /// then hold less than was held, so what was held is not known, as for a damaged record (security review of 18
    /// December). The mark is made at a change and taken away once the record is saved with nothing changed since; either
    /// of its two places says so.
    /// </summary>
    public static bool EndedUnsaved(string path, string? spareMark = null, bool keepsSavedMark = false) =>
        File.Exists(UnsavedMarker(path)) || (spareMark is not null && File.Exists(spareMark))
        || (keepsSavedMark && !File.Exists(SavedMark(path)));

    /// <summary>
    /// Whether the record could be saved now. One that cannot (a full disk, a folder that cannot be written) loses what is
    /// held at a restart: nothing held since the last save can be kept, nor can the mark that says so beside it.
    /// </summary>
    public static bool CanSave(string path) => JsonFile.CanWrite(path);

    /// <summary>
    /// Makes or takes away the mark of a change not saved, in each of its places, and takes away or makes the mark of a
    /// whole record (<see cref="SavedMark"/>). Called holding <see cref="_lock"/>.
    /// </summary>
    private void MarkUnsaved(bool unsaved)
    {
        if (unsaved)
        {
            try
            {
                File.Delete(SavedMark(_path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The mark of a whole record could not be taken away ({ExceptionType})", ex.GetType().Name);
            }
        }

        foreach (var mark in _marks)
        {
            try
            {
                if (unsaved)
                {
                    using (File.Create(mark))
                    {
                    }
                }
                else
                {
                    File.Delete(mark);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The mark of a change not saved could not be {Done} {Where} ({ExceptionType})", unsaved ? "made" : "taken away", mark == _marks[0] ? "beside the record" : "in the runtime folder", ex.GetType().Name);
            }
        }

        if (!unsaved)
        {
            try
            {
                using (File.Create(SavedMark(_path)))
                {
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Taken as not whole at the next start: every removal is held then, which is the safe side.
                _logger.LogWarning("The mark of a whole record could not be made ({ExceptionType})", ex.GetType().Name);
            }
        }

        // On the disk, names and all: a mark taken away that a power cut gives back says the older record is whole
        // (review of 01a6a8d, finding 16).
        foreach (var folder in _marks.Select(Path.GetDirectoryName).Append(Path.GetDirectoryName(_path)).Distinct(StringComparer.Ordinal))
        {
            if (folder is not null && !DADrive.Secrets.DurableDirectory.Sync(folder))
            {
                _logger.LogWarning("A folder of the marks of what is held could not be written to its disk");
            }
        }
    }

    /// <summary>How long after a change it is saved. Short, so that a crash loses little; a burst of changes is saved once.</summary>
    internal TimeSpan SaveDelay { get; }

    /// <summary>
    /// Reads what was kept. Nothing kept yet gives an empty record. A file that cannot be read is set aside (it is not
    /// overwritten, so it can be looked at), and <paramref name="damaged"/> says so: what was held is then not known.
    /// </summary>
    public static SafetyRecord Load(string path, ILogger logger, out bool damaged)
    {
        damaged = false;
        try
        {
            var record = JsonFile.Read<SafetyRecord>(path);
            if (record is null)
            {
                return new SafetyRecord();
            }

            if (record.Version != SafetyRecord.CurrentVersion)
            {
                throw new JsonException($"Unknown version {record.Version}");
            }

            return record;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            damaged = true;
            logger.LogWarning("What DA Drive was holding for the user could not be read ({ExceptionType})", ex.GetType().Name);

            var aside = path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            try
            {
                File.Move(path, aside);
            }
            catch (Exception moveException) when (moveException is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The damaged record could not be set aside: {ExceptionType}", moveException.GetType().Name);
            }

            return new SafetyRecord();
        }
    }

    /// <summary>Something in the record changed: it is saved shortly.</summary>
    public void Changed()
    {
        lock (_lock)
        {
            if (!_dirty)
            {
                MarkUnsaved(true);
            }

            _dirty = true;
            if (_saveScheduled || _closing.IsCancellationRequested)
            {
                return;
            }

            _saveScheduled = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelay, _closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Closing: DisposeAsync saves.
            }
            finally
            {
                lock (_lock)
                {
                    _saveScheduled = false;
                }
            }

            try
            {
                await SaveAsync(_closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Closing: DisposeAsync saves.
            }
        });
    }

    /// <summary>Saves now, if anything changed since the last save.</summary>
    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        await _saving.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                if (!_dirty)
                {
                    return;
                }

                _dirty = false;
            }

            try
            {
                var record = _snapshot();
                await Task.Run(() => JsonFile.Write(_path, record), CancellationToken.None).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!_dirty)
                    {
                        MarkUnsaved(false);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("What DA Drive is holding for the user could not be saved ({ExceptionType}); trying again shortly", ex.GetType().Name);
                lock (_lock)
                {
                    _dirty = true;
                }

                if (!_closing.IsCancellationRequested)
                {
                    _ = Task.Delay(SaveDelay, _closing.Token).ContinueWith(_ => Changed(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                }
            }
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>Saves what is unsaved, waiting a few seconds at most, and stops saving.</summary>
    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        try
        {
            await SaveAsync(CancellationToken.None).WaitAsync(StopLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("What DA Drive is holding for the user was not saved in time");
        }
    }
}
