// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed partial class AccountViewModel(IServiceClient service, Action<string> report) : PageViewModel(service, report)
{
    public override string Title => "Account";

    public override string Icon => "AccountIcon";

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StorageText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double StoragePercent { get; set; }

    [ObservableProperty]
    public partial bool IsTestDrive { get; set; }

    [ObservableProperty]
    public partial bool IsConfirmingSignOut { get; set; }

    /// <summary>Ticked in the sign-out question: the sync folders are taken off the list too.</summary>
    [ObservableProperty]
    public partial bool ForgetFoldersOnSignOut { get; set; }

    /// <summary>
    /// Encrypted folders are set up, or change records are on: signing out takes the code (and the folders' keys) off
    /// this computer, so the question asks whether the code or the recovery sheet is kept elsewhere, and there is no
    /// signing out before the answer.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignOutCommand))]
    public partial bool AsksKeptCodeOnSignOut { get; set; }

    /// <summary>The user's word that the code or the recovery sheet is kept elsewhere (<see cref="AsksKeptCodeOnSignOut"/>).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignOutCommand))]
    public partial bool KeptCodeBeforeSignOut { get; set; }

    /// <summary>
    /// Archives with a code of their own whose key is kept here: signing out forgets their keys, and from then on they open
    /// only with their codes, so the question asks whether those are kept elsewhere too.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignOutCommand))]
    public partial bool AsksKeptArchiveCodesOnSignOut { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignOutCommand))]
    public partial bool KeptArchiveCodesBeforeSignOut { get; set; }

    private bool CanSignOut() => (!AsksKeptCodeOnSignOut || KeptCodeBeforeSignOut) && (!AsksKeptArchiveCodesOnSignOut || KeptArchiveCodesBeforeSignOut);

    /// <summary>
    /// Whether the Drive history is on, and so deleted by signing out: the sign-out question says so. (Found by the
    /// sync-failure review of 6 December: it was deleted unsaid.)
    /// </summary>
    [ObservableProperty]
    public partial bool HistoryGoesOnSignOut { get; set; }

    /// <summary>Whether a check of the Drive is under way.</summary>
    [ObservableProperty]
    public partial bool IsChecking { get; set; }

    /// <summary>How far the check of the Drive has got, or how the last one ended; empty if none has run.</summary>
    [ObservableProperty]
    public partial string CheckStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasHeldItems { get; set; }

    /// <summary>The folders the last check could not read, if any; empty otherwise.</summary>
    [ObservableProperty]
    public partial string NotCheckedText { get; set; } = string.Empty;

    /// <summary>Says how many held items are not listed (the state lists the first ones only); empty if none.</summary>
    [ObservableProperty]
    public partial string MoreHeldText { get; set; } = string.Empty;

    /// <summary>The items on the Drive that are held: found while checking it, or while syncing.</summary>
    public ObservableCollection<HeldItemRow> HeldItems { get; } = [];

    public override void Update(ServiceState state)
    {
        Name = state.Account.Name ?? string.Empty;
        IsTestDrive = state.Account.BackendKind == "test";
        // The code opens the encrypted folders, and it is the key of change records: either way it is about to be forgotten here.
        AsksKeptCodeOnSignOut = state.Code?.Held == true && (state.Folders.Any(folder => folder.Encrypted) || state.Records?.On == true
            || (state.Archives ?? []).Any(archive => archive.Archive?.Encryption == ArchiveEncryption.DriveCode));
        AsksKeptArchiveCodesOnSignOut = (state.Archives ?? []).Any(archive => archive.Archive is { Encryption: ArchiveEncryption.OwnCode, KeyKept: true });
        HistoryGoesOnSignOut = state.Settings.JournalEnabled;
        if (state.Account is { UsedBytes: { } used, TotalBytes: { } total } && total > 0)
        {
            StoragePercent = Math.Clamp(100.0 * used / total, 0, 100);
            StorageText = $"{Desktop.Bytes(used)} of {Desktop.Bytes(total)} used";
        }

        var held = state.HeldDriveItems ?? [];
        var heldCount = Math.Max(state.HeldDriveItemCount, held.Count);
        IsChecking = state.DriveCheck?.Running == true;
        CheckStatus = DescribeCheck(state.DriveCheck, heldCount);
        MoreHeldText = heldCount > held.Count ? $"And {heldCount - held.Count} more, not listed here." : string.Empty;
        NotCheckedText = DescribeNotChecked(state.DriveCheck?.NotChecked, state.DriveCheck?.NotCheckedCount ?? 0);

        var rows = held.Select(HeldItemRow.From).ToList();
        if (!rows.SequenceEqual(HeldItems))
        {
            HeldItems.Clear();
            foreach (var row in rows)
            {
                HeldItems.Add(row);
            }
        }

        HasHeldItems = HeldItems.Count > 0;

        // The item asked about has left the list (it checked out, or is gone), or can no longer be used as it is.
        if (ConfirmingUseHeld is { } asked && !HeldItems.Any(row => row.Id == asked.Id && row.CanUseAnyway))
        {
            ConfirmingUseHeld = null;
        }
        UpdateCode(state.Code);
        UpdateRecords(state.Records, state.Code);
    }

    internal static string DescribeCheck(DriveCheckInfo? check, int held)
    {
        if (check is null)
        {
            return string.Empty;
        }

        var read = $"{check.Items.ToString("N0", CultureInfo.CurrentCulture)} items in {check.Folders.ToString("N0", CultureInfo.CurrentCulture)} folders";
        var found = held switch
        {
            0 => "nothing is held",
            1 => "1 item is held (below)",
            _ => $"{held} items are held (below)",
        };

        if (check.Running)
        {
            return $"Checking… {read} so far.";
        }

        if (check.Problem is { } problem)
        {
            return $"{problem} {read} were checked; {found}.";
        }

        return check.FinishedUtc is { } finished
            ? $"Checked {finished.ToLocalTime().ToString("d MMM, HH:mm", CultureInfo.CurrentCulture)}: {read}; {found}."
            : string.Empty;
    }

    internal static string DescribeNotChecked(IReadOnlyList<string>? folders, int total, int shown = 10)
    {
        if (folders is not { Count: > 0 })
        {
            return string.Empty;
        }

        var listed = string.Join("\n", folders.Take(shown).Select(f => $"• {DisplayText.Name(f)}"));
        var all = Math.Max(total, folders.Count);

        return all > Math.Min(shown, folders.Count) ? $"Not checked:\n{listed}\n…and {all - Math.Min(shown, folders.Count)} more" : $"Not checked:\n{listed}";
    }

    [RelayCommand]
    private Task StartCheckAsync() => TryAsync(() => Service.CallAsync(Methods.StartDriveCheck));

    [RelayCommand]
    private Task StopCheckAsync() => TryAsync(() => Service.CallAsync(Methods.StopDriveCheck));

    [RelayCommand]
    private Task RecheckAsync() => TryAsync(() => Service.CallAsync(Methods.RecheckHeldItems));

    /// <summary>The user put back the earlier version of a held file themselves: it is taken for the current one.</summary>
    [RelayCommand]
    private Task AcceptHeldItemAsync(HeldItemRow row) =>
        row.CanAccept ? TryAsync(() => Service.CallAsync(Methods.AcceptHeldDriveItem, new RemoteIdRequest(row.Id))) : Task.CompletedTask;

    /// <summary>A held item whose signatures do not check out, which the user is asked about before it is used anyway.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirmingUseHeld))]
    public partial HeldItemRow? ConfirmingUseHeld { get; set; }

    public bool IsConfirmingUseHeld => ConfirmingUseHeld is not null;

    [RelayCommand]
    private void AskToUseHeldItem(HeldItemRow row)
    {
        if (row.CanUseAnyway)
        {
            ConfirmingUseHeld = row;
        }
    }

    [RelayCommand]
    private void CancelUseHeldItem() => ConfirmingUseHeld = null;

    /// <summary>
    /// The user knows where a held item came from: it is taken exactly as it is now. Asked only for the item they were
    /// asked about; if it has left the list meanwhile, the service says so.
    /// </summary>
    [RelayCommand]
    private async Task UseHeldItemAsync()
    {
        if (ConfirmingUseHeld is not { } row)
        {
            return;
        }

        if (await TryAsync(() => Service.CallAsync(Methods.AcceptHeldDriveItem, new RemoteIdRequest(row.Id))))
        {
            ConfirmingUseHeld = null;
        }
    }

    [RelayCommand]
    private void AskToSignOut()
    {
        ForgetFoldersOnSignOut = false;
        KeptCodeBeforeSignOut = false;
        KeptArchiveCodesBeforeSignOut = false;
        IsConfirmingSignOut = true;
    }

    [RelayCommand]
    private void CancelSignOut() => IsConfirmingSignOut = false;

    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private async Task SignOutAsync()
    {
        if (await TryAsync(() => Service.CallAsync(Methods.SignOut, new SignOutRequest(ForgetFoldersOnSignOut), timeout: TimeSpan.FromSeconds(60))))
        {
            IsConfirmingSignOut = false;
        }
    }
}

/// <summary>A held item as the Account page lists it.</summary>
/// <param name="CanAccept">An earlier version of a file put back, which the user may have done: it has an Accept button.</param>
/// <param name="CanUseAnyway">An item whose signatures do not check out, which the user may know: it can be used anyway, once confirmed.</param>
public sealed record HeldItemRow(string Title, string Problem, string Detail, string Id = "", bool CanAccept = false, bool CanUseAnyway = false)
{
    public static HeldItemRow From(HeldDriveItemInfo item)
    {
        var what = item.IsFolder switch
        {
            true => "A folder",
            false => "A file",
            null => "An item",
        };

        var title = item.Location is { } location ? $"{what} in {location}" : $"{what} on your Drive";
        var problem = item.Problem ?? item.Reason switch
        {
            "unverified" => "It is not signed by any of your keys.",
            "rolled-back" => "An earlier name or version of it has been put back.",
            _ => "It could not be decrypted.",
        };

        return new HeldItemRow(
            title,
            problem,
            $"Held since {item.SinceUtc.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}.",
            item.Id,
            item.CanAccept && item.Reason == "rolled-back",
            item.CanAccept && item.Reason == "unverified");
    }
}

public sealed partial class AboutViewModel(IServiceClient service, Action<string> report) : PageViewModel(service, report)
{
    public override string Title => "About";

    public override string Icon => "InfoIcon";

    public string Version { get; } = typeof(AboutViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>
    /// Which of Proton's sources this build is made of: a digest of the pinned commits, this project's patches and the
    /// Rust crates' lock (build/upstream.lock, build/patches, build/proton-crypto-ffi.Cargo.lock), set by the AppImage
    /// build. Anyone can work it out from the repository at the same commit and compare.
    /// </summary>
    public string SourceDigest { get; } = typeof(AboutViewModel).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "SourceDigest" && !string.IsNullOrEmpty(a.Value))?.Value is { } digest
        ? $"Proton's sources, as patched: {digest}"
        : "Proton's sources, as patched: not recorded (a development build)";

    /// <summary>The sync service's version, as it says it: the same as the app's when both are of one build.</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    public partial string ServiceVersionText { get; set; } = "Sync service: not running";

    /// <summary>Where the logs are (the service's own, and the detailed one when it is on).</summary>
    public string LogFolder { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } state && Path.IsPathRooted(state)
            ? state
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"),
        AppFolders.Name);

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    public partial string CopiedNote { get; set; } = string.Empty;

    /// <summary>Puts text on the clipboard of the window the page is in; set by the view.</summary>
    public Func<string, Task>? CopyText { get; set; }

    private ServiceState? _state;

    public override void Update(ServiceState state)
    {
        _state = state;
        ServiceVersionText = state.ServiceVersion is { Length: > 0 } version
            ? $"Sync service: version {version.Split('+')[0]}{(SameBuild(version) ? string.Empty : " (not the same build as this window: restart DA Drive)")}"
            : "Sync service: version not known";
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void OpenLogFolder() => Services.Desktop.Open(LogFolder);

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task CopyDetailsAsync()
    {
        if (CopyText is not { } copy)
        {
            return;
        }

        await TryAsync(() => copy(Details(_state)));
        CopiedNote = "Copied. It names no files, no folders and not your account: look it over before you send it.";
    }

    private static bool SameBuild(string serviceVersion) =>
        typeof(AboutViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion is not { } mine || mine == serviceVersion;

    /// <summary>
    /// What a report about a problem needs to know of this computer and of DA Drive: versions, the system, the desktop, and
    /// how syncing stands in numbers. No file or folder names, no paths, no account.
    /// </summary>
    internal string Details(ServiceState? state)
    {
        var lines = new List<string>
        {
            $"DA Drive {Version} ({SourceDigest})",
            ServiceVersionText,
            $"System: {OsName()}, Linux {Environment.OSVersion.Version}",
            $"Desktop: {Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "not known"}, {Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "session type not known"}",
        };

        if (state is not null)
        {
            lines.Add($"Status: {state.Status}; {(state.Account.SignedIn ? "signed in" : "not signed in")}");
            lines.Add($"Sync folders: {state.Folders.Count}" + (state.Folders.Count == 0 ? string.Empty
                : " (" + string.Join(", ", state.Folders.GroupBy(f => f.Status).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key}"))
                    + (state.Folders.Count(f => f.Encrypted) is var encrypted and > 0 ? $"; {encrypted} encrypted" : string.Empty) + ")"));
            lines.Add($"Archives: {state.Archives?.Count ?? 0}");
            lines.Add($"Change records: {(state.Records?.On == true ? "on" : "off")}; Drive history: {(state.Settings.JournalEnabled ? "on" : "off")}; detailed log: {(state.Settings.DetailedLog ? "on" : "off")}");
            lines.Add($"Held: {state.HeldDriveItemCount} items, {state.DamagedFileCount} damaged files, {state.HeldFolderRemovalCount} folder removals");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string OsName()
    {
        try
        {
            foreach (var line in File.ReadLines("/etc/os-release"))
            {
                if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                {
                    return line["PRETTY_NAME=".Length..].Trim('"');
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Said as not known.
        }

        return "not known";
    }
}
