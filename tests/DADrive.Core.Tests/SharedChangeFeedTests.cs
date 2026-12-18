// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Client.Events;
using Proton.Drive.Sdk.Sync.Client.Volumes.Events;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Secrets;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// One look at a Drive's change feed for all the sync folders on it, as in Proton's app. Each "folder" here is
/// Proton's own event client, as an engine would have it, with its own saved place in the feed.
/// </summary>
public sealed class SharedChangeFeedTests : IDisposable
{
    /// <summary>How often the folders look here (90 seconds with Proton).</summary>
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(400);

    private readonly TestFolder _folder = new();
    private readonly FakeProton _proton = new();

    public void Dispose()
    {
        _folder.Dispose();
    }

    [Fact]
    public async Task Three_folders_on_one_Drive_make_one_request_per_look_not_three()
    {
        await using var backend = await SignInAsync();
        var folders = Enumerable.Range(0, 3).Select(_ => new Folder(backend.EventLogClients, "event-20")).ToList();

        foreach (var folder in folders)
        {
            folder.Client.Enable();
        }

        await WaitUntilAsync(() => folders.All(f => f.Looks >= 5));
        foreach (var folder in folders)
        {
            folder.Client.Disable();
        }

        // Each folder looked at least five times; asked one by one, that would be fifteen requests or more.
        Assert.InRange(_proton.FeedRequests.Count, 1, folders.Max(f => f.Looks) + 1);
        Assert.All(folders, f => Assert.Equal("event-20", f.Anchor.Get()));
        Assert.Empty(_proton.Unexpected);
    }

    [Fact]
    public async Task A_change_on_the_Drive_reaches_every_folder()
    {
        await using var backend = await SignInAsync();
        var folders = Enumerable.Range(0, 3).Select(_ => new Folder(backend.EventLogClients, "event-20")).ToList();
        foreach (var folder in folders)
        {
            folder.Client.Enable();
        }

        await WaitUntilAsync(() => folders.All(f => f.Looks >= 2));
        _proton.FeedHead = 21;

        await WaitUntilAsync(() => folders.All(f => f.Anchor.Get() == "event-21"));
        foreach (var folder in folders)
        {
            folder.Client.Disable();
        }

        // All three moved on (the wait above), still with one request per look.
        Assert.InRange(_proton.FeedRequests.Count, 1, folders.Max(f => f.Looks) + 1);
    }

    [Fact]
    public async Task Three_engines_receive_one_decoded_signed_change_and_choose_when_to_save_their_own_anchor()
    {
        _proton.HasVolume = false;
        var recording = new RecordingLogger();
        using var logger = recording.Factory();
        await using var backend = await SignInAsync(logger);
        var before = $"event-{_proton.FeedHead}";
        var item = await backend.Browser.CreateFolderAsync(backend.RootFolderId, "Pictures", TestContext.Current.CancellationToken);
        var after = $"event-{_proton.FeedHead}";
        var clients = Enumerable.Range(0, 3).Select(_ =>
        {
            var anchor = new Place();
            anchor.Set(before);
            var client = backend.EventLogClients.CreateClientForVolume("volume-1", anchor, TimeSpan.FromMinutes(1));
            var ready = new TaskCompletionSource<EventLogEntriesReceivedEventArgs<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.LogEntriesReceived += (_, page) => ready.TrySetResult(page);
            return (anchor, client, ready);
        }).ToArray();

        try
        {
            foreach (var (_, client, _) in clients) client.Enable();
            var pages = await Task.WhenAll(clients.Select(c => c.ready.Task)).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.All(pages, page => Assert.Contains(page.Entries, entry => entry.Id == item && entry.Name == "Pictures"));
            Assert.Single(recording.Lines, line => line.Contains(" remote event(s) received", StringComparison.Ordinal));
            Assert.Same(pages[0].Entries, pages[1].Entries);
            Assert.Same(pages[0].Entries, pages[2].Entries);
            pages[0].ConsiderEventsProcessed();
            Assert.Equal(after, clients[0].anchor.Get());
            Assert.Equal(before, clients[1].anchor.Get());
            Assert.Equal(before, clients[2].anchor.Get());
            pages[2].ConsiderEventsProcessed();
            Assert.Equal(after, clients[2].anchor.Get());
        }
        finally
        {
            foreach (var (_, client, _) in clients)
            {
                client.Disable();
                ((IDisposable)client).Dispose();
            }
        }
    }

    [Fact]
    public async Task A_folder_that_is_behind_catches_up_on_its_own_then_shares()
    {
        await using var backend = await SignInAsync();
        var current = new Folder(backend.EventLogClients, "event-20");
        var behind = new Folder(backend.EventLogClients, "event-3");

        current.Client.Enable();
        behind.Client.Enable();
        await WaitUntilAsync(() => current.Looks >= 5 && behind.Looks >= 5);
        current.Client.Disable();
        behind.Client.Disable();

        Assert.Equal("event-20", behind.Anchor.Get());
        Assert.Equal(1, _proton.FeedRequests.Count(anchor => anchor == "event-3"));
        Assert.InRange(_proton.FeedRequests.Count(anchor => anchor == "event-20"), 1, Math.Max(current.Looks, behind.Looks) + 1);
    }

    [Fact]
    public async Task Once_no_folder_is_looking_nothing_more_is_asked()
    {
        await using var backend = await SignInAsync();
        var feeds = Assert.IsType<SharedPollingEventLogClientFactory>(backend.EventLogClients);
        var folders = Enumerable.Range(0, 2).Select(_ => new Folder(feeds, "event-20")).ToList();

        foreach (var folder in folders)
        {
            folder.Client.Enable();
        }

        Assert.Equal(2, feeds.ClientsOf("volume-1"));
        await WaitUntilAsync(() => folders.All(f => f.Looks >= 2));

        folders[0].Client.Disable();
        Assert.Equal(1, feeds.ClientsOf("volume-1"));
        ((IDisposable)folders[1].Client).Dispose();
        Assert.Equal(0, feeds.ClientsOf("volume-1"));

        await Task.Delay(Look / 2, TestContext.Current.CancellationToken);
        var asked = _proton.FeedRequests.Count;
        await Task.Delay(Look * 4, TestContext.Current.CancellationToken);
        Assert.Equal(asked, _proton.FeedRequests.Count);
    }

    [Fact]
    public async Task Askers_share_a_request_but_not_a_failure_and_not_each_others_cancelling()
    {
        var proton = new HeldFeed();
        var shared = new SharedVolumeEventClient(proton, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();

        var first = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        var second = shared.GetEventsAsync("volume", At("event-1"), cancel.Token);
        var elsewhere = shared.GetEventsAsync("volume", At("event-0"), CancellationToken.None);
        Assert.Equal(["event-1", "event-0"], proton.Asked);

        // One asker giving up does not stop the request for the others.
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        proton.Answer("event-1", "event-2");
        Assert.Equal("event-2", (await first).ResumeToken.AnchorId);

        // A failed request is not handed on: the next asker asks again.
        proton.Fail("event-0");
        await Assert.ThrowsAsync<HttpRequestException>(() => elsewhere);
        _ = shared.GetEventsAsync("volume", At("event-0"), CancellationToken.None);
        Assert.Equal(["event-1", "event-0", "event-0"], proton.Asked);
    }

    /// <summary>
    /// An answer shared with an engine that asks after it was asked for says when it was asked for: that engine may have
    /// changed an item of its own in between, and the answer may tell of the item as it was before that change. Engine
    /// patch 48 takes such a report as the change left the item, knowing when it was asked for; by when the later engine
    /// asked, it would have taken the report as new.
    /// </summary>
    [Fact]
    public async Task An_answer_shared_with_a_later_asker_says_when_it_was_asked_for()
    {
        var proton = new HeldFeed();
        var shared = new SharedVolumeEventClient(proton, TimeSpan.FromSeconds(10));

        var before = System.Diagnostics.Stopwatch.GetTimestamp();
        var first = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        var between = System.Diagnostics.Stopwatch.GetTimestamp();
        var later = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        Assert.Equal(["event-1"], proton.Asked);
        proton.Answer("event-1", "event-2");

        var (one, other) = (await first, await later);
        Assert.Same(one, other);
        Assert.InRange(one.RequestedAt, before, between);
    }

    /// <summary>
    /// A change made from here ends the sharing of answers asked for before it: an engine asking right after it was
    /// given the page read moments before the change, took the feed for read, and did not see the change until its next
    /// look (an archive's update ended so, the change on the Drive unseen: a lab machine, 14 December 2026).
    /// </summary>
    [Fact]
    public async Task After_a_change_made_from_here_the_next_asker_reads_the_feed_anew()
    {
        var proton = new HeldFeed();
        var shared = new SharedVolumeEventClient(proton, TimeSpan.FromSeconds(10));
        var before = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        proton.Answer("event-1", "event-1");
        await before;

        // Within the window, from the same place: shared, no request.
        Assert.Same(await before, await shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None));
        Assert.Equal(["event-1"], proton.Asked);

        shared.Changed();
        var after = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        Assert.Equal(["event-1", "event-1"], proton.Asked);
        proton.Answer("event-1", "event-2");
        Assert.Equal("event-2", (await after).ResumeToken.AnchorId);
    }

    [Fact]
    public async Task A_request_whose_answer_never_ends_is_ended_and_the_next_asker_asks_again()
    {
        // Proton's HTTP layer limits the wait for an answer's start, not for its body: one that stalled was never
        // ended, and kept its connection, one more at each poll. (This client's own limit; the real one is two minutes.)
        var proton = new HeldFeed();
        var shared = new SharedVolumeEventClient(proton, TimeSpan.FromSeconds(10), requestLimit: TimeSpan.FromMilliseconds(200));

        var stalled = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        _ = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        Assert.Equal(["event-1", "event-1"], proton.Asked);
    }

    /// <summary>
    /// Third review, R6: items put back into the feed (to be read again, or passed on once accepted) went into the
    /// first answer only. Two sync folders at different places in the feed ask for answers of their own, and the other
    /// folder's engine never saw them. They now go into the answers of a while, a few of them.
    /// </summary>
    [Fact]
    public async Task Items_put_back_into_the_feed_reach_folders_at_different_places_in_it()
    {
        var proton = new HeldFeed();
        var shared = new SharedVolumeEventClient(proton, TimeSpan.FromSeconds(10));
        shared.Recheck("volume", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "dadrive-recheck-a", Link = new Proton.Drive.Sdk.Sync.Client.Contracts.Link { Id = "a" } }]);

        var one = shared.GetEventsAsync("volume", At("event-5"), CancellationToken.None);
        var other = shared.GetEventsAsync("volume", At("event-2"), CancellationToken.None);
        proton.Answer("event-5", "event-6");
        proton.Answer("event-2", "event-3");
        Assert.Contains((await one).Events, e => e.Link?.Id == "a");
        Assert.Contains((await other).Events, e => e.Link?.Id == "a");

        // Not for ever: after a few answers it goes no more.
        for (var i = 0; i < SharedVolumeEventClient.RecheckAnswers; i++)
        {
            var next = shared.GetEventsAsync("volume", At($"later-{i}"), CancellationToken.None);
            proton.Answer($"later-{i}", $"later-{i}+");
            await next;
        }

        var last = shared.GetEventsAsync("volume", At("last"), CancellationToken.None);
        proton.Answer("last", "last+");
        Assert.DoesNotContain((await last).Events, e => e.Link?.Id == "a");

        // Nor once an answer tells of a newer change of it: what was put back is the item as it was, and handed on
        // after a newer change it would take the item back.
        shared.Recheck("volume", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "dadrive-recheck-b", Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.UpdateMetadata, Link = Link("b", "as it was", 100) }]);
        var withChange = shared.GetEventsAsync("volume", At("changed"), CancellationToken.None);
        proton.Answer("changed", "changed+", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "real", Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.UpdateMetadata, Link = Link("b", "renamed since", 101) }]);
        Assert.Equal(["real"], (await withChange).Events.Where(e => e.Link?.Id == "b").Select(e => e.Id));
        var after = shared.GetEventsAsync("volume", At("after"), CancellationToken.None);
        proton.Answer("after", "after+");
        Assert.DoesNotContain((await after).Events, e => e.Link?.Id == "b");
    }

    /// <summary>
    /// A sync folder that is behind in the feed asks for an answer of its own, which tells of the change the item was
    /// held for: not a newer one. The item put back stopped going at that answer, before the folder that held it had
    /// asked again, and a file another computer made was never passed on to it.
    /// </summary>
    [Fact]
    public async Task An_answer_telling_of_the_change_that_was_held_does_not_stop_the_item_put_back()
    {
        var proton = new HeldFeed();
        var shared = new SharedVolumeEventClient(proton, TimeSpan.FromSeconds(10));
        var asItIs = Link("file", "a.txt", 100);

        // One folder took the change at event-5, held it, and has it put back once it is recorded.
        shared.Recheck("volume", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "dadrive-release-file", Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.UpdateMetadata, Link = asItIs }]);

        // The other folder, behind, asks first, and is told of that same change.
        var behind = shared.GetEventsAsync("volume", At("event-4"), CancellationToken.None);
        proton.Answer("event-4", "event-6", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "event-5", Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.Create, Link = Link("file", "a.txt", 100) }]);
        Assert.Equal(["event-5", "dadrive-release-file"], (await behind).Events.Select(e => e.Id));

        // The folder that held it still gets it.
        var holder = shared.GetEventsAsync("volume", At("event-6"), CancellationToken.None);
        proton.Answer("event-6", "event-7");
        Assert.Equal(["dadrive-release-file"], (await holder).Events.Select(e => e.Id));

        // An older change of it (a folder further behind still) does not stop it either; a removal does.
        var furtherBehind = shared.GetEventsAsync("volume", At("event-1"), CancellationToken.None);
        proton.Answer("event-1", "event-7", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "event-2", Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.Create, Link = Link("file", "first name", 90) }]);
        Assert.Contains((await furtherBehind).Events, e => e.Id == "dadrive-release-file");
        var removed = shared.GetEventsAsync("volume", At("event-7"), CancellationToken.None);
        proton.Answer("event-7", "event-9", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "event-8", Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.Delete, Link = new Proton.Drive.Sdk.Sync.Client.Contracts.Link { Id = "file" } }]);
        Assert.Equal(["event-8"], (await removed).Events.Select(e => e.Id));

        // A removal put back (one another computer recorded) goes on past the removal itself told to a folder behind,
        // as trashed or as gone, and stops when the item is told of as there.
        var gone = new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem { Id = "dadrive-release-gone", Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.Delete, Link = new Proton.Drive.Sdk.Sync.Client.Contracts.Link { Id = "gone" } };
        shared.Recheck("volume", [gone]);
        var trashed = shared.GetEventsAsync("volume", At("event-9"), CancellationToken.None);
        proton.Answer("event-9", "event-11", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem
        {
            Id = "event-10",
            Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.UpdateMetadata,
            Link = new Proton.Drive.Sdk.Sync.Client.Contracts.Link { Id = "gone", ParentId = "folder", Name = "b.txt", State = Proton.Drive.Sdk.Sync.Client.Contracts.LinkState.Trashed, ModificationTime = 120 },
        }]);
        Assert.Equal(["event-10", "dadrive-release-gone"], (await trashed).Events.Select(e => e.Id));
        var back = shared.GetEventsAsync("volume", At("event-11"), CancellationToken.None);
        proton.Answer("event-11", "event-13", [new Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem
        {
            Id = "event-12",
            Type = Proton.Drive.Sdk.Sync.Client.Contracts.EventType.UpdateMetadata,
            Link = new Proton.Drive.Sdk.Sync.Client.Contracts.Link { Id = "gone", ParentId = "folder", Name = "b.txt", State = Proton.Drive.Sdk.Sync.Client.Contracts.LinkState.Active, ModificationTime = 130 },
        }]);
        Assert.Equal(["event-12"], (await back).Events.Select(e => e.Id));
    }

    private static Proton.Drive.Sdk.Sync.Client.Contracts.Link Link(string id, string name, long modified) =>
        new() { Id = id, ParentId = "folder", Name = name, State = Proton.Drive.Sdk.Sync.Client.Contracts.LinkState.Active, ModificationTime = modified };

    [Fact]
    public async Task The_last_shared_page_expires_even_if_every_folder_stops_polling()
    {
        var proton = new HeldFeed();
        var feed = new SharedVolumeEventClient(proton, TimeSpan.FromMilliseconds(250));
        var request = feed.GetEventsAsync("volume", At("before"), TestContext.Current.CancellationToken);
        proton.Answer("before", "after");
        var page = await request;
        await page.DecodeAsync(_ => Task.FromResult<IReadOnlyCollection<EventLogEntry<string>>?>([]), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => feed.SharedPageCount == 0);
        Assert.Single(proton.Asked);
    }

    [Fact]
    public async Task One_verified_page_is_delivered_to_concurrent_readers_and_a_failed_decode_is_retried()
    {
        var proton = new HeldFeed();
        var feed = new SharedVolumeEventClient(proton);
        var reading = feed.GetEventsAsync("volume", At("before"), CancellationToken.None);
        proton.Answer("before", "after");
        var page = await reading;
        var same = await feed.GetEventsAsync("volume", At("before"), CancellationToken.None);
        Assert.Same(page, same);
        Assert.Null(await page.DecodeAsync(_ => Task.FromResult<IReadOnlyCollection<EventLogEntry<string>>?>(null), CancellationToken.None));

        int decodes = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IReadOnlyCollection<EventLogEntry<string>>?> Decode(CancellationToken token)
        {
            Interlocked.Increment(ref decodes);
            await release.Task.WaitAsync(token);
            return [new EventLogEntry<string>(EventLogChangeType.Created) { Id = "item" }];
        }

        var first = page.DecodeAsync(Decode, TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource();
        var leaving = same.DecodeAsync(Decode, cancel.Token);
        var last = same.DecodeAsync(Decode, TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        release.SetResult();

        Assert.Equal("item", Assert.Single((await first)!).Id);
        Assert.Same(await first, await last);
        Assert.Equal(1, decodes);
    }

    private static DriveEventResumeToken At(string anchor) => new() { AnchorId = anchor };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private async Task<IDriveBackend> SignInAsync(Microsoft.Extensions.Logging.ILoggerFactory? logger = null)
    {
        var vault = await SecretVault.OpenAsync(new MemoryKeyring(), Path.Combine(_folder.Path, "vault"), NullLogger.Instance, TestContext.Current.CancellationToken);
        var provider = new ProtonBackendProvider(logger ?? NullLoggerFactory.Instance, new ProtonApiSettings
        {
            SignInPollInterval = TimeSpan.FromMilliseconds(20), TestNetwork = () => new Forwarder(_proton),

            // In proportion: shorter than the time between looks, as 10 seconds is to Proton's 90.
            EventsShareWindow = logger is null ? TimeSpan.FromMilliseconds(150) : TimeSpan.FromSeconds(10),

            // Proton's client waits at least this long between two looks of its own (20 seconds with Proton).
            TestConfiguration = new Dictionary<string, string?> { ["DriveApi:EventsThrottleInterval"] = "00:00:00.1" },
        });

        var start = await provider.BeginSignInAsync(vault, TestContext.Current.CancellationToken);
        _proton.SignInInBrowser(start.Url!);

        return await start.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
    }

    /// <summary>A sync folder's view of the feed: Proton's event client with the folder's own saved place in it.</summary>
    private sealed class Folder
    {
        private int _looks;

        public Folder(IRemoteEventLogClientFactory feeds, string anchor)
        {
            Anchor.Set(anchor);
            Client = feeds.CreateClientForVolume("volume-1", Anchor, Look);
            Client.LogEntriesReceived += (_, e) =>
            {
                // As the engine does once it has taken the changes in: the place in the feed is saved.
                e.ConsiderEventsProcessed();
                Interlocked.Increment(ref _looks);
            };
        }

        public Place Anchor { get; } = new();

        public IEventLogClient<string> Client { get; }

        public int Looks => Volatile.Read(ref _looks);
    }

    private sealed class Place : IRepository<string>
    {
        private volatile string? _value;

        public string? Get() => _value;

        public void Set(string? value) => _value = value;
    }

    /// <summary>Proton's side, answering only when the test says.</summary>
    private sealed class HeldFeed : IVolumeEventClient
    {
        private readonly Dictionary<string, TaskCompletionSource<DriveEvents>> _pending = [];

        public List<string> Asked { get; } = [];

        public Task<DriveEvents> GetEventsAsync(string volumeId, DriveEventResumeToken resumeToken, CancellationToken cancellationToken)
        {
            var anchor = resumeToken.AnchorId!;
            Asked.Add(anchor);
            var answer = new TaskCompletionSource<DriveEvents>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[anchor] = answer;

            // As Proton's client does: a request ends when its token is cancelled.
            return answer.Task.WaitAsync(cancellationToken);
        }

        public void Answer(string anchor, string next, IReadOnlyList<Proton.Drive.Sdk.Sync.Client.Contracts.EventListItem>? events = null) =>
            _pending[anchor].SetResult(events is null ? new DriveEvents(At(next)) : new DriveEvents(At(next), [.. events]));

        public void Fail(string anchor) => _pending[anchor].SetException(new HttpRequestException("no"));
    }
}
