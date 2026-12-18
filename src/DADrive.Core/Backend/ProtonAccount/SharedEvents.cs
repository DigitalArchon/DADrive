// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Client.Contracts;
using Proton.Drive.Sdk.Sync.Client.Events;
using Proton.Drive.Sdk.Sync.Client.Volumes.Events;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Backend.ProtonAccount;

// One look at a Drive's change feed for all the sync folders on it, as in Proton's app, which makes one remote
// event client per volume for all the folders it syncs there.
//
// Here each sync folder has an engine of its own, and each engine keeps Proton's own event client, with its own
// place in the feed (saved only once the engine has taken the changes in). The engines share a volume page and its verified entries: the
// clients of a volume are asked to look at the same moment, and SharedVolumeEventClient answers all that ask from
// the same place in the feed with one request and one decode. A folder that is behind (it was paused, or has just been added)
// catches up with requests of its own until it is where the others are, and shares from then on.

/// <summary>Makes the engines' event clients for a volume look at the feed together.</summary>
internal sealed class SharedPollingEventLogClientFactory(IRemoteEventLogClientFactory proton) : IRemoteEventLogClientFactory, IDisposable
{
    /// <summary>Long enough that a client's own timer does not fire; the volume's shared timer asks instead.</summary>
    private static readonly TimeSpan OwnTimerOff = TimeSpan.FromDays(24);

    private readonly Dictionary<string, VolumePoller> _pollers = [];
    private readonly Lock _lock = new();
    private bool _disposed;

    public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
        proton.CreateClientForShare(shareId, anchorIdRepository, pollInterval);

    /// <param name="pollInterval">How often to look. The first client of a volume sets it for the volume.</param>
    public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval)
    {
        VolumePoller? poller;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_pollers.TryGetValue(volumeId, out poller))
            {
                poller = new VolumePoller(pollInterval);
                _pollers[volumeId] = poller;
            }
        }

        return new PolledClient(proton.CreateClientForVolume(volumeId, anchorIdRepository, OwnTimerOff), poller);
    }

    /// <summary>How many clients of the volume are looking at the feed now (enabled and not disposed).</summary>
    internal int ClientsOf(string volumeId)
    {
        lock (_lock)
        {
            return _pollers.TryGetValue(volumeId, out var poller) ? poller.Count : 0;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var poller in _pollers.Values)
            {
                poller.Dispose();
            }

            _pollers.Clear();
        }
    }

    /// <summary>The one timer of a volume: at each tick, every enabled client of it looks at the feed.</summary>
    private sealed class VolumePoller(TimeSpan interval) : IDisposable
    {
        private readonly HashSet<PolledClient> _clients = [];
        private readonly Lock _lock = new();
        private Timer? _timer;
        private bool _disposed;

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _clients.Count;
                }
            }
        }

        public void Add(PolledClient client)
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _clients.Add(client);
                _timer ??= new Timer(_ => Tick(), null, NextInterval(), Timeout.InfiniteTimeSpan);
            }
        }

        public void Remove(PolledClient client)
        {
            lock (_lock)
            {
                _clients.Remove(client);
                if (_clients.Count == 0)
                {
                    _timer?.Dispose();
                    _timer = null;
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                _clients.Clear();
                _timer?.Dispose();
                _timer = null;
            }
        }

        private void Tick()
        {
            PolledClient[] clients;
            lock (_lock)
            {
                if (_timer is null)
                {
                    return;
                }

                clients = [.. _clients];
                _timer.Change(NextInterval(), Timeout.InfiniteTimeSpan);
            }

            // All at once, so that they ask together; each one is never waited on by the others.
            foreach (var client in clients)
            {
                client.Look();
            }
        }

        /// <summary>Like Proton's app: the interval varies by up to a fifth either way from one look to the next.</summary>
        private TimeSpan NextInterval() => interval * (RandomNumberGenerator.GetInt32(800, 1201) / 1000.0);
    }

    /// <summary>An engine's event client, looking when the volume's timer says.</summary>
    private sealed class PolledClient(IEventLogClient<string> inner, VolumePoller poller) : IEventLogClient<string>, IDisposable
    {
        public event EventHandler<EventLogEntriesReceivedEventArgs<string>> LogEntriesReceived
        {
            add => inner.LogEntriesReceived += value;
            remove => inner.LogEntriesReceived -= value;
        }

        public void Enable()
        {
            inner.Enable();
            poller.Add(this);
        }

        public void Disable()
        {
            poller.Remove(this);
            inner.Disable();
        }

        public Task GetEventsAsync() => inner.GetEventsAsync();

        /// <summary>Starts a look and returns; the client logs its own failures and tries again at the next tick.</summary>
        public void Look() => _ = Task.Run(async () =>
        {
            try
            {
                await inner.GetEventsAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Proton's client reports and recovers from its failures itself.
            }
        });

        public void Dispose()
        {
            poller.Remove(this);
            (inner as IDisposable)?.Dispose();
        }
    }
}

/// <summary>
/// Answers everyone who asks for a volume's changes from the same place in the feed, at about the same time, with
/// one request to Proton.
/// </summary>
/// <param name="shareWindow">How long an answer is shared for (<see cref="DefaultShareWindow"/> if not given).</param>
/// <param name="requestLimit">The longest one request to Proton is let run, its body included (<see cref="DefaultRequestLimit"/> if not given).</param>
/// <param name="logger">Where it is said, at the detailed level, when an item put back stops going into answers, and why.</param>
internal sealed class SharedVolumeEventClient(IVolumeEventClient proton, TimeSpan? shareWindow = null, TimeSpan? requestLimit = null, ILogger? logger = null) : IVolumeEventClient
{
    internal static readonly TimeSpan DefaultRequestLimit = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _requestLimit = requestLimit ?? DefaultRequestLimit;

    /// <summary>
    /// How long after a request was made others asking the same are given its answer. The engines of a volume ask
    /// within moments of each other; an answer is never more than this old for anyone. Sized for Proton's 90 seconds
    /// between looks: tests that look more often shorten it in proportion (<see cref="ProtonApiSettings.EventsShareWindow"/>).
    /// </summary>
    internal static readonly TimeSpan DefaultShareWindow = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _shareWindow = shareWindow ?? DefaultShareWindow;

    private readonly Dictionary<(string VolumeId, string? AnchorId), (Task<DriveEvents> Answer, long AskedAt)> _answers = [];
    private Timer? _expiry;

    internal int SharedPageCount
    {
        get { lock (_lock) return _answers.Count; }
    }

    // Drop the raw page and its decoded entries even if all folders pause and nobody asks for another page.
    // One one-shot timer covers the whole account, and ends when the last shared answer expires.
    private void ExpireAnswers()
    {
        lock (_lock)
        {
            var now = Stopwatch.GetTimestamp();
            RemoveExpired(now);
            if (_answers.Count == 0)
            {
                _expiry?.Dispose();
                _expiry = null;
                return;
            }

            var oldest = _answers.Values.Min(a => a.AskedAt);
            _expiry!.Change(DelayUntilExpiry(oldest, now), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// The Drive was changed from here (the Drive page, an archive's own folder or pointer): no answer asked for before
    /// is handed to anyone from now on. An engine that asked within the share window after the change was given the
    /// page from before it, read moments before the change was made: it took the feed for read with the change not in
    /// it, until its next look (an archive's update ended so, the change unseen: a lab machine, 14 December 2026).
    /// </summary>
    public void Changed()
    {
        lock (_lock)
        {
            _answers.Clear();
        }
    }

    private TimeSpan DelayUntilExpiry(long since, long now) =>
        TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling((_shareWindow - Stopwatch.GetElapsedTime(since, now)).TotalMilliseconds)));

    private void RemoveExpired(long now)
    {
        foreach (var old in _answers.Where(a => Stopwatch.GetElapsedTime(a.Value.AskedAt, now) >= _shareWindow).Select(a => a.Key).ToList())
        {
            _answers.Remove(old);
        }
    }

    /// <summary>The items to read again, by volume: since when, and how many answers they went into.</summary>
    private readonly Dictionary<string, List<(EventListItem Item, long Since, int Given)>> _rechecks = [];

    /// <summary>
    /// How long, and into how many answers, an item to read again goes. Sync folders at different places in the feed
    /// each ask for their own answer: the items went into the first only, and reached one engine (third review, R6). Each
    /// engine asks every 90 seconds; an item read again twice by one is read twice, which is no harm. An item stops
    /// going as soon as an answer tells of a newer change of it: what was put back is the item as it was then, and
    /// handed on after a newer change it would take the item back (a folder removed since came back).
    /// </summary>
    /// <remarks>
    /// A newer change, not any change. A sync folder that is behind in the feed asks for an answer of its own, and that
    /// answer tells of the change that was held, as it tells of everything since its place: the item put back stopped
    /// going for it, before the folder that held it had asked again. A file another computer made then stayed held and
    /// was never passed on, until its folder was read in full (seen with change records and two sync folders: twice in
    /// nine lab runs on 9 December 2026, and live on 5 December as a folder that reached one computer at its restart).
    /// </remarks>
    internal static readonly TimeSpan RecheckFor = TimeSpan.FromMinutes(3);

    /// <summary>See <see cref="RecheckFor"/>.</summary>
    internal const int RecheckAnswers = 6;
    private readonly Lock _lock = new();

    /// <summary>
    /// Puts these items, as they are now, in the volume's next answer, as changed: Proton's client then reads each again
    /// with every check, as it reads any change, and an item that passes is taken up by the engine. For items held
    /// for a cause that may have passed (a key since listed, a clock since set right).
    /// </summary>
    public void Recheck(string volumeId, IReadOnlyList<EventListItem> items)
    {
        lock (_lock)
        {
            if (!_rechecks.TryGetValue(volumeId, out var pending))
            {
                pending = [];
                _rechecks[volumeId] = pending;
            }

            var now = Stopwatch.GetTimestamp();
            foreach (var item in items)
            {
                // A newer word on an item takes the place of the one before, which then goes again from the start.
                pending.RemoveAll(p => p.Item.Link?.Id == item.Link?.Id);
                pending.Add((item, now, 0));
            }
        }
    }

    /// <summary>
    /// The answer, with the items to read again added once, to whoever shares it, saying when it was asked for: an engine
    /// that asks later may have changed an item of its own since, and the answer can tell of that item as it was before
    /// (engine patch 48 takes such a report as the change left the item, knowing when it was asked for).
    /// </summary>
    private async Task<DriveEvents> WithRechecksAsync(string volumeId, Task<DriveEvents> answer, long askedAt)
    {
        var events = await answer.ConfigureAwait(false);
        if (events.ResumeToken.IsRefreshRequired)
        {
            return events;
        }

        var pending = new List<EventListItem>();
        lock (_lock)
        {
            if (_rechecks.TryGetValue(volumeId, out var kept))
            {
                var now = Stopwatch.GetTimestamp();
                kept.RemoveAll(k =>
                {
                    var why = k.Given >= RecheckAnswers ? "went into as many answers as it goes into"
                        : Stopwatch.GetElapsedTime(k.Since, now) > RecheckFor ? "its time is up"
                        : k.Item.Link?.Id is { } id && events.Events.Any(e => e.Link?.Id == id && TellsOfNewer(e, k.Item)) ? "an answer told of a newer change of it"
                        : null;
                    if (why is not null)
                    {
                        (logger ?? NullLogger.Instance).LogDebug(
                            "An item put back in the change feed stops going: {Why} ({Id}, in {Given} answers)", why, k.Item.Link?.Id, k.Given);
                    }

                    return why is not null;
                });
                for (var i = 0; i < kept.Count; i++)
                {
                    pending.Add(kept[i].Item);
                    kept[i] = kept[i] with { Given = kept[i].Given + 1 };
                }

                if (kept.Count == 0)
                {
                    _rechecks.Remove(volumeId);
                }
            }
        }

        return new SharedPage(events.ResumeToken, pending.Count == 0 ? events.Events : [.. events.Events, .. pending]) { RequestedAt = askedAt };
    }

    /// <summary>
    /// Whether a change the feed tells of is newer than an item as it was put back. The same item in the same state is
    /// the change it was put back for (or the item unchanged since), and so is a removal told of an item put back as
    /// removed; a change of the item made before the state it was put back in is older. Anything else counts as newer:
    /// an item is never brought back, or taken away, on a guess.
    /// </summary>
    internal static bool TellsOfNewer(EventListItem told, EventListItem putBack)
    {
        var toldRemoved = told.Type == EventType.Delete || told.Link is not { State: not (LinkState.Trashed or LinkState.Deleted) };
        if (putBack.Type == EventType.Delete || putBack.Link is null)
        {
            return !toldRemoved;
        }

        if (toldRemoved)
        {
            return true;
        }

        var (now, then) = (told.Link!, putBack.Link);
        var same = now.State == then.State && now.Type == then.Type && now.ModificationTime == then.ModificationTime
            && string.Equals(now.ParentId, then.ParentId, StringComparison.Ordinal) && string.Equals(now.Name, then.Name, StringComparison.Ordinal)
            && string.Equals(now.FileProperties?.ActiveRevision?.Id, then.FileProperties?.ActiveRevision?.Id, StringComparison.Ordinal);

        return !same && now.ModificationTime >= then.ModificationTime;
    }

    // Only the engines receiving this exact answer in this signed-in account share a decode. A later
    // poll (including a recheck after a key or permission change) verifies again. A failure or a caller
    // cancelling partway leaves the page available for another engine to try.
    private sealed class SharedPage(DriveEventResumeToken resumeToken, IReadOnlyList<EventListItem> events)
        : DriveEvents(resumeToken, events)
    {
        private readonly SemaphoreSlim _decoding = new(1, 1);
        private IReadOnlyCollection<EventLogEntry<string>>? _entries;

        public override async Task<IReadOnlyCollection<EventLogEntry<string>>?> DecodeAsync(
            Func<CancellationToken, Task<IReadOnlyCollection<EventLogEntry<string>>?>> decode, CancellationToken cancellationToken)
        {
            await _decoding.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return _entries ??= await decode(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _decoding.Release();
            }
        }
    }

    public Task<DriveEvents> GetEventsAsync(string volumeId, DriveEventResumeToken resumeToken, CancellationToken cancellationToken)
    {
        var key = (volumeId, resumeToken.AnchorId);
        Task<DriveEvents> answer;

        lock (_lock)
        {
            var now = Stopwatch.GetTimestamp();
            RemoveExpired(now);

            // A failed request is not handed on: whoever asks next asks Proton again.
            if (!_answers.TryGetValue(key, out var shared) || shared.Answer.IsFaulted || shared.Answer.IsCanceled)
            {
                // Not tied to any one asker's cancellation, since others may be waiting for it; each asker stops
                // waiting when it is cancelled. Ended at a limit of its own: Proton's HTTP layer limits the wait for the
                // answer's start, not for its body, and a body that stalled left the request, and its connection, open
                // for good, one more at each poll.
                var limit = new CancellationTokenSource(_requestLimit);
                var request = proton.GetEventsAsync(volumeId, resumeToken, limit.Token);
                _ = request.ContinueWith(_ => limit.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                shared = (WithRechecksAsync(volumeId, request, now), now);
                _answers[key] = shared;
                _expiry ??= new Timer(_ => ExpireAnswers(), null, DelayUntilExpiry(now, now), Timeout.InfiniteTimeSpan);
            }

            answer = shared.Answer;
        }

        return answer.WaitAsync(cancellationToken);
    }
}
