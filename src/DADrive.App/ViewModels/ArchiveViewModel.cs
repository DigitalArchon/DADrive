// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>One archive, as a card on the Archive page: what it is, how it stands, and what can be done with it.</summary>
public sealed partial class ArchiveItemViewModel : ObservableObject
{
    private readonly ArchiveViewModel _owner;

    public ArchiveItemViewModel(FolderInfo info, ArchiveViewModel owner)
    {
        _owner = owner;
        Info = info;
    }

    /// <summary>What the service says of it now; changed in place, so that a code being typed on the card stays.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(LocalPath), nameof(IsRunning), nameof(IsOwnCode), nameof(WhereText), nameof(EncryptionText), nameof(StatusText), nameof(ProblemText), nameof(HasProblem),
        nameof(ProgressText), nameof(CanUpdate), nameof(CanStop), nameof(CanUnlock), nameof(CanLock), nameof(CanKeepKey), nameof(CanForgetKey), nameof(IsBusy))]
    public partial FolderInfo Info { get; set; }

    partial void OnInfoChanged(FolderInfo value)
    {
        // What was being asked may no longer fit (the run ended, the key came): the question goes.
        if (Mode is "update-code" && (value.Archive?.KeyHere == true || !value.Paused)
            || Mode is "unlock" && value.Archive?.KeyHere == true
            || Mode is "forget" && !CanForgetKey)
        {
            CancelMode();
        }
    }

    public int Id => Info.Id;

    private ArchiveInfo Archive => Info.Archive ?? new ArchiveInfo(DateTime.MinValue, null, ArchiveEncryption.None);

    public string Name => Info.RemoteFolderName;

    public string LocalPath => Info.LocalPath;

    /// <summary>Being archived, or brought up to date: running.</summary>
    public bool IsRunning => !Info.Paused;

    public bool IsBusy => IsRunning && Info.Status is FolderStatus.Starting or FolderStatus.Syncing;

    public bool IsOwnCode => Archive.Encryption == ArchiveEncryption.OwnCode;

    public string WhereText => Archive.Encryption == ArchiveEncryption.None
        ? $"In \"Archives\" at the top of your Drive · from {DisplayText.Safe(LocalPath)}"
        : $"At the top of your Drive · from {DisplayText.Safe(LocalPath)}";

    public string EncryptionText => Archive.Encryption switch
    {
        ArchiveEncryption.DriveCode => "Encrypted with your DA Drive code",
        ArchiveEncryption.OwnCode when Archive.KeyKept => "Encrypted with its own code · its key is kept on this computer",
        ArchiveEncryption.OwnCode when Archive.KeyHere && IsRunning => "Encrypted with its own code · its key is forgotten here when this run ends",
        ArchiveEncryption.OwnCode when Archive.KeyHere => "Encrypted with its own code · unlocked until DA Drive stops",
        ArchiveEncryption.OwnCode => "Encrypted with its own code · locked: its key is not kept on this computer",
        _ => "Not encrypted",
    };

    public string StatusText => IsRunning
        ? Info.Status switch
        {
            FolderStatus.Incomplete => "Held: not all of it can go up",
            FolderStatus.Missing => "Its folder is not there",
            FolderStatus.Failed => "Problem",
            _ when Archive.DoneUtc is null => "Archiving…",
            _ => "Bringing up to date…",
        }
        : Archive.DoneUtc is { } done
            ? $"All on the Drive as of {done.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}"
            : "Stopped before all of it was on the Drive";

    /// <summary>Why it is not going as it should, while it runs.</summary>
    public string? ProblemText => IsRunning ? Info.Problem ?? Info.NotSynced : null;

    public bool HasProblem => ProblemText is not null;

    public string ProgressText => IsRunning && Info.ItemsLeft is { } left and > 0 ? SyncProgress.Left(left, capital: true) : string.Empty;

    public bool CanUpdate => !IsRunning;

    public bool CanStop => IsRunning;

    public bool CanUnlock => IsOwnCode && !Archive.KeyHere;

    /// <summary>Unlocked for this session only: it can be put away again.</summary>
    public bool CanLock => IsOwnCode && Archive.KeyHere && !Archive.KeyKept && !IsRunning;

    public bool CanKeepKey => IsOwnCode && Archive.KeyHere && !Archive.KeyKept;

    public bool CanForgetKey => IsOwnCode && Archive.KeyKept;

    /// <summary>
    /// What the card asks or shows now: "update-code" (its code, to bring it up to date), "unlock" (its code, to open
    /// it), "forget" (whether to forget its key), "remove" (whether to take it off the list), "sheet" (its recovery sheet).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAskingCode), nameof(IsUnlocking), nameof(IsConfirmingForget), nameof(IsConfirmingRemove), nameof(IsShowingSheet), nameof(CodeQuestion), nameof(CodeButtonLabel))]
    public partial string? Mode { get; set; }

    public bool IsAskingCode => Mode is "update-code" or "unlock";

    public bool IsUnlocking => Mode == "unlock";

    public bool IsConfirmingForget => Mode == "forget";

    public bool IsConfirmingRemove => Mode == "remove";

    public bool IsShowingSheet => Mode == "sheet";

    public string CodeQuestion => Mode == "unlock"
        ? "Type this archive's own code to open it on this computer."
        : "This archive's key is not kept on this computer. Type its own code to bring it up to date.";

    public string CodeButtonLabel => Mode == "unlock" ? "Unlock" : "Update";

    /// <summary>The archive's code as the user types it. Not kept once used.</summary>
    [ObservableProperty]
    public partial string TypedCode { get; set; } = string.Empty;

    /// <summary>The code typed is a chosen passphrase, not a generated code.</summary>
    [ObservableProperty]
    public partial bool CodeIsPassphrase { get; set; }

    /// <summary>For unlocking: keep its key on this computer from now on.</summary>
    [ObservableProperty]
    public partial bool KeepAfterUnlock { get; set; }

    [ObservableProperty]
    public partial string SheetText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CopyNote { get; set; } = string.Empty;

    public string ForgetQuestion => $"Forget the key of \"{DisplayText.Safe(Name)}\" on this computer? Afterwards not even the names in it can be read here until you type its code again, and if that code is lost, nothing can ever open the archive again.";

    public string RemoveQuestion => (IsOwnCode
            ? $"Take \"{DisplayText.Safe(Name)}\" off the list? Its copy on the Drive stays, and so does the folder here, but its key is forgotten on this computer: on the Drive page it then opens only with its code. "
            : $"Take \"{DisplayText.Safe(Name)}\" off the list? Its copy on the Drive stays as it is, and so does the folder here. ")
        + "It can no longer be brought up to date from here: archiving the folder again makes a new archive.";

    [RelayCommand]
    private Task UpdateAsync()
    {
        if (IsOwnCode && !Archive.KeyHere)
        {
            StartAskingCode("update-code");

            return Task.CompletedTask;
        }

        return _owner.UpdateAsync(this, null, false);
    }

    [RelayCommand]
    private Task StopAsync() => _owner.CallAsync(Methods.StopArchive, new FolderIdRequest(Id));

    [RelayCommand]
    private void StartUnlock() => StartAskingCode("unlock");

    private void StartAskingCode(string mode)
    {
        TypedCode = string.Empty;
        KeepAfterUnlock = false;
        Mode = mode;
    }

    [RelayCommand]
    private async Task ConfirmCodeAsync()
    {
        var code = TypedCode;
        if (code.Length == 0)
        {
            return;
        }

        var done = Mode == "unlock"
            ? await _owner.CallAsync(Methods.UnlockArchive, new ArchiveCodeRequest(Id, code, CodeIsPassphrase, KeepAfterUnlock), TimeSpan.FromMinutes(2))
            : await _owner.UpdateAsync(this, code, CodeIsPassphrase);
        if (done)
        {
            CancelMode();
        }
    }

    [RelayCommand]
    private void CancelMode()
    {
        TypedCode = string.Empty;
        SheetText = string.Empty;
        CopyNote = string.Empty;
        Mode = null;
    }

    [RelayCommand]
    private Task LockAsync() => _owner.CallAsync(Methods.LockArchive, new FolderIdRequest(Id));

    [RelayCommand]
    private Task KeepKeyAsync() => _owner.CallAsync(Methods.KeepArchiveKey, new FolderIdRequest(Id));

    [RelayCommand]
    private void AskToForgetKey() => Mode = "forget";

    [RelayCommand]
    private async Task ForgetKeyAsync()
    {
        if (await _owner.CallAsync(Methods.ForgetArchiveKey, new FolderIdRequest(Id)))
        {
            CancelMode();
        }
    }

    [RelayCommand]
    private void AskToRemove() => Mode = "remove";

    [RelayCommand]
    private async Task RemoveAsync()
    {
        if (await _owner.CallAsync(Methods.RemoveArchive, new FolderIdRequest(Id), TimeSpan.FromMinutes(2)))
        {
            CancelMode();
        }
    }

    [RelayCommand]
    private async Task ShowSheetAsync()
    {
        if (await _owner.SheetOfAsync(this) is { } text)
        {
            SheetText = text;
            CopyNote = string.Empty;
            Mode = "sheet";
        }
    }

    [RelayCommand]
    private async Task CopySheetAsync()
    {
        if (SheetText.Length > 0)
        {
            CopyNote = await _owner.CopyAsync(SheetText);
        }
    }

    [RelayCommand]
    private Task ShowOnDriveAsync() => _owner.ShowOnDriveAsync(this);
}

/// <summary>
/// Archives: a folder of this computer copied to the Drive, plain or encrypted, and brought up to date when the user
/// says. Made here, in a panel above the list, and listed with what can be done with each.
/// </summary>
public sealed partial class ArchiveViewModel : PageViewModel
{
    /// <summary>Making an archive starts its Drive folder, and its engine, before the service answers.</summary>
    private static readonly TimeSpan StartLimit = Methods.AddFolderLimit;

    private readonly Func<string, Task>? _showOnDrive;

    /// <summary>Codes of archives made in this session, by archive: what their recovery sheet shows besides the header, until it has been shown once.</summary>
    private readonly Dictionary<int, (string Code, bool Passphrase)> _newCodes = [];

    private CancellationTokenSource? _previewing;

    /// <param name="showOnDrive">Opens the Drive page in a Drive folder, by its ID.</param>
    public ArchiveViewModel(IServiceClient service, Action<string> report, Func<string, Task>? showOnDrive = null)
        : base(service, report)
    {
        _showOnDrive = showOnDrive;
        Archives.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasArchives));
            OnPropertyChanged(nameof(ShowsNoArchives));
        };
    }

    public override string Title => "Archive";

    public override string Icon => "ArchiveIcon";

    /// <summary>Puts text on the clipboard: set by the view.</summary>
    public Func<string, Task>? CopyText { get; set; }

    public ObservableCollection<ArchiveItemViewModel> Archives { get; } = [];

    public bool HasArchives => Archives.Count > 0;

    public bool ShowsNoArchives => !HasArchives && !IsMaking;

    /// <summary>Whether an encrypted folder or encrypted archive is set up here (else the first one asks whether the DA Drive code is kept elsewhere).</summary>
    private bool _hasEncrypted;

    /// <summary>Whether this computer has the DA Drive code.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriveCodeHint))]
    public partial bool HasDriveCode { get; set; }

    public override void Update(ServiceState state)
    {
        var archives = state.Archives ?? [];
        ListSync.Update(Archives, [.. archives.Select(a => a.Id)], card => card.Id, id => new ArchiveItemViewModel(archives.First(a => a.Id == id), this));
        foreach (var card in Archives)
        {
            card.Info = archives.First(a => a.Id == card.Id);
        }

        _hasEncrypted = state.Folders.Any(f => f.Encrypted) || archives.Any(a => a.Encrypted);
        HasDriveCode = state.Code?.Held == true;
        if (!state.Account.SignedIn)
        {
            CancelMaking();
        }

        OnPropertyChanged(nameof(AsksKeptDriveCode));
        OnPropertyChanged(nameof(CanStart));
    }

    // --- Making an archive

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsNoArchives))]
    public partial bool IsMaking { get; set; }

    /// <summary>The folder of this computer to archive.</summary>
    [ObservableProperty]
    public partial string LocalPath { get; set; } = string.Empty;

    /// <summary>The archive's name on the Drive: the folder's own, unless the user changed it.</summary>
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    private bool _nameTouched;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlain), nameof(IsDriveCode), nameof(IsOwnCode), nameof(AsksKeptDriveCode), nameof(CanStart), nameof(NameHint))]
    public partial ArchiveEncryption Encryption { get; set; }

    public bool IsPlain
    {
        get => Encryption == ArchiveEncryption.None;
        set
        {
            if (value)
            {
                Encryption = ArchiveEncryption.None;
            }
        }
    }

    public bool IsDriveCode
    {
        get => Encryption == ArchiveEncryption.DriveCode;
        set
        {
            if (value)
            {
                Encryption = ArchiveEncryption.DriveCode;
            }
        }
    }

    public bool IsOwnCode
    {
        get => Encryption == ArchiveEncryption.OwnCode;
        set
        {
            if (value)
            {
                Encryption = ArchiveEncryption.OwnCode;
            }
        }
    }

    public string NameHint => IsPlain
        ? "It goes into \"Archives\" at the top of your Drive, under this name."
        : "It is an encrypted folder at the top of your Drive. Its name is not encrypted: Proton can read it, so give it a name that says nothing. (Of what is inside, Proton sees how many items there are, how they nest, their sizes and when they change, and no name or content.)";

    public string DriveCodeHint => HasDriveCode
        ? "It opens with your DA Drive code, on any computer that has it, like your encrypted folders."
        : "Your DA Drive code comes first: create it, or paste the one your other computers use (Account, DA Drive code).";

    /// <summary>For its own code: a generated code (true) or a passphrase the user chooses (false).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChoosesPassphrase), nameof(CanStart))]
    public partial bool MakesCode { get; set; } = true;

    public bool ChoosesPassphrase
    {
        get => !MakesCode;
        set => MakesCode = !value;
    }

    /// <summary>The code made for the archive, shown to be written down: made anew each time the panel opens.</summary>
    [ObservableProperty]
    public partial string GeneratedCode { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial string Passphrase { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial string PassphraseAgain { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaskChar))]
    public partial bool ShowTyped { get; set; }

    public char MaskChar => ShowTyped ? '\0' : '•';

    [ObservableProperty]
    public partial string StrengthText { get; set; } = string.Empty;

    private bool _strongEnough;

    /// <summary>For its own code: its key kept on this computer (true), or forgotten whenever a run ends (false).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForgetsKey))]
    public partial bool KeepsKey { get; set; } = true;

    public bool ForgetsKey
    {
        get => !KeepsKey;
        set => KeepsKey = !value;
    }

    /// <summary>The user's word that the archive's own code is kept somewhere other than this computer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial bool KeptOwnCode { get; set; }

    /// <summary>For the first encrypted thing here, with the DA Drive code: the user's word that the code is kept elsewhere.</summary>
    public bool AsksKeptDriveCode => IsDriveCode && !_hasEncrypted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial bool KeptDriveCode { get; set; }

    /// <summary>What the service said archiving the folder so would do, for what is typed now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewText), nameof(PreviewProblem), nameof(AsksAboutArchives), nameof(CanStart))]
    public partial ArchivePreview? Preview { get; set; }

    [ObservableProperty]
    public partial bool IsPreviewing { get; set; }

    public string PreviewText => Preview is { Problem: null } p
        ? $"{p.Where}. {(p.Capped ? $"More than {p.Items:N0}" : $"{p.Items:N0}")} file{(p.Items == 1 && !p.Capped ? string.Empty : "s")} and folders go up; then it stops, and is brought up to date only when you say."
        : string.Empty;

    public string? PreviewProblem => Preview?.Problem;

    /// <summary>"Archives" at the top of the Drive is there, and not known here to be plain: the user says first.</summary>
    public bool AsksAboutArchives => Preview?.AskAboutArchives is not null;

    public bool CanStart => Preview is { Problem: null, AskAboutArchives: null } && !IsPreviewing
        && (!AsksKeptDriveCode || KeptDriveCode)
        && (!IsOwnCode || (KeptOwnCode && (MakesCode ? GeneratedCode.Length > 0 : _strongEnough && Passphrase == PassphraseAgain)));

    partial void OnLocalPathChanged(string value)
    {
        if (!_nameTouched)
        {
            _settingName = true;
            Name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(value.Trim()));
            _settingName = false;
        }

        PreviewSoon();
    }

    private bool _settingName;

    partial void OnNameChanged(string value)
    {
        if (!_settingName)
        {
            _nameTouched = value.Length > 0;
        }

        PreviewSoon();
    }

    partial void OnEncryptionChanged(ArchiveEncryption value) => PreviewSoon();

    partial void OnPassphraseChanged(string value) => RefreshStrength();

    partial void OnMakesCodeChanged(bool value) => RefreshStrength();

    [RelayCommand]
    private void StartMaking()
    {
        CancelMaking();
        GeneratedCode = NewCode();
        IsMaking = true;
    }

    private static string NewCode() => DADrive.Encryption.DADriveCode.New().ToString();

    [RelayCommand]
    private void CancelMaking()
    {
        _previewing?.Cancel();
        IsMaking = false;
        _nameTouched = false;
        LocalPath = string.Empty;
        Name = string.Empty;
        Encryption = ArchiveEncryption.None;
        MakesCode = true;
        GeneratedCode = string.Empty;
        Passphrase = string.Empty;
        PassphraseAgain = string.Empty;
        ShowTyped = false;
        KeepsKey = true;
        KeptOwnCode = false;
        KeptDriveCode = false;
        Preview = null;
    }

    /// <summary>The service is asked what archiving would do a moment after the user stops typing.</summary>
    private async void PreviewSoon()
    {
        _previewing?.Cancel();
        Preview = null;
        if (!IsMaking || LocalPath.Trim().Length == 0 || Name.Length == 0)
        {
            IsPreviewing = false;

            return;
        }

        using var request = new CancellationTokenSource();
        _previewing = request;
        IsPreviewing = true;
        try
        {
            await Task.Delay(300, request.Token);
            var preview = await Service.CallAsync<ArchivePreview>(Methods.PreviewArchive, new ArchivePreviewRequest(LocalPath.Trim(), Name, Encryption), TimeSpan.FromSeconds(60), request.Token);
            if (!request.IsCancellationRequested)
            {
                Preview = preview;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            if (!request.IsCancellationRequested)
            {
                Preview = new ArchivePreview(ex.Message, 0, false, string.Empty);
            }
        }
        finally
        {
            if (ReferenceEquals(_previewing, request))
            {
                _previewing = null;
                IsPreviewing = false;
                OnPropertyChanged(nameof(CanStart));
            }
        }
    }

    private CancellationTokenSource? _estimating;

    private async void RefreshStrength()
    {
        _estimating?.Cancel();
        StrengthText = string.Empty;
        _strongEnough = false;
        OnPropertyChanged(nameof(CanStart));
        if (MakesCode || Passphrase.Length == 0)
        {
            return;
        }

        var text = Passphrase;
        using var request = new CancellationTokenSource();
        _estimating = request;
        try
        {
            await Task.Delay(150, request.Token);
            var estimate = await Task.Run(() => DADrive.Encryption.Passphrase.Estimate(text), request.Token);
            if (!request.IsCancellationRequested)
            {
                _strongEnough = estimate.Accepted;
                StrengthText = $"{estimate.Bits} estimated bits · {estimate.Characters} characters" +
                    (estimate.Accepted ? " · Meets the minimum" : " · Add more unrelated words or random characters");
                OnPropertyChanged(nameof(CanStart));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ArgumentException)
        {
            if (!request.IsCancellationRequested)
            {
                StrengthText = "Enter complete Unicode characters.";
            }
        }
        finally
        {
            if (ReferenceEquals(_estimating, request))
            {
                _estimating = null;
            }
        }
    }

    /// <summary>The user's word on "Archives" at the top of the Drive: plain, or one of their encrypted folders.</summary>
    [RelayCommand]
    private async Task AnswerArchivesAsync(string? answer)
    {
        if (Preview?.AskAboutArchives is { } id && await TryAsync(() => Service.CallAsync(Methods.AnswerTopFolder, new TopFolderAnswer(id, answer == "encrypted"))))
        {
            PreviewSoon();
        }
    }

    [RelayCommand]
    private async Task CopyCodeAsync()
    {
        if (GeneratedCode.Length > 0)
        {
            Report(await CopyAsync(GeneratedCode));
        }
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (!CanStart)
        {
            return;
        }

        var code = IsOwnCode ? MakesCode ? GeneratedCode : Passphrase : null;
        var passphrase = IsOwnCode && !MakesCode;
        var request = new ArchiveRequest(LocalPath.Trim(), Name, Encryption, code, passphrase, KeepsKey);
        FolderInfo? made = null;
        if (await TryAsync(async () => made = await Service.CallAsync<FolderInfo>(Methods.ArchiveFolder, request, StartLimit)) && made is not null)
        {
            if (code is not null)
            {
                _newCodes[made.Id] = (code, passphrase);
            }

            Report(IsOwnCode
                ? $"\"{DisplayText.Safe(Name)}\" is going up. Its recovery sheet is on its card: keep it with the code."
                : $"\"{DisplayText.Safe(Name)}\" is going up. It stops by itself once all of it is on the Drive.");
            CancelMaking();
        }
    }

    // --- What the cards ask for

    internal async Task<bool> CallAsync(string method, object parameters, TimeSpan? timeout = null) =>
        await TryAsync(() => Service.CallAsync(method, parameters, timeout ?? TimeSpan.FromSeconds(75)));

    internal Task<bool> UpdateAsync(ArchiveItemViewModel card, string? code, bool passphrase) =>
        CallAsync(Methods.UpdateArchive, new ArchiveCodeRequest(card.Id, code, passphrase), TimeSpan.FromMinutes(2));

    /// <summary>The recovery sheet of an archive with its own code, as text: its header, and its code if it was made in this session.</summary>
    internal async Task<string?> SheetOfAsync(ArchiveItemViewModel card)
    {
        ArchiveSheet? sheet = null;
        if (!await TryAsync(async () => sheet = await Service.CallAsync<ArchiveSheet>(Methods.ArchiveSheet, new FolderIdRequest(card.Id))) || sheet is null)
        {
            return null;
        }

        var text = new System.Text.StringBuilder();
        text.AppendLine("DA Drive recovery sheet for an archive with its own code");
        text.AppendLine();
        text.AppendLine($"Archive \"{DisplayText.Name(sheet.Name)}\": {sheet.Where}");
        if (_newCodes.TryGetValue(card.Id, out var made))
        {
            text.AppendLine(made.Passphrase ? "Code type: chosen passphrase" : "Code type: generated, eight groups of four");
            text.AppendLine("Its code:");
            text.AppendLine(made.Code);
        }
        else
        {
            text.AppendLine("Its code: not kept by DA Drive. Write it here from where you keep it.");
        }

        text.AppendLine("Its header:");
        text.AppendLine(sheet.Header);
        if (sheet.Check is { } check)
        {
            text.AppendLine($"The four letters of its key, the same on every computer that opens it: {check}");
        }

        text.AppendLine();
        text.AppendLine("To open it in DA Drive: the Drive page, the archive, \"Open with its code…\". To open a download of it from Proton Drive without DA Drive's sync: dadrive decrypt DOWNLOAD OUTPUT (add --header with the header above if the download has no .dadrive-encrypted file).");
        text.Append("Keep this somewhere safe, such as a password manager. Without the code, nobody can open the archive, you included.");

        return text.ToString();
    }

    internal async Task<string> CopyAsync(string text)
    {
        if (CopyText is not { } copy)
        {
            return "The desktop did not take it. Select the text and copy it yourself.";
        }

        try
        {
            await copy(text).WaitAsync(TimeSpan.FromSeconds(5));

            return "Copied. Paste it into your password manager now: other apps can read the clipboard.";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or NotSupportedException)
        {
            return "The desktop did not take it. Select the text and copy it yourself.";
        }
    }

    internal Task ShowOnDriveAsync(ArchiveItemViewModel card) => _showOnDrive?.Invoke(card.Info.RemoteFolderId) ?? Task.CompletedTask;
}
