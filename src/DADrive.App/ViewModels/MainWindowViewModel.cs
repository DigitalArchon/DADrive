// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>
/// What a banner's button does. With a <paramref name="Question"/> (an action that removes or overwrites), a click asks
/// it first, and only the answer "yes" does it.
/// </summary>
public sealed record BannerAction(string Label, Func<Task> Run, string? Question = null);

/// <summary>
/// Something that needs the user, shown across the top of every page until it is answered. Kept from one state to the
/// next by its <see cref="Key"/>, so that it stays where it is, with its question open, while the state changes (up to
/// five times a second).
/// </summary>
public sealed partial class BannerViewModel : ObservableObject
{
    private BannerAction? _asked;

    public BannerViewModel(string key)
    {
        Key = key;
        Action = new AsyncRelayCommand(() => StartAsync(Primary));
        OtherAction = new AsyncRelayCommand(() => StartAsync(Secondary));
        ThirdAction = new AsyncRelayCommand(() => StartAsync(Third));
        Confirm = new AsyncRelayCommand(ConfirmAsync);
        Cancel = new RelayCommand(() => Ask(null));
    }

    public string Key { get; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Detail { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionLabel), nameof(HasAction))]
    public partial BannerAction? Primary { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OtherActionLabel), nameof(HasOtherAction))]
    public partial BannerAction? Secondary { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThirdActionLabel), nameof(HasThirdAction))]
    public partial BannerAction? Third { get; set; }

    /// <summary>The question open for an action clicked, as it was when clicked; null when none is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAsking), nameof(HasAction), nameof(HasOtherAction), nameof(HasThirdAction))]
    public partial string? Question { get; set; }

    [ObservableProperty]
    public partial string ConfirmLabel { get; set; } = "Yes";

    public string? ActionLabel => Primary?.Label;

    public string? OtherActionLabel => Secondary?.Label;

    public string? ThirdActionLabel => Third?.Label;

    public bool HasAction => Primary is not null && !IsAsking;

    public bool HasOtherAction => Secondary is not null && !IsAsking;

    public bool HasThirdAction => Third is not null && !IsAsking;

    public bool IsAsking => Question is not null;

    public IAsyncRelayCommand Action { get; }

    public IAsyncRelayCommand OtherAction { get; }

    public IAsyncRelayCommand ThirdAction { get; }

    public IAsyncRelayCommand Confirm { get; }

    public IRelayCommand Cancel { get; }

    private async Task StartAsync(BannerAction? action)
    {
        if (action is null)
        {
            return;
        }

        if (action.Question is null)
        {
            await action.Run();

            return;
        }

        // Taken as it is now: a later state does not change what was asked about.
        Ask(action);
    }

    private void Ask(BannerAction? action)
    {
        _asked = action;
        ConfirmLabel = action is null ? "Yes" : $"Yes, {char.ToLowerInvariant(action.Label[0])}{action.Label[1..]}";
        Question = action?.Question;
    }

    private async Task ConfirmAsync()
    {
        var asked = _asked;
        Ask(null);
        if (asked is not null)
        {
            await asked.Run();
        }
    }
}

public sealed partial class MainWindowViewModel : ViewModelBase
{
    private readonly IServiceClient _service;
    private readonly Action _exitApp;

    /// <param name="notify">Puts a notice on the desktop (summary, body); null for none (tests: never the real session bus).</param>
    public MainWindowViewModel(IServiceClient service, Action exitApp, Func<string, string, Task>? notify = null)
        : this(service, exitApp, notify, new DesktopNotices())
    {
    }

    internal MainWindowViewModel(IServiceClient service, Action exitApp, Func<string, string, Task>? notify, DesktopNotices notices)
    {
        _service = service;
        _exitApp = exitApp;
        _notify = notify;
        _notices = notices;

        Welcome = new WelcomeViewModel(service, ShowMessage);
        Overview = new OverviewViewModel(service, ShowMessage, page => SelectedPage = page);
        Drive = new DriveViewModel(service, ShowMessage);
        Photos = new DriveViewModel(service, ShowMessage, photos: true);
        Archive = new ArchiveViewModel(service, ShowMessage, remoteId =>
        {
            SelectedPage = Drive;

            return Drive.ShowAsync(remoteId, null);
        });

        // An invitation shown in the app's list is not said on the desktop as well.
        Drive.InvitationsShown = notices.Seen;
        Folders = new FoldersViewModel(service, ShowMessage, item =>
        {
            SelectedPage = Drive;

            return Drive.ShowAsync(item.ParentId, item.Id);
        });

        // A copy of a Drive folder as it was is asked for on the Drive page, and shown where every put-back and copy is.
        Drive.CopyLookBegun = () => SelectedPage = Folders;
        Settings = new SettingsViewModel(service, ShowMessage);

        // What the switches of this computer show is read from the user's folders: never on the window's thread.
        _ = Settings.LoadDesktopSettingsAsync();
        Account = new AccountViewModel(service, ShowMessage);
        About = new AboutViewModel(service, ShowMessage);
        Pages = [Overview, Folders, Drive, Photos, Archive, Settings, Account, About];
        Overview.Pages = Pages;
        SelectedPage = Overview;

        service.Changed += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>
    /// Opens the Drive page at an item of a sync folder, given by its path here: what "Show in DA Drive" in a file
    /// manager asks for (<c>dadrive show</c>). With <paramref name="share"/>, its share box is opened too (a file
    /// manager's "Share…", <c>dadrive share</c>): nothing is shared until the user chooses to there.
    /// </summary>
    /// <param name="copyLink">
    /// A file manager's "Copy link" (<c>dadrive copy-link</c>): the share box opened, a link made if the item has none (it
    /// does not expire and asks for no password, as Proton's own "Copy link" makes it), and the link copied. The share box
    /// stays open with it, to be changed or removed.
    /// </param>
    /// <summary>Opens the Drive page at Shared with me: where a notice that something was shared with the user leads, when clicked.</summary>
    public async Task ShowSharedWithMeAsync()
    {
        SelectedPage = Drive;
        await Drive.ShowSharedWithMeAsync();
    }

    public async Task ShowLocalPathAsync(string path, bool share = false, bool copyLink = false)
    {
        DriveItemOfPathInfo? where;
        try
        {
            where = await _service.CallAsync<DriveItemOfPathInfo>(Methods.DriveItemOfPath, new LocalPathRequest(path), TimeSpan.FromSeconds(20));
        }
        catch (ServiceException ex)
        {
            ShowMessage(ex.Message);

            return;
        }
        catch (ServiceUnavailableException)
        {
            ShowMessage("DA Drive's sync service did not answer where that is on your Drive. Try again in a moment.");

            return;
        }

        if (where is null)
        {
            return;
        }

        SelectedPage = Drive;
        await Drive.ShowAsync(where.FolderId, where.ItemId);
        if ((share || copyLink) && where.ItemId is { } itemId && Drive.Selected?.Info.Id == itemId)
        {
            await Drive.StartShareCommand.ExecuteAsync(null);
            if (copyLink && Drive.IsSharing)
            {
                if (Drive.HasNoLink)
                {
                    await Drive.MakeLinkCommand.ExecuteAsync(null);
                }

                if (Drive.HasLink)
                {
                    await Drive.CopyLinkCommand.ExecuteAsync(null);
                }
            }
        }
    }

    public WelcomeViewModel Welcome { get; }

    public OverviewViewModel Overview { get; }

    public FoldersViewModel Folders { get; }

    public DriveViewModel Drive { get; }

    /// <summary>The user's Proton Photos: the Drive page's own kind of page, kept to them.</summary>
    public DriveViewModel Photos { get; }

    /// <summary>Folders of this computer copied to the Drive and brought up to date when the user says.</summary>
    public ArchiveViewModel Archive { get; }

    public SettingsViewModel Settings { get; }

    public AccountViewModel Account { get; }

    public AboutViewModel About { get; }

    public IReadOnlyList<PageViewModel> Pages { get; }

    public ObservableCollection<BannerViewModel> Banners { get; } = [];

    [ObservableProperty]
    public partial PageViewModel SelectedPage { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsSignedIn { get; set; }

    [ObservableProperty]
    public partial string ConnectionText { get; set; } = "Starting the sync service…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    public partial bool CanRetry { get; set; }

    /// <summary>
    /// Waiting for the service: the moving bar on the connection screen moves. A bar that moves while its screen is
    /// hidden still has the window drawn again for every step of it, for as long as the app runs.
    /// </summary>
    public bool IsConnecting => !IsConnected && !CanRetry;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    /// <summary>How everything stands, for the dot beside it in the sidebar (see <see cref="Tone"/>).</summary>
    [ObservableProperty]
    public partial string StatusTone { get; set; } = Tone.Idle;

    /// <summary>The service is still getting the account ready (from the keyring): not signed out, starting.</summary>
    [ObservableProperty]
    public partial bool IsAccountStarting { get; set; }

    [ObservableProperty]
    public partial string? Problem { get; set; }

    /// <summary>A refusal or error from the last thing asked for; shown until it is dismissed or another takes its place.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMessageOutsideShell))]
    public partial string? Message { get; set; }

    /// <summary>The message, on the connection and welcome screens (in the shell it shows at the top of the page).</summary>
    public bool ShowMessageOutsideShell => Message is not null && !ShowShell;

    [ObservableProperty]
    public partial bool IsTestDrive { get; set; }

    [ObservableProperty]
    public partial bool IsConfirmingQuit { get; set; }

    /// <summary>Not (yet) connected to the service: the connection screen shows.</summary>
    public bool ShowConnection => !IsConnected;

    /// <summary>Connected but signed out: the welcome screen shows.</summary>
    public bool ShowWelcome => IsConnected && !IsSignedIn;

    /// <summary>Connected and signed in: the sidebar and pages show.</summary>
    public bool ShowShell => IsConnected && IsSignedIn && OtherAccount is null;

    /// <summary>
    /// Signed in to another account than the one this computer is set up for (the browser was signed in to another,
    /// most likely): nothing is synced or changed until the user says which account the computer is for.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOtherAccount), nameof(ShowShell), nameof(ShowMessageOutsideShell), nameof(OtherAccountText), nameof(OtherAccountHas), nameof(SwitchQuestion), nameof(SignInAsSetUpLabel), nameof(AsksKeptOtherCode))]
    public partial OtherAccountInfo? OtherAccount { get; set; }

    /// <summary>The address of the account signed in now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OtherAccountText), nameof(SwitchQuestion), nameof(UseThisLabel))]
    public partial string? SignedInAs { get; set; }

    [ObservableProperty]
    public partial bool IsConfirmingSwitch { get; set; }

    public bool ShowOtherAccount => IsConnected && IsSignedIn && OtherAccount is not null;

    private string SetUpForText => OtherAccount?.SetUpFor is { } address ? DisplayText.Safe(address) : "another Proton account";

    private static string RemovalLocation(ServiceState state, int id)
    {
        if (state.Archives?.FirstOrDefault(a => a.Id == id) is { } archive)
        {
            return $" in archive “{DisplayText.Safe(archive.RemoteFolderName)}”";
        }

        return state.Folders.FirstOrDefault(f => f.Id == id) is { } folder ? $" in \"{Path.GetFileName(folder.LocalPath)}\"" : string.Empty;
    }

    private string SignedInText => SignedInAs is { } address ? DisplayText.Safe(address) : "another account";

    public string OtherAccountText =>
        $"This computer is set up for {SetUpForText}. You have signed in as {SignedInText}. Nothing is synced, and nothing has been changed, until you say which account this computer is for.";

    /// <summary>What is set up here for the other account, in a sentence.</summary>
    public string OtherAccountHas => OtherAccount is not { } other
        ? string.Empty
        : "Set up here for it: "
            + (other.Folders switch { 0 => "no sync folders", 1 => "1 sync folder", var n => $"{n} sync folders" })
            + (other.EncryptedFolders switch { 0 => string.Empty, 1 when other.Folders == 1 => " (an encrypted one)", var n => $" ({n} of them encrypted)" })
            + (other.Archives switch { 0 => string.Empty, 1 => ", 1 archive", var n => $", {n} archives" })
            + (other.HasCode ? ", and its DA Drive code." : ".");

    public string SignInAsSetUpLabel => OtherAccount?.SetUpFor is { } address ? $"Sign in as {DisplayText.Safe(address)} instead" : "Sign in as that account instead";

    public string UseThisLabel => $"Use this computer for {SignedInText}…";

    public string SwitchQuestion => OtherAccount is not { } other
        ? string.Empty
        : $"Switch this computer to {SignedInText}? "
            + (other.Folders > 0 ? $"The sync folders set up for {SetUpForText} are taken off the list here. Their files stay where they are, on this computer and on that account's Drive. " : string.Empty)
            + (other.Archives > 0 ? "Archive links and keys for that account will be removed. The files stay on both sides, but you will lose the ability to update those archives. Keep their codes and recovery sheets first. " : string.Empty)
            + (other.HasCode || other.EncryptedFolders > 0
                ? "That account's DA Drive code and the keys of its encrypted folders are removed from this computer: to open those folders again you will need the code from where you keep it, or the recovery sheet. "
                : string.Empty)
            + "This cannot be undone here.";

    /// <summary>Ends this session and keeps everything set up, for signing in again as the account it is for.</summary>
    [RelayCommand]
    private Task SignInAsSetUpAccountAsync() => CallAsync(Methods.SignInAsSetUpAccount);

    /// <summary>
    /// Switching removes the other account's DA Drive code and the keys of its encrypted folders from this computer:
    /// the question asks whether that code is kept elsewhere, as signing out does, and waits for the tick.
    /// </summary>
    public bool AsksKeptOtherCode => OtherAccount is { } other && (other.HasCode || other.EncryptedFolders > 0 || other.EncryptedArchives > 0);

    /// <summary>The user's word that the other account's code is kept elsewhere (<see cref="AsksKeptOtherCode"/>).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseThisAccountCommand))]
    public partial bool KeptOtherCode { get; set; }

    private bool CanUseThisAccount() => !AsksKeptOtherCode || KeptOtherCode;

    [RelayCommand]
    private void AskToUseThisAccount()
    {
        KeptOtherCode = false;
        IsConfirmingSwitch = true;
        UseThisAccountCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CancelSwitch() => IsConfirmingSwitch = false;

    [RelayCommand(CanExecute = nameof(CanUseThisAccount))]
    private async Task UseThisAccountAsync()
    {
        await CallAsync(Methods.UseThisAccount);
        IsConfirmingSwitch = false;
    }

    /// <summary>Shows a message until it is dismissed: an error that goes away by itself can go unread.</summary>
    public void ShowMessage(string message) => Message = message;

    [RelayCommand]
    private void DismissMessage() => Message = null;

    [RelayCommand]
    private Task RetryAsync() => _service.ConnectAsync();

    [RelayCommand]
    private void AskToQuit() => IsConfirmingQuit = true;

    [RelayCommand]
    private void CancelQuit() => IsConfirmingQuit = false;

    /// <summary>Quits the app and the sync service. Never waits on the service for more than a couple of seconds.</summary>
    [RelayCommand]
    private async Task QuitAsync()
    {
        await _service.QuitServiceAsync();
        _exitApp();
    }

    partial void OnSelectedPageChanged(PageViewModel value)
    {
        if (value != Account)
        {
            Account.PutCodeAway();
        }

        if (value != Archive)
        {
            Archive.HideSecrets();
        }

        if (value != Drive) Drive.LeavePage();
        if (value != Photos) Photos.LeavePage();
        _ = value.ShownAsync();
    }

    /// <summary>The window was put away (to the tray) or closed: nothing secret stays on a screen that comes back later.</summary>
    public void WindowPutAway()
    {
        Account.PutCodeAway();
        Archive.HideSecrets();
    }

    partial void OnIsConnectedChanged(bool value) => NotifyScreens();

    partial void OnIsSignedInChanged(bool value)
    {
        NotifyScreens();
        if (value)
        {
            SelectedPage = Overview;
        }
    }

    private void NotifyScreens()
    {
        OnPropertyChanged(nameof(ShowConnection));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(ShowWelcome));
        OnPropertyChanged(nameof(ShowShell));
        OnPropertyChanged(nameof(ShowOtherAccount));
        OnPropertyChanged(nameof(ShowMessageOutsideShell));
    }

    private readonly DesktopNotices _notices;

    /// <summary>What shows a reminder on the desktop; the desktop's notifications if not set (tests set it).</summary>
    public Func<string, string, Task>? Remind { get; set; }

    /// <summary>Whether every folder that is syncing is only looking for changes, with nothing found to sync so far.</summary>
    internal static bool IsOnlyChecking(ServiceState state) =>
        state.Folders.Any(f => f.Status == FolderStatus.Syncing) && state.Folders.Where(f => f.Status == FolderStatus.Syncing).All(f => f.Checking);

    private static string Describe(OverallStatus status) => status switch
    {
        OverallStatus.NotSyncing => "Not syncing",
        OverallStatus.Starting => "Starting…",
        OverallStatus.UpToDate => "Up to date",
        OverallStatus.Syncing => "Syncing…",
        OverallStatus.Paused => "Paused",
        OverallStatus.NeedsAttention => "Needs your attention",
        OverallStatus.Offline => "Offline",
        _ => "Something is wrong",
    };

    internal static string StatusOf(ServiceState state) =>
        state.Status == OverallStatus.Syncing && IsOnlyChecking(state) ? "Checking for changes…"
        : PausedAmongUpToDate(state) is > 0 and var paused ? PartlyPaused(state.Folders.Count - paused, paused)
        : Describe(state.Status);

    /// <summary>
    /// How many sync folders are paused while all the others are up to date: the service then says "up to date", as only
    /// all of them paused is "paused" (review of 16 December, A1: with one folder paused, everything said up to date).
    /// None when it says anything else.
    /// </summary>
    internal static int PausedAmongUpToDate(ServiceState state) =>
        state.Status == OverallStatus.UpToDate ? state.Folders.Count(f => f.Status == FolderStatus.Paused) : 0;

    /// <summary>"1 folder up to date, 1 paused".</summary>
    internal static string PartlyPaused(int upToDate, int paused) =>
        $"{upToDate} folder{(upToDate == 1 ? string.Empty : "s")} up to date, {paused} paused";

    private void Refresh()
    {
        IsConnected = _service.Status == ConnectionStatus.Connected && _service.State is not null;
        CanRetry = _service.Status == ConnectionStatus.Unavailable;
        ConnectionText = _service.Status switch
        {
            ConnectionStatus.Unavailable => _service.Problem ?? "The sync service is not running.",
            _ => _service.Problem ?? "Starting the sync service…",
        };

        if (_service.State is not { } state)
        {
            return;
        }

        IsSignedIn = state.Account.SignedIn;
        IsAccountStarting = state.Account.Starting;
        SignedInAs = state.Account.Name;
        OtherAccount = state.Account.SignedIn ? state.Account.OtherAccount : null;
        if (OtherAccount is null)
        {
            IsConfirmingSwitch = false;
        }

        IsTestDrive = state.Account.BackendKind == "test";

        // What the connection has to say while connected (a service of another build than this app) goes first: the
        // connection screen that said it is hidden once connected, and the word was never seen.
        Problem = _service.Status == ConnectionStatus.Connected && _service.Problem is { } connection
            ? state.Problem is { } service ? connection + "\n" + service : connection
            : state.Problem;
        StatusText = StatusOf(state);
        StatusTone = StatusTones.Of(state.Status);

        _notices.Update(state, Remind ?? SessionDesktop.NotifyAsync, _notify);

        Welcome.Update(state);
        foreach (var page in Pages)
        {
            page.Update(state);
        }

        UpdateBanners(state);
    }

    private readonly Func<string, string, Task>? _notify;

    /// <summary>Said in a banner and on the desktop: syncing stopped for a change of Proton's this build cannot follow.</summary>
    internal static (string Message, string Detail) ProtonChangeWords(ProtonChangeInfo change) => (
        change.Kind switch
        {
            "NewEncryption" => "Proton's Drive has started using a new kind of encryption. Update DA Drive.",
            "AppRefused" => "Proton no longer accepts this version of DA Drive. Update DA Drive.",
            _ => "Proton says this version of DA Drive needs updating.",
        },
        $"Syncing has stopped on this computer, and nothing here was changed. It starts again by itself once DA Drive is updated; the Drive page still works. What was seen: {change.What}.");

    /// <summary>The newest refused deletion the user has said they have seen in the window: its banner is shown no more.</summary>
    private DateTime _refusedDeletionSeen = DateTime.MinValue;
    private readonly Dictionary<int, DateTime> _movedExclusionsSeen = [];

    /// <summary>The state the banners were last made of: they are made again of it when one is taken away here.</summary>
    private ServiceState? _bannersOf;

    private void UpdateBanners(ServiceState state)
    {
        var wanted = new List<(string Key, string Message, string Detail, BannerAction? Primary, BannerAction? Secondary)>();
        var thirds = new Dictionary<string, BannerAction>(StringComparer.Ordinal);

        // First of all: until DA Drive is updated, nothing else that syncing would do matters much.
        if (state.ProtonChange is { SyncAnyway: false } change)
        {
            var (message, detail) = ProtonChangeWords(change);
            // Proton refusing this version is no alarm that could be false: syncing anyway cannot go through.
            wanted.Add((
                "proton-change",
                message,
                detail,
                null,
                change.Kind == "AppRefused" ? null : new BannerAction(
                    "Sync anyway",
                    () => CallAsync(Methods.SyncDespiteProtonChange),
                    "Sync with this version all the same, until DA Drive is updated? Only if you are sure this is a false alarm: what this version does with items it cannot read was never tried.")));
        }

        // One banner each for the first few; the rest are counted in one more, so that they cannot fill the window.
        const int FolderBanners = 5;
        var heldFolderCount = Math.Max(state.HeldFolderRemovalCount, state.HeldFolderRemovals.Count);
        foreach (var held in state.HeldFolderRemovals.Take(FolderBanners))
        {
            var request = new RemoteIdRequest(held.RemoteFolderId);

            // Which sync folder it is in: two missing folders of one name in two sync folders looked the same (found by
            // the sync-failure review of 6 December, item 185).
            var inFolder = RemovalLocation(state, held.FolderId);
            wanted.Add((
                "folder-removal:" + held.RemoteFolderId,
                $"The folder \"{held.Name}\"{inFolder} is missing here, but it was not seen being deleted.",
                "It stays on your Drive until you say otherwise. If it was deleted by mistake, restore it from the Trash and nothing more happens.",
                new BannerAction(
                    "Remove it from the Drive too",
                    () => ConfirmAsync(Methods.ConfirmFolderRemoval, request),
                    $"Remove \"{held.Name}\" from your Drive as well? It goes to your Drive's trash, where it can be restored."),
                new BannerAction(
                    "Keep it on the Drive",
                    () => ConfirmAsync(Methods.DeclineFolderRemoval, request))));
        }

        if (heldFolderCount > FolderBanners)
        {
            wanted.Add((
                "folder-removal:more",
                $"{heldFolderCount - FolderBanners} more folders are missing here, but were not seen being deleted.",
                "They stay on your Drive until you answer for each, as for those above. If they were deleted by mistake, restore them from the Trash and nothing more happens.",
                null,
                null));
        }

        foreach (var held in state.HeldMassRemovals)
        {
            var toDrive = held.Direction == "ToDrive";
            var folder = RemovalLocation(state, held.FolderId);
            var (summary, details) = (toDrive, held.Replaced) switch
            {
                (true, 0) => (
                    $"Many files are being removed from your Drive at once{folder} ({held.Files}+ so far).",
                    "They are kept on your Drive until you let the removal go ahead. If they were deleted here by mistake, restore them from the Trash first."),
                (true, _) => (
                    $"Many files are being {(held.Replaced < held.Items ? "removed or replaced" : "replaced")} on your Drive at once{folder} ({held.Files}+ so far).",
                    "Your Drive keeps them as they are until you let this go ahead. If they were changed or deleted here by mistake, or by a program you did not mean to run, put them right here first."),
                (false, 0) => (
                    $"Many files are being removed from this computer at once{folder} ({held.Files}+ so far).",
                    "They are kept on this computer until you let the removal go ahead. Whatever goes is moved to the Trash."),
                (false, _) => (
                    $"Many files are being {(held.Replaced < held.Items ? "removed or replaced" : "replaced")} on this computer at once{folder} ({held.Files}+ so far).",
                    "They are kept on this computer as they are until you let this go ahead. Whatever is replaced or removed is moved to the Trash."),
            };

            // The answer names exactly what was held when the question was shown, and is for that alone: if anything is
            // held since, nothing goes, and the question comes again.
            var request = new MassRemovalRequest(held.Direction, held.FolderId, held.Items, held.Shown);
            wanted.Add((
                $"mass:{held.Direction}:{held.FolderId}",
                summary,
                details,
                new BannerAction(
                    "Go ahead",
                    () => ConfirmAsync(Methods.ConfirmMassRemoval, request),
                    $"Let the {held.Files} files held so far go ahead? {(toDrive ? "What is removed goes to your Drive's trash." : "What is removed or replaced goes to this computer's Trash.")} Any held after this are asked about again."),
                new BannerAction(
                    "Keep them",
                    () => ConfirmAsync(Methods.DeclineMassRemoval, request))));
        }

        // A request to delete for good that DA Drive refused: also said on the desktop, but a notification passes, and a
        // desktop may not take one. It stays here until the user has seen it (review of 15 December).
        _bannersOf = state;
        if ((state.RefusedDeletions ?? []).MaxBy(r => r.AtUtc) is { } refused && refused.AtUtc > _refusedDeletionSeen)
        {
            var (summary, body) = DesktopNotices.RefusedDeletionWords(refused);
            wanted.Add((
                "refused-deletion",
                $"{summary} ({refused.AtUtc.ToLocalTime().ToString("d MMM, HH:mm", System.Globalization.CultureInfo.CurrentCulture)}).",
                body,
                new BannerAction(
                    "I have seen this",
                    () =>
                    {
                        _refusedDeletionSeen = refused.AtUtc;
                        if (_bannersOf is { } now)
                        {
                            UpdateBanners(now);
                        }

                        return Task.CompletedTask;
                    }),
                null));
        }

        // The desktop may be in Do Not Disturb. Keep a notice in the window until acknowledged.
        foreach (var folder in state.Folders.Where(f => f.MovedExclusion is { } move &&
            move.AtUtc > _movedExclusionsSeen.GetValueOrDefault(f.Id)).Take(FolderBanners))
        {
            var (summary, body) = DesktopNotices.MovedExclusionWords(folder);
            wanted.Add((
                $"moved-exclusion:{folder.Id}", summary, body,
                new BannerAction("I have seen this", () =>
                {
                    _movedExclusionsSeen[folder.Id] = folder.MovedExclusion!.AtUtc;
                    if (_bannersOf is { } now) UpdateBanners(now);
                    return Task.CompletedTask;
                }),
                null));
        }

        // A program held by the brake of folders with files on demand: its opens wait for the answer. For this run of
        // it first; for good where DA Drive can remember it, by its program file.
        foreach (var held in state.HeldPrograms ?? [])
        {
            var key = "program:" + (held.Key ?? held.Program);
            var (message, detail) = HeldProgramWords(held);
            BannerAction Answer(string label, bool allow, bool remember) =>
                new(label, () => ConfirmAsync(Methods.AnswerProgram, new ProgramAnswerRequest(held.Key ?? held.Program, allow, remember)));
            if (held.CanRemember)
            {
                wanted.Add((key, message, detail, Answer("Allow this time", true, false), Answer("Always allow", true, true)));
                thirds[key] = Answer("Always block", false, true);
            }
            else
            {
                wanted.Add((key, message, detail, Answer("Allow this time", true, false), Answer("Block this time", false, false)));
            }
        }

        // One banner each for the first few damaged files; the rest are counted in one more, so that they cannot fill the window.
        const int DamagedBanners = 5;
        var damagedFiles = state.DamagedFiles ?? [];
        var damagedCount = Math.Max(state.DamagedFileCount, damagedFiles.Count);
        foreach (var damaged in damagedFiles.Take(DamagedBanners))
        {
            var key = $"damaged:{damaged.FolderId}:{damaged.Path}";
            if (damaged.Restoring)
            {
                wanted.Add((
                    key,
                    $"\"{Path.GetFileName(damaged.Path)}\" is being restored from your Drive.",
                    $"The Drive's copy is downloaded and checked first; the transfer shows how far it is. Until it is done, the file is not uploaded. ({damaged.Path})",
                    null,
                    null));
                continue;
            }

            var request = new DamagedFileRequest(damaged.FolderId, damaged.Path);
            wanted.Add((
                key,
                $"\"{Path.GetFileName(damaged.Path)}\" is damaged on this computer.",
                $"{damaged.Problem} Restore puts the Drive's copy back and moves the damaged one to the Trash. Until you choose, it is not uploaded. ({damaged.Path})",
                new BannerAction(
                    "Restore from Drive",
                    () => ConfirmAsync(Methods.RestoreDamagedFile, request),
                    "Put the Drive's copy back? The file here is moved to the Trash."),
                new BannerAction(
                    "Keep this version",
                    () => ConfirmAsync(Methods.KeepDamagedFile, request),
                    "Keep the file here as it is, and upload it? Your Drive keeps the version before as an earlier version.")));
        }

        if (damagedCount > DamagedBanners)
        {
            wanted.Add((
                "damaged:more",
                $"{damagedCount - DamagedBanners} more files are damaged on this computer.",
                "Each is held, not uploaded, until you choose for it; they are shown here as you deal with those above. The copies on your Drive are not affected.",
                null,
                null));
        }

        var heldCount = Math.Max(state.HeldDriveItemCount, state.HeldDriveItems?.Count ?? 0);
        if (heldCount > 0)
        {
            wanted.Add((
                "held-items",
                heldCount == 1 ? "An item on your Drive could not be read or verified, and is held." : $"{heldCount} items on your Drive could not be read or verified, and are held.",
                "DA Drive does not sync them, and nothing on this computer was changed. They may be old items signed with a key you no longer have, or Proton's server may be misbehaving. They are listed on the Account page and marked on the Drive page.",
                null,
                null));
        }

        var heldChanges = Math.Max(state.Records?.HeldChangeCount ?? 0, state.Records?.HeldChanges.Count ?? 0);
        if (heldChanges > 0)
        {
            wanted.Add((
                "held-changes",
                heldChanges == 1 ? "A change on your Drive that no DA Drive of yours made is held." : $"{heldChanges} changes on your Drive that no DA Drive of yours made are held.",
                "Made on the web, on your phone, in another app, or by the server itself: change records cannot tell which. Nothing on this computer was changed because of them. Look at them on the Account page, and accept the ones you made.",
                null,
                null));
        }

        // Updated in place: a banner stays where it is, with its question open, while what it says changes.
        for (var i = Banners.Count - 1; i >= 0; i--)
        {
            if (!wanted.Exists(w => w.Key == Banners[i].Key))
            {
                Banners.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var (key, message, detail, primary, secondary) = wanted[i];
            var at = Banners.ToList().FindIndex(b => b.Key == key);
            BannerViewModel banner;
            if (at < 0)
            {
                banner = new BannerViewModel(key);
                Banners.Insert(i, banner);
            }
            else
            {
                banner = Banners[at];
                if (at != i)
                {
                    Banners.Move(at, i);
                }
            }

            banner.Message = message;
            banner.Detail = detail;
            banner.Primary = primary;
            banner.Secondary = secondary;
            banner.Third = thirds.GetValueOrDefault(key);
        }
    }

    /// <summary>What the banner of a program held by the brake says: what it is doing, where, and what each answer is for.</summary>
    internal static (string Message, string Detail) HeldProgramWords(HeldProgramInfo held)
    {
        var folders = (held.Folders is { Count: > 0 } all ? all : [held.Folder]).Select(f => $"\"{Path.GetFileName(f)}\"").ToList();
        var into = folders.Count == 1 ? folders[0] : string.Join(", ", folders.SkipLast(1)) + " and " + folders[^1];
        var answers = held switch
        {
            { CanRemember: true } => $"\"This time\" lasts until it ends. \"Always\" is kept for its program file, {held.Executable}, and can be forgotten in Settings.",
            { Executable: { } file } => $"It runs as {Path.GetFileName(file)}, as other programs do, so DA Drive cannot tell it from them by its program file: your answer is for this run of it, until it ends.",
            _ => "The system does not say which program file it is, so your answer is for this run of it, until it ends.",
        };

        return (
            $"\"{held.Program}\" is opening many files that are on your Drive only ({held.Opened} so far).",
            $"Each would be downloaded into {into}. It waits until you answer. A program you are using to open or copy these files can be allowed; one you did not start yourself, such as a backup or search program, is better blocked. {answers}");
    }

    private async Task CallAsync(string method)
    {
        try
        {
            await _service.CallAsync(method);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            ShowMessage(ex.Message);
        }
    }

    private async Task ConfirmAsync(string method, object parameters)
    {
        try
        {
            await _service.CallAsync(method, parameters);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            ShowMessage(ex.Message);
        }
    }
}
