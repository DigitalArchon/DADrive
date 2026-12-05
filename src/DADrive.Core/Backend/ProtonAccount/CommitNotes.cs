// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using DADrive.Secrets;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The uploads whose last request was sent and whose answer the engine may not have recorded, kept in the vault. Those
/// left from a run that ended without warning (killed, or the computer lost power) are files the engine does not know
/// it uploaded: at the next start it takes the file here and the Drive's for two files of one name, and keeps both, one
/// renamed "… (# Name clash …)". The sync folders' <see cref="Sync.LateAdoption"/> takes the two of such an upload for
/// one, when they are the same (patch 0024 lets it tell the engine so for a file the engine knows).
/// </summary>
/// <remarks>
/// A note is written, to the disk, before the request is sent, and dropped half a minute after its answer (the engine
/// records an answer within milliseconds). A stop that waits for the answer (<see cref="CommitGate"/>) leaves none; a
/// stop that gives up on it leaves the note, as a kill does. Notes are kept a week, used at every start meanwhile: used
/// again for an upload the engine did record, the two files are given the content version they already share, or the
/// file here goes up once more as the next version, the same content; nothing is copied or lost.
/// </remarks>
internal sealed class CommitNotes
{
    private const string ItemName = "uploads-committing";

    /// <summary>How long a note is kept after its answer: the engine records the answer within milliseconds.</summary>
    internal static readonly TimeSpan KeptAfterAnswer = TimeSpan.FromSeconds(5);

    /// <summary>How long a note left from an earlier run is used.</summary>
    private static readonly TimeSpan LeftKept = TimeSpan.FromDays(7);

    private readonly SecretVault? _vault;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Link, string Revision), DateTime> _notes = [];
    private readonly HashSet<(string LinkId, string RevisionId)> _left = [];

    /// <summary>The notes of this run whose answer came: dropped a moment later, or at once when DA Drive stops in order.</summary>
    private readonly HashSet<(string Link, string Revision)> _answered = [];

    /// <summary>DA Drive has stopped: nothing is written any more (a service started after this one owns the notes).</summary>
    private bool _stopped;

    public CommitNotes(SecretVault? vault, ILogger logger)
    {
        _vault = vault;
        _logger = logger;
        try
        {
            if (vault?.ReadString(ItemName) is { } kept && JsonSerializer.Deserialize<string[][]>(kept) is { } entries)
            {
                foreach (var entry in entries)
                {
                    if (entry is [{ Length: > 0 } link, { Length: > 0 } revision, var ticks] && long.TryParse(ticks, out var at)
                        && DateTime.UtcNow - new DateTime(at, DateTimeKind.Utc) < LeftKept)
                    {
                        _notes[(link, revision)] = new DateTime(at, DateTimeKind.Utc);
                        _left.Add((link, revision));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or VaultItemUnreadableException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The notes of uploads being finished could not be read ({ExceptionType})", ex.GetType().Name);
        }

        if (_left.Count > 0)
        {
            logger.LogInformation("{Count} uploads were being finished when DA Drive last stopped without waiting for them", _left.Count);
        }
    }

    /// <summary>The uploads left noted by an earlier run: the Drive's file and version of each.</summary>
    public IReadOnlySet<(string LinkId, string RevisionId)> Left
    {
        get
        {
            lock (_lock)
            {
                return new HashSet<(string, string)>(_left);
            }
        }
    }

    /// <summary>An upload's last request is about to be sent: noted, on the disk, first.</summary>
    public void Sending(string link, string revision)
    {
        lock (_lock)
        {
            _notes[(link, revision)] = DateTime.UtcNow;
            Save();
        }
    }

    /// <summary>Proton answered it: the note is dropped a moment later. A request that ended without an answer keeps its note.</summary>
    public void Answered(string link, string revision)
    {
        lock (_lock)
        {
            _answered.Add((link, revision));
        }

        _ = Task.Delay(KeptAfterAnswer).ContinueWith(
            _ =>
            {
                lock (_lock)
                {
                    _answered.Remove((link, revision));
                    if (_notes.Remove((link, revision)))
                    {
                        Save();
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    /// <summary>
    /// DA Drive stops in order, after the engines have stopped (and recorded every answer they had): the notes of
    /// uploads that were answered are dropped now. Left, they were taken at the next start for uploads perhaps not
    /// recorded, and had both files given new content versions for nothing. Only a note whose answer never came stays.
    /// </summary>
    public void Stopping()
    {
        lock (_lock)
        {
            var dropped = false;
            foreach (var answered in _answered)
            {
                dropped |= _notes.Remove(answered);
            }

            _answered.Clear();
            if (dropped)
            {
                Save();
            }

            _stopped = true;
        }
    }

    /// <summary>Writes the notes; called holding the lock. A note that cannot be written costs nothing but itself.</summary>
    private void Save()
    {
        if (_vault is null || _stopped)
        {
            return;
        }

        try
        {
            _vault.WriteString(ItemName, JsonSerializer.Serialize(_notes.Select(n => new[] { n.Key.Link, n.Key.Revision, n.Value.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) }).ToArray()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _logger.LogWarning("A note of an upload being finished could not be written ({ExceptionType})", ex.GetType().Name);
        }
    }
}
