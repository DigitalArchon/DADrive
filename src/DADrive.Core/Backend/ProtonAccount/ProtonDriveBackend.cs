// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Client;
using Proton.Drive.Sdk.Sync.Client.Authentication;
using Proton.Drive.Sdk.Sync.Client.Contracts;
using Proton.Drive.Sdk.Sync.Client.Cryptography;
using Proton.Drive.Sdk.Sync.Client.Volumes.Events;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Client;
using DADrive.Secrets;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>The account as remembered between runs: who it is, and where "My files" is.</summary>
internal sealed record ProtonAccountRecord(string UserId, string Name, string VolumeId, string ShareId, string RootLinkId)
{
    public const string ItemName = VaultRepositoryFactory.ItemPrefix + "account";

    public static ProtonAccountRecord? Load(SecretVault? vault)
    {
        try
        {
            return vault?.ReadString(ItemName) is { } json ? JsonSerializer.Deserialize<ProtonAccountRecord>(json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or VaultItemUnreadableException)
        {
            return null;
        }
    }

    public void Save(SecretVault? vault) => vault?.WriteString(ItemName, JsonSerializer.Serialize(this));
}

/// <summary>A signed-in Proton account, on Proton's own API layer.</summary>
internal sealed class ProtonDriveBackend : IDriveBackend
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromMinutes(1);

    /// <summary>The most held items read again in one round.</summary>
    private const int RecheckedAtOnce = 100;

    internal void SetTransferRates(int upload, int download) => _api.Rates.Set(upload, download);

    private readonly ProtonApi _api;
    private readonly ProtonAccountRecord _account;
    private readonly IAuthenticationService _authentication;
    private readonly IUserClient _users;
    private readonly ILogger _logger;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly SharedPollingEventLogClientFactory _sharedEvents;
    private readonly Lock _browserLock = new();
    private IFileSystemClient<string>? _browserClient;
    private Func<IFileSystemClient<string>, IFileSystemClient<string>> _browserLayer = client => client;
    private int _ended;

    public ProtonDriveBackend(ProtonApi api, ProtonAccountRecord account, ILogger logger)
    {
        _api = api;
        _account = account;
        _logger = logger;
        api.SignatureTimes.UseAccount(account.UserId);
        _authentication = api.Services.GetRequiredService<IAuthenticationService>();
        _users = api.Services.GetRequiredService<IUserClient>();

        FileSystemClients = api.Services.GetRequiredService<IRemoteFileSystemClientFactory>();
        _sharedEvents = new SharedPollingEventLogClientFactory(api.Services.GetRequiredService<IRemoteEventLogClientFactory>());
        EventLogClients = _sharedEvents;
        var sharing = new ProtonDriveSharing(api, account.VolumeId);
        Browser = new ProtonDriveBrowser(BrowserClientAsync, HasNameAsync, new ProtonDriveVersions(api, account.VolumeId), new ProtonDriveTrash(api, account.VolumeId), DocumentKindAsync, sharing, new ProtonDocsReader(api, account.VolumeId), photos: new ProtonPhotos(api),
            computerClient: share => FileSystemClients.CreateClient(new FileSystemClientParameters(account.VolumeId, share)),
            myShare: account.ShareId, myRoot: account.RootLinkId);

        // An item signed by someone not proven an editor of one of the user's shares has the shares looked through first.
        if (api.Services.GetService<Proton.Drive.Sdk.Sync.Client.Cryptography.IAddressKeyProvider>() is TrustedAddressKeys keys)
        {
            keys.ProveMembers = async cancellationToken =>
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
                await BrowserClientAsync(both.Token).ConfigureAwait(false);
                await sharing.ProveMembersAsync(both.Token).ConfigureAwait(false);
            };
        }

        _authentication.SessionEndedImplicitly += OnSessionEnded;
        ProtonClock.Shared.SkewChanged += OnClockChanged;
        api.Reach.Changed += OnReachChanged;
        api.Changes.Changed += OnClockChanged;
        api.HeldItems.Released += OnHeldItemReleased;
    }

    /// <summary>How long handing a released item back to the sync folders may take before it is left to the hourly recheck.</summary>
    private static readonly TimeSpan HandBackLimit = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A held item reads correctly now. Whoever read it (the Drive page, "Check my Drive", another sync folder's engine),
    /// the sync folder that held it is told, as the hourly recheck tells it: through the change feed, which every sync
    /// folder reads. Otherwise that folder kept the version from before the hold, said nothing, and a later edit here
    /// went up over the newer one (sync-failure review of 6 December, item 19). Told again when the folder itself read it
    /// (it then sees nothing new), and for an item the feed said was removed (it is not there to be told of).
    /// </summary>
    private void OnHeldItemReleased(object? sender, string linkId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                limit.CancelAfter(HandBackLimit);
                await RecheckAsync([linkId], limit.Token).WaitAsync(HandBackLimit + TimeSpan.FromSeconds(5), limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Read again with the held ones at the next recheck only if held again; the item reads correctly now.
                _logger.LogInformation("An item released from being held could not be handed to the sync folders: {ExceptionType}", ex.GetType().Name);
            }
        });
    }

    /// <summary>What is said while a started session gets no answer from Proton.</summary>
    internal const string UnreachableText = "Proton cannot be reached from this computer: it may be offline. Syncing goes on by itself when it can.";

    /// <summary>
    /// A session that was started goes on getting no answer, or gets one again. (Before it has started, the start says
    /// what is wrong itself.)
    /// </summary>
    private void OnReachChanged(object? sender, EventArgs e)
    {
        if (_ready.Task.IsCompletedSuccessfully && Volatile.Read(ref _ended) == 0)
        {
            SetConnectionProblem(_api.Reach.Unreachable ? UnreachableText : null);
        }
    }

    public event EventHandler<string>? Ended;

    public event EventHandler? ConnectionChanged;

    public string Kind => "proton";

    public string AccountId => _account.UserId;

    public string AccountName => ProtonBackendProvider.ShownName(_account.Name);

    public string VolumeId => _account.VolumeId;

    public string ShareId => _account.ShareId;

    /// <summary>
    /// The share an item is read through: a Computer's own for an item in a Computer, My files' for the rest. Proton reads
    /// an item only through the share it is in, and what is known here of a Computer's items is its sync folders' tops
    /// and what the Drive page or a path has shown since the start: an item deeper in, held by its folder's engine, was
    /// read again (or passed on, once accepted) through My files' share, answered "not there", and never synced. So,
    /// where there is a Computer it may be in, Proton is asked which share the item is in, as Proton's SDK asks. Only an
    /// answer naming a share known here, or Proton's "not found", is taken; any other (an error, no share named) throws
    /// <see cref="ShareNotKnownException"/>: the item was not asked about. Read through My files' share on such an answer,
    /// an accepted change in a Computer was answered "not there" and dropped for good (review of 18dedea, finding 3).
    /// </summary>
    private async Task<string> ShareForAsync(string id, CancellationToken cancellationToken)
    {
        var browser = (ProtonDriveBrowser)Browser;
        if (browser.ComputerShare(id) is { } known)
        {
            return known;
        }

        if (!browser.KnowsComputers)
        {
            return ShareId;
        }

        var http = _api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(Proton.Drive.Sdk.Sync.Client.Configuration.ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"volumes/{Uri.EscapeDataString(VolumeId)}/links/{Uri.EscapeDataString(id)}/context");

        // As Proton's own requests are marked: the session is filled in further down the chain.
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(64 * 1024, () => new InvalidDataException("The answer for an item's share is larger than any real one"));
        await body.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
        JsonElement answer;
        try
        {
            using var json = JsonDocument.Parse(limited.ToArray());
            answer = json.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new ShareNotKnownException((int)response.StatusCode);
        }

        if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("Code", out var code) && code.ValueKind == JsonValueKind.Number
            && code.TryGetInt32(out var number) && number == (int)ResponseCode.DoesNotExist)
        {
            // Not on the Drive at all: read through My files' share for its own answer, which says so.
            return ShareId;
        }

        var share = response.IsSuccessStatusCode && answer.ValueKind == JsonValueKind.Object
            && answer.TryGetProperty("ContextShareID", out var named) && named.ValueKind == JsonValueKind.String
            ? named.GetString()
            : null;
        if (share == ShareId)
        {
            return ShareId;
        }

        // Only a share known here: My files', or a Computer's that a sync folder is in. The engine that held the item is
        // one of those. Any other answer, or none, says nothing of where the item is: it is asked about again later.
        if (share is null || !browser.IsComputerShare(share))
        {
            throw new ShareNotKnownException((int)response.StatusCode);
        }

        try
        {
            browser.RememberComputer(id, share);
        }
        catch (DADrive.Ipc.ServiceException)
        {
            // Known as another Computer's meanwhile: that is the share.
            return browser.ComputerShare(id) ?? ShareId;
        }

        return share;
    }

    public string RootFolderId => _account.RootLinkId;

    public IRemoteFileSystemClientFactory FileSystemClients { get; }

    public IRemoteEventLogClientFactory EventLogClients { get; }

    public IDriveBrowser Browser { get; }

    public Task<IDisposable> QuietUploadsAsync() => _api.Commits.QuietAsync();

    /// <summary>
    /// Whether a folder holds something of the name: Proton's own question before it names a new file ("is this name
    /// free here?"), answered from the folder's name hashes. One small request, however much the folder holds.
    /// </summary>
    private async Task<bool> HasNameAsync(string folderId, string name, CancellationToken cancellationToken)
    {
        if (!Proton.Drive.Sdk.Nodes.NodeUid.TryParse($"{_account.VolumeId}~{folderId}", out var folder) || folder is not { } uid)
        {
            throw new ArgumentException("Not a Drive folder's ID", nameof(folderId));
        }

        var client = _api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.Sdk.ISdkClientFactory>().GetOrCreateClient();
        var free = await client.GetAvailableNameAsync(uid, name, Proton.Drive.Sdk.Nodes.AvailableNameTarget.File, cancellationToken).ConfigureAwait(false);

        return !string.Equals(free, name, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the Drive calls the item a Proton Doc or Sheet: one request for the item's own details (none when
    /// Proton's client has them already).
    /// </summary>
    private async Task<string?> DocumentKindAsync(string id, CancellationToken cancellationToken)
    {
        if (!Proton.Drive.Sdk.Nodes.NodeUid.TryParse($"{_account.VolumeId}~{id}", out var parsed) || parsed is not { } uid)
        {
            return null;
        }

        var client = _api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.Sdk.ISdkClientFactory>().GetOrCreateClient();
        var node = await client.GetNodeAsync(uid, cancellationToken).ConfigureAwait(false);

        return node is Proton.Drive.Sdk.Nodes.FileNode file ? ProtonDocuments.KindOf(file.MediaType) : null;
    }


    public string? ConnectionProblem { get; private set; }

    public IReadOnlyList<HeldDriveItem> HeldItems => _api.HeldItems.Items;

    public IReadOnlyList<string> ChangedKeys => _api.Pins.WithChangedKeys;

    public bool TrustChangedKeys(string email)
    {
        if (!_api.Pins.TrustChanged(email))
        {
            return false;
        }

        // Their keys are trusted now: someone a look could not prove for that is looked for again at once, not after its wait.
        AddressKeys()?.LookAgainSoon();

        return true;
    }

    public void LookForEditorsAgain() => AddressKeys()?.LookAgainSoon();

    public bool CheckEditorRoles
    {
        get => _api.Pins.CheckRoles;
        set
        {
            var was = _api.Pins.CheckRoles;
            _api.Pins.CheckRoles = value;
            if (value && !was)
            {
                // Turned on: the shares are looked through now (once the Drive is open), so that someone DA Drive did not
                // make an editor is asked about at once, not only when something of theirs is next read.
                AddressKeys()?.LookNow();
            }
            else
            {
                AddressKeys()?.LookAgainSoon();
            }
        }
    }

    private TrustedAddressKeys? AddressKeys() => _api.Services.GetService<Proton.Drive.Sdk.Sync.Client.Cryptography.IAddressKeyProvider>() as TrustedAddressKeys;

    public IReadOnlyList<string> EditorsToConfirm => _api.Pins.EditorsToConfirm;

    public bool AnswerAboutEditor(string email, bool editor) => _api.Pins.AnswerAboutEditor(email, editor);

    public event EventHandler? ChangedKeysChanged
    {
        add => _api.Pins.Changed += value;
        remove => _api.Pins.Changed -= value;
    }

    public event EventHandler? EditorsProven
    {
        add => _api.Pins.MembersChanged += value;
        remove => _api.Pins.MembersChanged -= value;
    }

    public event EventHandler? HeldItemsChanged
    {
        add => _api.HeldItems.Changed += value;
        remove => _api.HeldItems.Changed -= value;
    }

    public void RestoreHeldItems(IReadOnlyList<HeldDriveItem> items) => _api.HeldItems.Restore(items);

    /// <summary>
    /// Has the held items read again, with every check, in case what held them has passed: the account's addresses and
    /// keys are listed afresh (a key made on another device since), then each item, as it is now, goes into the change
    /// feed as changed. One that passes leaves the list, and the engine takes it up as any change; one that does not
    /// stays held. One the Drive says is not there stays too, saying so, until the feed's removal of it comes.
    /// </summary>
    public Task RecheckHeldItemsAsync(CancellationToken cancellationToken) => RecheckAsync([.. HeldItems.Take(RecheckedAtOnce).Select(item => item.Id)], cancellationToken);

    public Task RecheckHeldItemAsync(string linkId, CancellationToken cancellationToken) =>
        RecheckAsync([.. HeldItems.Where(item => item.Id == linkId).Select(item => item.Id)], cancellationToken);

    public bool AcceptEarlierVersion(string linkId)
    {
        if (!HeldItems.Any(item => item.Id == linkId && HeldDriveItems.IsEarlierVersion(item.Reason)))
        {
            return false;
        }

        // The version the Drive has now is taken as seen when the file is next read; any later one is newer than it.
        _api.SignatureTimes.Forget(linkId, SignedPart.Version);
        _logger.LogInformation("A held file's earlier version is taken for its current one, on the user's word");

        return true;
    }

    public bool AcceptUnverified(string linkId)
    {
        if (HeldItems.FirstOrDefault(item => item.Id == linkId) is not { Acceptable: { Count: > 0 } parts })
        {
            return false;
        }

        _api.AcceptedParts.Accept(linkId, parts);
        _logger.LogInformation("A held item's {Count} unverified parts are taken as they are, on the user's word", parts.Count);

        return true;
    }

    public IReadOnlyList<(string LinkId, Proton.Drive.Sdk.Nodes.UnverifiedPart Part)> AcceptedParts => _api.AcceptedParts.All;

    public void RestoreAcceptedParts(IReadOnlyList<(string LinkId, Proton.Drive.Sdk.Nodes.UnverifiedPart Part)> accepted) => _api.AcceptedParts.Restore(accepted);

    public void ChangedHere() => (_api.Services.GetRequiredService<IVolumeEventClient>() as SharedVolumeEventClient)?.Changed();

    private async Task RecheckAsync(List<string> held, CancellationToken cancellationToken)
    {
        if (held.Count == 0 || _api.Services.GetRequiredService<IVolumeEventClient>() is not SharedVolumeEventClient feed)
        {
            return;
        }

        _api.Services.GetRequiredService<IAddressKeyProvider>().ClearUserAddressesCache();
        var links = _api.Services.GetRequiredService<ILinkApiClient>();
        var items = new List<EventListItem>();
        foreach (var id in held)
        {
            try
            {
                // Read for its code: Proton says "not found" with an error status, which the client otherwise throws as
                // an exception of its own. That is the server's word alone, and taking the item off the list on it let
                // a server switch the warning off: it stays, said to be gone, until the feed's removal of it comes.
                var share = await ShareForAsync(id, cancellationToken).ConfigureAwait(false);
                var response = await links.GetLinkAsync(share, id, cancellationToken).Safe().ConfigureAwait(false);
                if (response.Code == ResponseCode.DoesNotExist)
                {
                    _api.HeldItems.SaidGone(id);

                    continue;
                }

                if (response.Link is not { } link || !string.Equals(link.Id, id, StringComparison.Ordinal))
                {
                    // Tried again at the next round.
                    _logger.LogInformation("A held item was answered for with code {Code} and no item of its own", (int)response.Code);

                    continue;
                }

                items.Add(new EventListItem
                {
                    Id = "dadrive-recheck-" + id,
                    Type = EventType.UpdateMetadata,
                    CreateTime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Link = link,
                    ContextShareId = share,
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Tried again at the next round.
                _logger.LogInformation("A held item could not be fetched to be read again: {ExceptionType}", ex.GetType().Name);
            }
        }

        feed.Recheck(VolumeId, items);
    }

    public TimeSpan? ClockSkew => ProtonClock.Shared.IsSkewed ? ProtonClock.Shared.Skew : null;

    public TimeSpan? TimeAheadOfHere => ProtonClock.Shared.Skew;

    public ProtonChangeSignal? ProtonChange => _api.Changes.Seen;

    public bool ProtonTakesThisApp => _api.Changes.TakesThisApp;

    internal ProtonApi Api => _api;

    public async Task<IPublicLink> OpenPublicLinkAsync(PublicLinkAddress address, string? password, CancellationToken cancellationToken) =>
        await ProtonPublicLink.OpenAsync(_api, address, password, cancellationToken).ConfigureAwait(false);

    public Task<bool> PublicLinkNeedsPasswordAsync(PublicLinkAddress address, CancellationToken cancellationToken) =>
        ProtonPublicLink.NeedsPasswordAsync(_api, address, cancellationToken);

    /// <summary>Marks the session as started (just signed in).</summary>
    public void SetReady() => _ready.TrySetResult();

    /// <summary>Resumes the stored session in the background, retrying while Proton cannot be reached.</summary>
    public void ResumeInBackground() => _ = ResumeAsync();

    public Task WaitUntilReadyAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    public async Task<StorageUse> GetStorageUseAsync(CancellationToken cancellationToken)
    {
        var user = await _users.GetUserAsync(cancellationToken).ConfigureAwait(false);

        return new StorageUse(user.SplitStorageUsedSpace, user.MaxDriveSpace);
    }

        /// <summary>
    /// Ends the session on Proton's side and forgets it here. Gives up waiting for Proton after the limit; and whatever
    /// else goes wrong ending it, it is forgotten here all the same, as when Proton is slow.
    /// </summary>
    /// <returns>Whether Proton confirmed that the session has ended: if not, it may still be valid there.</returns>
    public async Task<bool> SignOutAsync(TimeSpan limit)
    {
        Api.SignOuts.Forget();
        try
        {
            await _authentication.EndSessionAsync().WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Proton did not answer the sign-out in time; the session is forgotten here regardless");

            return false;
        }
        catch (Exception ex)
        {
            // Taken as a time-out is: signing out here must not depend on Proton.
            _logger.LogWarning("Ending the session at Proton failed ({ExceptionType}); the session is forgotten here regardless", ex.GetType().Name);

            return false;
        }

        // Proton's code ends without a word when its request did not reach Proton, or Proton refused it.
        if (Api.SignOuts.Outcome == false)
        {
            _logger.LogWarning("Proton could not be reached to end the session, or refused; the session is forgotten here regardless");

            return false;
        }

        return true;
    }

    /// <summary>
    /// The clocks came to differ too much, or agree again; or Proton changed something this build cannot follow: as much a
    /// change in the connection as any.
    /// </summary>
    private void OnClockChanged(object? sender, EventArgs e) => ConnectionChanged?.Invoke(this, EventArgs.Empty);

    public async ValueTask DisposeAsync()
    {
        ProtonClock.Shared.SkewChanged -= OnClockChanged;
        _api.Reach.Changed -= OnReachChanged;
        _api.Changes.Changed -= OnClockChanged;
        _authentication.SessionEndedImplicitly -= OnSessionEnded;
        _api.HeldItems.Released -= OnHeldItemReleased;
        await _stopping.CancelAsync().ConfigureAwait(false);
        _ready.TrySetCanceled();
        _sharedEvents.Dispose();
        await _api.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The browser's client to the Drive, made once the session has started. Proton's API layer replaces its Drive
    /// client, and closes that client's cache, when a session starts: a client taken before then (as on a resume,
    /// where the backend exists before the stored session is started again) fails on every upload and download.
    /// The sync engines take theirs once the backend is ready, for the same reason.
    /// </summary>
    public void UseBrowserLayer(Func<IFileSystemClient<string>, IFileSystemClient<string>> layer)
    {
        lock (_browserLock)
        {
            _browserLayer = layer;
            _browserClient = null;
        }
    }

    /// <summary>
    /// Puts each item, as it is now (or as gone), in the change feed's next answer, as the held items' recheck does: the
    /// engines then take it up like any change, through every check.
    /// </summary>
    /// <summary>
    /// Whether an answer is the client's own for a request that did not reach the Drive, or that the Drive could not
    /// answer then (overloaded, the session not accepted): no answer about the item itself. Nor is an answer whose
    /// content could not be read: the client gives it as its HTTP status, a success one, where the Drive's own codes
    /// are 1000 and up (Proton's client counts output that is not JSON as a server error too). Such an answer, cut off
    /// part-way, counted as a try.
    /// </summary>
    internal static bool CouldNotBeAsked(ResponseCode code) =>
        code is ResponseCode.NetworkError or ResponseCode.ServerError or ResponseCode.Timeout or ResponseCode.Offline
            or ResponseCode.Unknown or ResponseCode.TooManyRequests or ResponseCode.Unauthorized
        || (int)code is >= 200 and < 300;

    public IReadOnlySet<(string LinkId, string RevisionId)> UnrecordedUploads => _api.CommitNotes?.Left ?? new HashSet<(string, string)>();

    public async Task<ReleaseResult> ReleaseAsync(IReadOnlyList<(string Id, bool Removed)> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0 || _api.Services.GetRequiredService<IVolumeEventClient>() is not SharedVolumeEventClient feed)
        {
            return ReleaseResult.Nothing;
        }

        var links = _api.Services.GetRequiredService<ILinkApiClient>();
        var now = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var events = new List<EventListItem>();
        List<string> asked = [], tried = [], gone = [], passed = [];
        var cutShort = false;
        foreach (var (id, removed) in items)
        {
            asked.Add(id);
            Link? link = null;

            // A removal is not read: the engine takes it by the item's ID alone.
            var share = ((ProtonDriveBrowser)Browser).ComputerShare(id) ?? ShareId;
            if (!removed)
            {
                LinkResponse response;
                try
                {
                    // Read for its code: Proton says "not found" with an error status, which the client otherwise
                    // throws as an exception of its own, and such an item was tried again for ever.
                    share = await ShareForAsync(id, cancellationToken).ConfigureAwait(false);
                    response = await links.GetLinkAsync(share, id, cancellationToken).Safe().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The time for this go is up (or the service is stopping): what was fetched so far is passed on
                    // all the same, and the rest waits for the next go. Thrown away whole, a list too long for one
                    // go was fetched from its start again every time and never reached an engine.
                    cutShort = true;

                    break;
                }
                catch (Exception ex)
                {
                    // Proton could not be reached: not a try. Taken up at the next go.
                    _logger.LogInformation("An item could not be fetched to be passed on: {ExceptionType}", ex.GetType().Name);

                    continue;
                }

                if (CouldNotBeAsked(response.Code))
                {
                    // Proton's client turns a failed connection, a time-out, an open circuit and a server error into
                    // codes of its own, and Safe gives them as an answer: none is the Drive's word on the item, and
                    // counted as a try, an hour offline gave up a change the user had accepted.
                    _logger.LogInformation("An item could not be fetched to be passed on: code {Code}", (int)response.Code);

                    continue;
                }

                if (response.Code == ResponseCode.DoesNotExist)
                {
                    // Not passed on as removed: that would remove it here on the server's word alone, past the hold
                    // that removals the other computers did not record are under. If it is removed, the change feed
                    // says so, and that is held like any removal.
                    gone.Add(id);

                    continue;
                }

                tried.Add(id);
                if (response.Link is not { } answered || !string.Equals(answered.Id, id, StringComparison.Ordinal))
                {
                    _logger.LogInformation("An item to be passed on was answered for with code {Code} and no item of its own", (int)response.Code);

                    continue;
                }

                link = answered;
            }
            else
            {
                tried.Add(id);
            }

            passed.Add(id);
            events.Add(new EventListItem
            {
                Id = "dadrive-release-" + id,
                Type = link is null ? EventType.Delete : EventType.UpdateMetadata,
                CreateTime = now,
                Link = link ?? new Link { Id = id },
                ContextShareId = share,
            });
        }

        feed.Recheck(VolumeId, events);

        return new ReleaseResult(asked, tried, gone, cutShort) { Passed = passed };
    }

    internal IFileSystemClient<string> RoutedClient() => ((ProtonDriveBrowser)Browser).Route(
        FileSystemClients.CreateClient(new FileSystemClientParameters(_account.VolumeId, _account.ShareId)));

    private async Task<IFileSystemClient<string>> BrowserClientAsync(CancellationToken cancellationToken)
    {
        await WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);

        lock (_browserLock)
        {
            return _browserClient ??= _browserLayer(RoutedClient());
        }
    }

    private async Task ResumeAsync()
    {
        var stopping = _stopping.Token;
        var wait = FirstRetry;
        while (!stopping.IsCancellationRequested)
        {
            StartSessionResult? result = null;

            // Each attempt with a token of its own, ended when the attempt is given up on. An attempt that was only
            // no longer waited for went on by itself (on a network that drops packets, up to four times half a
            // minute), and when it came through after a later one had, it started Proton's session a second time
            // under engines that were already running: every upload and download then failed until a restart.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var starting = _authentication.StartSessionAsync(attempt.Token);
            try
            {
                result = await starting.WaitAsync(AttemptLimit, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (TimeoutException)
            {
                await attempt.CancelAsync().ConfigureAwait(false);
                _ = starting.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                _logger.LogInformation("Resuming the Proton session was given up on after {Limit} s; it is tried again", (int)AttemptLimit.TotalSeconds);
            }
            catch (Exception ex)
            {
                // Whatever went wrong, the loop goes on: a resumed session must never silently stop trying.
                _logger.LogInformation("Resuming the Proton session failed: {ExceptionType}", ex.GetType().Name);
            }

            if (result is { IsSuccess: true })
            {
                if (result.UserId is { } userId && userId != _account.UserId)
                {
                    End("The stored session belongs to another account. Sign in again.");

                    return;
                }

                SetConnectionProblem(null);
                _ready.TrySetResult();

                return;
            }

            if (result is { Code: StartSessionResultCode.SignInRequired })
            {
                End("Your Proton session has ended (signed out elsewhere, or the password was changed). Sign in again to go on syncing.");

                return;
            }

            // Proton's own words are not shown (a server could say anything there); its code is, as a number.
            SetConnectionProblem(result?.Response is { Code: not ResponseCode.Success } response
                ? $"Proton could not be reached (its answer: {(int)response.Code}); trying again."
                : "Proton could not be reached; trying again.");

            try
            {
                await Task.Delay(wait, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, LastRetry.Ticks));
        }
    }

    private void OnSessionEnded(object? sender, ApiResponse response)
    {
        var reason = response.Code switch
        {
            ResponseCode.AccountDeleted or ResponseCode.AccountDisabled => "The Proton account is disabled or deleted.",
            _ => "Your Proton session has ended (signed out elsewhere, or the password was changed). Sign in again to go on syncing.",
        };

        End(reason);
    }

    private void End(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }

        _logger.LogWarning("The Proton session ended: {Reason}", reason);
        _ready.TrySetException(new SignInException(reason));
        Ended?.Invoke(this, reason);
    }

    private void SetConnectionProblem(string? problem)
    {
        if (problem == ConnectionProblem)
        {
            return;
        }

        ConnectionProblem = problem;
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Proton's answer said nothing of which share an item is in: the item was not asked about (it is again later).</summary>
internal sealed class ShareNotKnownException(int status) : IOException($"Which share an item is in could not be learnt (HTTP {status})");
