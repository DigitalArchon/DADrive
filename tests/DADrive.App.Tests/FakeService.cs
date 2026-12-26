// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>A stand-in for the sync service: a state to show, and answers to the calls the screens make.</summary>
internal sealed class FakeService : IServiceClient
{
    public static readonly DateTime Now = DateTime.UtcNow;

    public List<(string Method, object? Parameters)> Calls { get; } = [];

    /// <summary>Where on the Drive each request that says so is about, for the activity list: left out of <see cref="Calls"/>.</summary>
    public List<(string Method, DrivePlace? Place)> Places { get; } = [];

    private object? Placeless(string method, object? parameters)
    {
        var (place, rest) = parameters switch
        {
            UploadRequest r => (r.Place, r with { Place = null }),
            UploadSharedVersionRequest r => (r.Place, r with { Place = null }),
            DownloadRequest r => (r.Place, r with { Place = null }),
            VersionDownloadRequest r => (r.Place, r with { Place = null }),
            VersionRestoreRequest r => (r.Place, r with { Place = null }),
            NotEncryptedRequest r => (r.Place, (object)(r with { Place = null })),
            _ => (null, null),
        };
        if (rest is null)
        {
            return parameters;
        }

        Places.Add((method, place));

        return rest;
    }

    /// <summary>What a save of the full list answers: whether the disk said it was written through.</summary>
    public bool ReportWrittenThrough { get; set; } = true;

    public Dictionary<string, byte[]> Thumbnails { get; } = [];

    public Dictionary<string, List<DriveItemInfo>> Drive { get; } = new()
    {
        ["root"] =
        [
            new("docs", "root", "Documents", true, null, Now.AddDays(-2)),
            new("photos", "root", "Photos", true, null, Now.AddDays(-20)),
            new("music", "root", "Music", true, null, Now.AddDays(-90)),
            new("f1", "root", "Budget 2026.ods", false, 48_211, Now.AddHours(-5)),
            new("f2", "root", "Passport scan.pdf", false, 2_402_118, Now.AddDays(-40)),
            new("f3", "root", "notes.md", false, 3_120, Now.AddMinutes(-12)),
        ],
        ["docs"] = [new("taxes", "docs", "Taxes", true, null, Now.AddDays(-3)), new("w", "docs", "Welcome.txt", false, 120, Now.AddDays(-3))],
        ["photos"] = [],
        ["music"] = [],
        ["taxes"] = [],
    };

    /// <summary>The DA Drive code the service answers with.</summary>
    public string Code { get; set; } = "7KQM-XR2P-0000-1111-2222-3333-4444-5555";

    public event EventHandler? Changed;

    public ConnectionStatus Status { get; set; } = ConnectionStatus.Connected;

    public string? Problem { get; set; }

    public ServiceState? State { get; set; } = SignedOut();

    public static ServiceState SignedOut() => new(
        OverallStatus.NotSyncing,
        new AccountInfo(false, null, "proton", false, null, null, null, null),
        [],
        [],
        [],
        [],
        [],
        new SettingsInfo(false, 90, 100, 10, DetailedLogPath: "/home/me/.local/state/dadrive/daemon-detailed.log"),
        null,
        ServiceVersion: BuildInfo.Version);

    public static ServiceState Busy() => new(
        OverallStatus.Syncing,
        new AccountInfo(true, "jamie@example.com", "proton", false, null, null, 1_480_000_000_000, 3_000_000_000_000),
        [
            new FolderInfo(1, "/home/jamie/Documents", "docs", "Documents", false, FolderStatus.Syncing, null, ItemsLeft: 2_340, ItemsToSync: 9_000),
            new FolderInfo(2, "/home/jamie/Pictures/Camera", "photos", "Photos", false, FolderStatus.UpToDate, null),
            new FolderInfo(3, "/mnt/data/Music", "music", "Music", true, FolderStatus.Paused, null),
        ],
        [
            new ActivityInfo(1, "Quarterly report.odt", "Work", TransferDirection.Upload, ActivityStatus.InProgress, 0.62, 4_800_000, null, Now),
            new ActivityInfo(2, "IMG_20261128_141502.jpg", "2026/11", TransferDirection.Download, ActivityStatus.InProgress, 0.18, 6_100_000, null, Now),
            new ActivityInfo(1, "notes.md", string.Empty, TransferDirection.Upload, ActivityStatus.Done, 1, 3_120, null, Now.AddMinutes(-3)),
            new ActivityInfo(1, "old draft.odt", "Work", TransferDirection.RemoveFromDrive, ActivityStatus.Done, 1, null, null, Now.AddMinutes(-9)),
            new ActivityInfo(2, "IMG_20261127_090211.jpg", "2026/11", TransferDirection.Download, ActivityStatus.Done, 1, 5_200_000, null, Now.AddHours(-2)),
            new ActivityInfo(1, "locked.xlsx", "Work", TransferDirection.Upload, ActivityStatus.Failed, 0, 12_000, "The file is in use", Now.AddHours(-3)),
            new ActivityInfo(2, "2026", string.Empty, TransferDirection.Download, ActivityStatus.Done, 1, null, null, Now.AddHours(-4), IsFolder: true),
        ],
        [],
        [],
        [],
        new SettingsInfo(false, 90, 100, 10, DetailedLogPath: "/home/me/.local/state/dadrive/daemon-detailed.log"),
        null,
        ServiceVersion: BuildInfo.Version);

    public static ServiceState NeedsAttention() => Busy() with
    {
        Status = OverallStatus.NeedsAttention,
        HeldFolderRemovals = [new HeldFolderRemovalInfo("taxes", "Taxes", Now.AddMinutes(-1), FolderId: 1)],
        HeldMassRemovals = [new HeldMassRemovalInfo("ToDrive", 1, 37, 412, Now.AddMinutes(-2))],
    };

    public void Set(ServiceState state)
    {
        State = state;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task ConnectAsync()
    {
        Changed?.Invoke(this, EventArgs.Empty);

        return Task.CompletedTask;
    }

    public Task<T?> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Calls.Add((method, Placeless(method, parameters)));
        if (parameters is null && Refusals.TryGetValue((method, string.Empty), out var refused))
        {
            return Task.FromException<T?>(new ServiceException(refused));
        }

        if (Held.TryGetValue(method, out var held))
        {
            return AnsweredWhenLetGoAsync<T>(method, parameters, timeout, held, cancellationToken);
        }

        if (FailsAfter.TryGetValue(method, out var fails))
        {
            if (fails.Answered <= 0)
            {
                return Task.FromException<T?>(new ServiceUnavailableException(fails.Said));
            }

            FailsAfter[method] = (fails.Answered - 1, fails.Said);
        }

        object? result = method switch
        {
            Methods.StartPrivateSave => Guid.NewGuid(),
            Methods.PrivateSaveStatus => new TransferInfo(1, "Saving a private copy", TransferDirection.Other,
                ((PrivateSaveRequest)parameters!).Stop ? ActivityStatus.Cancelled : ActivityStatus.InProgress, 0.4, null),
            Methods.DriveRoot => "root",
            Methods.DriveThumbnail => Thumbnails.GetValueOrDefault(((RemoteIdRequest)parameters!).Id),
            Methods.ListDrive => Drive.GetValueOrDefault(((RemoteIdRequest)parameters!).Id, []),
            Methods.StartListing => StartListing(((RemoteIdRequest)parameters!).Id),
            Methods.StartTrashListing => StartTrashListing(),
            Methods.RestoreFromTrash or Methods.DeleteFromTrash => OutOfTrash((RemoteIdsRequest)parameters!),
            Methods.ListingPage => Page((ListingPageRequest)parameters!),
            Methods.ListVersions => new DriveVersionsInfo(Versions.GetValueOrDefault(((RemoteIdRequest)parameters!).Id, []), !VersionsNotWhole.Contains(((RemoteIdRequest)parameters!).Id)),
            Methods.DocumentAddress => DocumentAddresses.GetValueOrDefault(((RemoteIdRequest)parameters!).Id) ?? throw new ServiceException("That is not a Proton Doc or Sheet on your Drive."),
            Methods.DocumentKind => DocumentAddresses.GetValueOrDefault(((RemoteIdRequest)parameters!).Id) is { } address
                ? (address.Contains("type=sheet", StringComparison.Ordinal) ? "sheet" : "doc")
                : null,
            Methods.ExportDocument => DocumentExports.GetValueOrDefault(((DocumentExportRequest)parameters!).Id) ?? throw new ServiceException("That is not a Proton Doc or Sheet on your Drive."),
            Methods.OpenPublicLink => OpenLink((PublicLinkRequest)parameters!),
            Methods.DownloadPublicLink => DownloadLink((PublicLinkDownloadRequest)parameters!),
            Methods.SetPhotosFavourite or Methods.AddToAlbum => Array.Empty<string>(),
            Methods.RemoveFromAlbum => FailedAlbumRemovals,
            Methods.CreateAlbum => "album:new",
            Methods.RenameAlbum or Methods.DeleteAlbum => null,
            Methods.ImportPhotos => 78,
            Methods.DrivePath => Paths.GetValueOrDefault(((RemoteIdRequest)parameters!).Id) ?? throw new ServiceException("Where this folder is on the Drive could not be made out."),
            Methods.DriveItemOfPath => DriveItems.GetValueOrDefault(((LocalPathRequest)parameters!).Path) ?? throw new ServiceException("That is not in one of DA Drive's sync folders."),
            Methods.EncryptIntoFolder => 41,
            Methods.CheckCache => ((CacheRequest)parameters!).Trim
                ? new CacheUsageInfo(20, 10, 25, 10, 10, 20, false)
                : new CacheUsageInfo(40, 10, 5, 30, 10, 0, false),
            Methods.ResumeTransfer => 9,
            Methods.SaveRestoreReport => new ReportSavedInfo(((ReportSaveRequest)parameters!).Path, ReportWrittenThrough),
            Methods.GetDriveLink => Links.GetValueOrDefault(((RemoteIdRequest)parameters!).Id),
            Methods.ListPeople => People.GetValueOrDefault(((RemoteIdRequest)parameters!).Id) ?? [],
            Methods.ShareWith => Invite((ShareWithRequest)parameters!),
            Methods.ListInvitations => ListInvitations(),
            Methods.ListSharedWithMe => SharedWithMe,
            Methods.ListShared => SharedByMe,
            Methods.TopFolderQuestion => TopQuestions.GetValueOrDefault(((RemoteIdRequest)parameters!).Id),
            Methods.ListSharedIds => SharedByMe.Select(i => i.Id).ToList(),
            Methods.CreateDriveLink => Links[((DriveLinkRequest)parameters!).Id] = new DriveLinkInfo($"https://drive.proton.me/urls/TOKEN{Links.Count + 1}#abcdefGHIJ12", Now, ((DriveLinkRequest)parameters).ExpiresUtc, ((DriveLinkRequest)parameters).Password is not null),
            Methods.UpdateDriveLink => Links[((DriveLinkRequest)parameters!).Id] = LinkChanged(Links[((DriveLinkRequest)parameters).Id], (DriveLinkRequest)parameters),
            Methods.PreviewEncryptedFolder => EncryptedPreviews.GetValueOrDefault(((FolderRequest)parameters!).RemoteFolderId) ?? new EncryptedFolderPreview("K7QP", null),
            Methods.SurveyNotEncrypted => Surveys.GetValueOrDefault(((RemoteIdRequest)parameters!).Id) ?? throw new ServiceException("This item is not in an encrypted folder: it is handled like any other."),
            Methods.PreviewFolder => new FolderPreview(null, 214, false, 3),
            Methods.PreviewArchive => ArchivePreviewOf((ArchivePreviewRequest)parameters!),
            Methods.ListDriveArchives => DriveArchives,
            Methods.DownloadFolder => FolderDownloadId,
            Methods.Upload or Methods.UploadFolder => 79,
            Methods.ArchiveFolder => ArchiveMade((ArchiveRequest)parameters!),
            Methods.ArchiveSheet => new ArchiveSheet("Tax papers", "At the top of your Drive, as the encrypted folder \"Tax papers\"", new string('h', 122), "QF4T", OwnCode: true),
            Methods.CreateDriveFolder => "new-folder",
            Methods.CreateCode or Methods.ShowCode => new CodeAnswer(Code),
            Methods.ShowRecoverySheet => new RecoverySheet(Code, [new RecoverySheetFolder("Private", new string('h', 110))]),
            Methods.HistoryBegins => HistoryBegins,
            Methods.VersionLimits => VersionLimits,
            _ => null,
        };

        return Task.FromResult((T?)result);
    }

    /// <summary>What looking at an encrypted folder before adding it says, by the folder's ID; check letters K7QP if not given.</summary>
    /// <summary>The archives found on the Drive, as the service lists them.</summary>
    public List<DriveArchiveInfo> DriveArchives { get; } = [];

    /// <summary>The transfer a folder download is answered with.</summary>
    public int FolderDownloadId { get; set; }

    /// <summary>The ID of "Archives" at the top of the Drive while it is to be asked about; null once answered, or if it is not there.</summary>
    public string? ArchivesToAsk { get; set; }

    private ArchivePreview ArchivePreviewOf(ArchivePreviewRequest request) => new(
        null,
        42,
        false,
        request.Encryption == ArchiveEncryption.None ? $"In \"Archives\" at the top of your Drive, as \"{request.Name}\"" : $"At the top of your Drive, as the encrypted folder \"{request.Name}\"",
        request.Encryption == ArchiveEncryption.None ? ArchivesToAsk : null);

    private FolderInfo ArchiveMade(ArchiveRequest request) =>
        new(40, request.LocalPath, "archive-40", request.Name, false, FolderStatus.Starting, null, Encrypted: request.Encryption != ArchiveEncryption.None,
            Archive: new ArchiveInfo(Now, null, request.Encryption, KeyKept: request.KeepKey, ForgetKey: !request.KeepKey));

    public Dictionary<string, EncryptedFolderPreview> EncryptedPreviews { get; } = [];

    /// <summary>What a folder DA Drive did not make holds, by the folder's ID.</summary>
    public Dictionary<string, NotEncryptedSurvey> Surveys { get; } = [];

    /// <summary>Where an item of a sync folder is on the Drive, by its path here; a path not here is in no sync folder.</summary>
    public Dictionary<string, DriveItemOfPathInfo> DriveItems { get; } = [];

    /// <summary>The folders from "My files" down to a folder, by the folder's ID.</summary>
    public Dictionary<string, DrivePathInfo> Paths { get; } = [];

    /// <summary>What Proton keeps of old versions for the account, as the service says it.</summary>
    public VersionLimitsInfo? VersionLimits { get; set; } = new(30, 100);

    /// <summary>How far back the Drive history goes, as the service says it.</summary>
    public DateTime? HistoryBegins { get; set; } = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>The versions the Drive keeps of a file, by the file's ID, the newest first.</summary>
    public Dictionary<string, List<DriveVersionInfo>> Versions { get; } = [];

    /// <summary>Files whose list of versions is answered as not whole (<see cref="DriveVersionsInfo.Complete"/> false).</summary>
    public HashSet<string> VersionsNotWhole { get; } = [];

    /// <summary>The public link of each item that has one, by its ID.</summary>
    public Dictionary<string, DriveLinkInfo> Links { get; } = new(StringComparer.Ordinal);

    /// <summary>Whom each item is shared with, by its ID.</summary>
    public Dictionary<string, List<DrivePersonInfo>> People { get; } = new(StringComparer.Ordinal);

    public List<InvitationInfo> Invitations { get; } = [];

    /// <summary>
    /// The invitations, for the Drive page's list. As the service does, what the list is given goes into the state,
    /// marked as listed there, and the state is sent: it reaches the app before the page has the rest of what it shows
    /// (the items shared with the user are asked for next).
    /// </summary>
    private List<InvitationInfo> ListInvitations()
    {
        if (State is { } state)
        {
            Set(state with
            {
                Invitations = [.. Invitations.Take(ServiceState.ListedAtMost).Select(i => new InvitationNoticeInfo(i.Id, i.From, i.IsFolder, i.Verified, i.Readable, Listed: true))],
                InvitationsLooked = state.InvitationsLooked + 1,
            });
        }

        return Invitations;
    }

    /// <summary>A link changed as the service changes it: what is to be kept is kept.</summary>
    private static DriveLinkInfo LinkChanged(DriveLinkInfo link, DriveLinkRequest request) => link with
    {
        ExpiresUtc = request.KeepExpiry ? link.ExpiresUtc : request.ExpiresUtc,
        HasPassword = request.KeepPassword ? link.HasPassword : request.Password is not null,
    };

    /// <summary>What others share with the user, at the top of "Shared with me".</summary>
    public List<DriveItemInfo> SharedWithMe { get; } = [];

    /// <summary>The folders at the top of the Drive the service asks the user about, by their IDs.</summary>
    public Dictionary<string, TopFolderQuestionInfo> TopQuestions { get; } = [];

    /// <summary>What the user shares ("Shared by me").</summary>
    public List<DriveItemInfo> SharedByMe { get; } = [];

    private DrivePersonInfo Invite(ShareWithRequest request)
    {
        var person = new DrivePersonInfo($"invitation-{People.Sum(p => p.Value.Count) + 1}", request.Email, request.Editor, true, Now);
        if (!People.TryGetValue(request.Id, out var people))
        {
            People[request.Id] = people = [];
        }

        people.Add(person);

        return person;
    }

    /// <summary>Where each Proton Doc or Sheet opens, by item; an item not here is refused as not being one.</summary>
    public Dictionary<string, string> DocumentAddresses { get; } = [];

    /// <summary>What writing each Proton Doc as Markdown answers.</summary>
    public Dictionary<string, DocumentExportInfo> DocumentExports { get; } = [];
    /// <summary>Public links someone gave, by address: what each gives, and its owner's password if it has one.</summary>
    public Dictionary<string, (PublicLinkInfo Gives, string? Password)> PublicLinks { get; } = [];

    /// <summary>The downloads from links asked for.</summary>
    public List<PublicLinkDownloadRequest> LinkDownloads { get; } = [];

    private int DownloadLink(PublicLinkDownloadRequest request)
    {
        LinkDownloads.Add(request);
        return 77;
    }

    private PublicLinkInfo OpenLink(PublicLinkRequest request)
    {
        if (!PublicLinks.TryGetValue(request.Url, out var link))
        {
            throw new ServiceException("That link does not open: it was removed, it expired, or the address is not quite right.");
        }

        if (link.Password is { } password && request.Password != password)
        {
            return request.Password is null ? new PublicLinkInfo(true, null, false, null) : throw new ServiceException("That password does not open the link.");
        }

        return link.Gives;
    }

    private readonly List<string> _listings = [];

    /// <summary>Folders whose listing fails, as one the service cannot read.</summary>
    public HashSet<string> Unreadable { get; } = [];

    /// <summary>A listing reads the folder whole, in one page.</summary>
    private int StartListing(string folderId)
    {
        if (Unreadable.Contains(folderId))
        {
            throw new ServiceException("That folder could not be read.");
        }

        _listings.Add(folderId);

        return _listings.Count;
    }

    /// <summary>What is in the Drive's trash.</summary>
    public List<DriveItemInfo> Trash { get; } = [];

    /// <summary>Items in the trash that are neither put back nor deleted, with what the service says of each, by ID.</summary>
    public Dictionary<string, string> StaysInTrash { get; } = [];

    private const string TrashListing = "\0trash";

    private int StartTrashListing()
    {
        _listings.Add(TrashListing);

        return _listings.Count;
    }

    /// <summary>Put back or deleted, the items are no longer in the trash; those that stay are answered for.</summary>
    private TrashActionResult OutOfTrash(RemoteIdsRequest request)
    {
        var failed = request.Ids.Where(StaysInTrash.ContainsKey).Select(id => new TrashFailureInfo(id, StaysInTrash[id])).ToList();
        var done = Trash.RemoveAll(i => request.Ids.Contains(i.Id) && !StaysInTrash.ContainsKey(i.Id));

        return new TrashActionResult(done, failed);
    }

    /// <summary>
    /// While set: the trash's listing has come this far and no further, as one still being read (a trash of thousands
    /// takes a minute or two). Null: all of it is there.
    /// </summary>
    public int? TrashReadSoFar { get; set; }

    private ListingPage Page(ListingPageRequest request)
    {
        if (_listings[request.ListingId - 1] == TrashListing && TrashReadSoFar is { } soFar)
        {
            return new ListingPage([.. Trash.Take(soFar).Skip(request.From)], Done: false, Problem: null);
        }

        var items = _listings[request.ListingId - 1] == TrashListing ? Trash : Drive.GetValueOrDefault(_listings[request.ListingId - 1], []);

        return new ListingPage([.. items.Skip(request.From)], Done: true, Problem: null);
    }

    /// <summary>Requests about an item the service refuses, with what it says: by the request and the item's ID.</summary>
    public Dictionary<(string Method, string Id), string> Refusals { get; } = [];

    /// <summary>Requests that are answered so many times and then not in time (the service has stopped answering), with what the app is told.</summary>
    public Dictionary<string, (int Answered, string Said)> FailsAfter { get; } = [];

    /// <summary>Requests the service does not answer until the test says so (it is busy with them), by their method.</summary>
    public Dictionary<string, TaskCompletionSource> Held { get; } = [];

    public string[] FailedAlbumRemovals { get; set; } = [];

    /// <summary>The requests the app gave up while they were out: the service is told, and gives them up too.</summary>
    public List<string> GivenUp { get; } = [];

    public Task CallAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Calls.Add((method, Placeless(method, parameters)));
        if (Held.TryGetValue(method, out var held))
        {
            return WhenLetGoAsync(method, held, cancellationToken);
        }

        var id = parameters switch
        {
            RemoteIdRequest about => about.Id,
            InvitationAnswer answer => answer.Id,
            MoveRequest move => move.Id,
            DownloadRequest download => download.Id,
            ArchiveCodeRequest archive => archive.FolderId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            FolderIdRequest folder => folder.FolderId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            UnlockDriveFolderRequest unlock => unlock.Id,
            _ => null,
        };

        if (method == Methods.AnswerTopFolder)
        {
            ArchivesToAsk = null;
        }

        if (method is Methods.RemoveDriveLink or Methods.StopSharing && id is not null)
        {
            Links.Remove(id);
        }

        if (method is Methods.AcceptInvitation or Methods.DeclineInvitation && id is not null)
        {
            var answered = Invitations.Single(i => i.Id == id);
            Invitations.Remove(answered);
            if (method == Methods.AcceptInvitation)
            {
                SharedWithMe.Add(new DriveItemInfo($"friends-volume~{answered.Id}", string.Empty, answered.Name, answered.IsFolder, null, Now));
            }
        }

        if (method == Methods.LeaveShared && id is not null)
        {
            SharedWithMe.RemoveAll(i => i.Id == id);
        }

        if (parameters is PersonRequest person)
        {
            People.GetValueOrDefault(person.Id)?.RemoveAll(p => p.Id == person.PersonId);
        }

        return id is not null && Refusals.TryGetValue((method, id), out var refusal)
            ? Task.FromException(new ServiceException(refusal))
            : Task.CompletedTask;
    }

    private async Task<T?> AnsweredWhenLetGoAsync<T>(string method, object? parameters, TimeSpan? timeout, TaskCompletionSource held, CancellationToken cancellationToken)
    {
        await WhenLetGoAsync(method, held, cancellationToken);
        Held.Remove(method);
        Calls.RemoveAt(Calls.FindLastIndex(c => c.Method == method));

        return await CallAsync<T>(method, parameters, timeout, cancellationToken);
    }

    private async Task WhenLetGoAsync(string method, TaskCompletionSource held, CancellationToken cancellationToken)
    {
        try
        {
            await held.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            GivenUp.Add(method);

            throw;
        }
    }

    public Task QuitServiceAsync()
    {
        Calls.Add(("quit", null));

        return Task.CompletedTask;
    }
}
