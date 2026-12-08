// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>
/// The DA Drive code, on the Account page: made on one computer, pasted on the others, shown again when asked. The
/// app holds the code only while it is on the screen or being typed.
/// </summary>
public sealed partial class AccountViewModel
{
    /// <summary>How long putting the code on the clipboard may take: the clipboard belongs to the desktop, which may not answer.</summary>
    private static readonly TimeSpan CopyLimit = TimeSpan.FromSeconds(3);

    [ObservableProperty]
    public partial bool CodeAvailable { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetUpCode), nameof(CanForgetCode))]
    public partial bool HasCode { get; set; }

    /// <summary>What the code's card says of this computer, in words.</summary>
    [ObservableProperty]
    public partial string CodeStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanForgetCode))]
    public partial string CodeProblem { get; set; } = string.Empty;

    /// <summary>There is a code here to forget, or one that cannot be read and can only be forgotten.</summary>
    public bool CanForgetCode => HasCode || CodeProblem.Length > 0;

    /// <summary>The code while it is shown; empty otherwise. It is never kept by the app longer than it is shown.</summary>
    [ObservableProperty]
    public partial string ShownCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsShowingCode { get; set; }

    /// <summary>The code was made just now: the user is told to keep it before anything else.</summary>
    [ObservableProperty]
    public partial bool IsCodeNew { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSetUpCode))]
    public partial bool IsEnteringCode { get; set; }

    public string OwnCodeWarning =>
        "A passphrase needs at least 16 characters and 70 estimated bits. Aim for 160 bits. Add unrelated words or random characters to make it stronger.";

    [ObservableProperty]
    public partial bool IsPassphrase { get; set; }

    /// <summary>A passphrase is being chosen now: its strength is shown, and it is typed twice.</summary>
    [ObservableProperty]
    public partial bool IsChoosingPassphrase { get; set; }

    /// <summary>The chosen passphrase typed a second time.</summary>
    [ObservableProperty]
    public partial string TypedAgain { get; set; } = string.Empty;

    /// <summary>
    /// A passphrase is shown as dots while it is typed, unless the user asks to see it (review of rc.12: it was shown
    /// whole, twice when chosen, to anyone looking at the screen or at a screen share).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaskChar))]
    public partial bool ShowTyped { get; set; }

    /// <summary>What a passphrase's characters are shown as: a dot, or themselves when asked for. A generated code shows.</summary>
    public char MaskChar => IsPassphrase && !ShowTyped ? '\u2022' : '\0';

    partial void OnIsPassphraseChanged(bool value) => OnPropertyChanged(nameof(MaskChar));
    [ObservableProperty]
    public partial string StrengthText { get; set; } = string.Empty;

    private CancellationTokenSource? _estimating;
    private readonly SemaphoreSlim _estimateSlot = new(1);

    partial void OnTypedCodeChanged(string value) => RefreshStrength();
    partial void OnIsChoosingPassphraseChanged(bool value) => RefreshStrength();

    private async void RefreshStrength()
    {
        _estimating?.Cancel();
        StrengthText = string.Empty;
        if (!IsChoosingPassphrase || TypedCode.Length == 0) return;
        var text = TypedCode;
        using var request = new CancellationTokenSource();
        _estimating = request;
        try
        {
            await Task.Delay(150, request.Token);
            await _estimateSlot.WaitAsync(request.Token);
            try
            {
                var estimate = await Task.Run(() => Encryption.Passphrase.Estimate(text), request.Token);
                if (!request.IsCancellationRequested)
                    StrengthText = $"{estimate.Bits} estimated bits · {estimate.Characters} characters" +
                        (estimate.Accepted ? " · Meets the minimum" : " · Add more unrelated words or random characters");
            }
            finally { _estimateSlot.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (ArgumentException) { if (!request.IsCancellationRequested) StrengthText = "Enter complete Unicode characters."; }
        finally { if (ReferenceEquals(_estimating, request)) _estimating = null; }
    }

    /// <summary>The code as the user types or pastes it.</summary>
    [ObservableProperty]
    public partial string TypedCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsConfirmingForgetCode { get; set; }

    /// <summary>Says the code was put on the clipboard, or that it could not be; empty otherwise.</summary>
    [ObservableProperty]
    public partial string CopyNote { get; set; } = string.Empty;

    /// <summary>
    /// The recovery sheet while it is shown: the code, and each encrypted folder's header, to keep together somewhere
    /// safe. Empty otherwise; like the code, it is not kept by the app longer than it is shown.
    /// </summary>
    [ObservableProperty]
    public partial string RecoverySheet { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsShowingSheet { get; set; }

    /// <summary>The buttons that make or take a code are offered: there is none here, and none is being typed.</summary>
    public bool CanSetUpCode => !HasCode && !IsEnteringCode;

    /// <summary>Puts text on the desktop's clipboard; set by the page's view, which owns the window. Null without a window.</summary>
    public Func<string, Task>? CopyText { get; set; }

    private void UpdateCode(CodeInfo? code)
    {
        CodeAvailable = code?.Available == true;
        HasCode = code?.Held == true;
        CodeProblem = code?.Problem ?? string.Empty;
        CodeStatus = DescribeCode(code);
        if (!HasCode)
        {
            // Nothing of a code that is no longer here stays on the screen.
            HideCode();
            HideSheet();
        }

        if (!CanForgetCode)
        {
            IsConfirmingForgetCode = false;
        }
        else
        {
            TypedCode = string.Empty;
            TypedAgain = string.Empty;
            IsEnteringCode = false;
        }
    }

    internal static string DescribeCode(CodeInfo? code) => code switch
    {
        { Held: true } => $"This computer has your code. Check: {code.Check}. Those four letters and digits are the same on every computer that has the same code.",
        { Available: false } => "Not available here: the code needs a Proton account and the desktop keyring.",
        _ => "This computer has no code yet.",
    };

    /// <summary>
    /// How many times the page was put away (<see cref="PutCodeAway"/>): an answer asked for before the last time is not
    /// shown. It was: the code, or the recovery sheet, was on the screen again when the window came back.
    /// </summary>
    private int _putAway;

    [RelayCommand]
    private Task CreateCodeAsync() => TryAsync(async () =>
    {
        var asked = _putAway;
        var answer = await Service.CallAsync<CodeAnswer>(Methods.CreateCode);
        if (asked != _putAway)
        {
            // Made, and kept here: "Show" shows it when the page is in front again.
            return;
        }

        ShownCode = answer?.Code ?? string.Empty;
        IsShowingCode = ShownCode.Length > 0;
        IsCodeNew = IsShowingCode;
    });

    [RelayCommand]
    private void StartChoosingPassphrase()
    {
        StartEnteringCode();
        IsPassphrase = true;
        IsChoosingPassphrase = true;
    }

    [RelayCommand]
    private void StartEnteringPassphrase()
    {
        StartEnteringCode();
        IsPassphrase = true;
    }

    [RelayCommand]
    private void StartEnteringCode()
    {
        IsPassphrase = false;
        IsChoosingPassphrase = false;
        ShowTyped = false;
        TypedCode = string.Empty;
        TypedAgain = string.Empty;
        IsEnteringCode = true;
    }

    [RelayCommand]
    private void CancelEnteringCode()
    {
        TypedCode = string.Empty;
        TypedAgain = string.Empty;
        IsEnteringCode = false;
    }

    [RelayCommand]
    private async Task EnterCodeAsync()
    {
        var code = TypedCode;
        if (IsChoosingPassphrase && !string.Equals(code, TypedAgain, StringComparison.Ordinal))
        {
            Report("The two passphrases are not the same. Type it again in both boxes.");
            return;
        }

        if (await TryAsync(() => Service.CallAsync(Methods.EnterCode, new CodeRequest(code, IsPassphrase, IsChoosingPassphrase), TimeSpan.FromMinutes(2))))
        {
            TypedCode = string.Empty;
            TypedAgain = string.Empty;
            IsEnteringCode = false;
        }
    }

    [RelayCommand]
    private Task ShowCodeAsync() => TryAsync(async () =>
    {
        var asked = _putAway;
        var answer = await Service.CallAsync<CodeAnswer>(Methods.ShowCode);
        if (asked != _putAway)
        {
            return;
        }

        ShownCode = answer?.Code ?? string.Empty;
        IsShowingCode = ShownCode.Length > 0;
        IsCodeNew = false;
    });

    [RelayCommand]
    private void HideCode()
    {
        ShownCode = string.Empty;
        IsShowingCode = false;
        IsCodeNew = false;
        CopyNote = string.Empty;
    }

    /// <summary>Puts the code shown on the clipboard, to paste into a password manager. Never waits for the desktop without a limit.</summary>
    [RelayCommand]
    private async Task CopyCodeAsync()
    {
        if (ShownCode.Length == 0 || CopyText is not { } copy)
        {
            return;
        }

        try
        {
            await copy(ShownCode).WaitAsync(CopyLimit);
            CopyNote = "Copied. Paste it into your password manager now: other apps can read the clipboard.";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or NotSupportedException)
        {
            CopyNote = "The desktop did not take it. Select the code and copy it yourself.";
        }
    }

    /// <summary>
    /// The page is no longer in front of the user (another page, or the window put away): the code is not left on a
    /// screen that will come back later, nor one half-typed in its box.
    /// </summary>
    public void PutCodeAway()
    {
        _putAway++;
        HideSheet();
        HideCode();
        TypedCode = string.Empty;
        TypedAgain = string.Empty;
        ShowTyped = false;
        IsEnteringCode = false;
    }

    [RelayCommand]
    private Task ShowSheetAsync() => TryAsync(async () =>
    {
        var asked = _putAway;
        var sheet = await Service.CallAsync<RecoverySheet>(Methods.ShowRecoverySheet);
        if (asked != _putAway)
        {
            return;
        }

        RecoverySheet = sheet is null ? string.Empty : SheetText(sheet);
        IsShowingSheet = RecoverySheet.Length > 0;
    });

    [RelayCommand]
    private void HideSheet()
    {
        RecoverySheet = string.Empty;
        IsShowingSheet = false;
        CopyNote = string.Empty;
    }

    [RelayCommand]
    private async Task CopySheetAsync()
    {
        if (RecoverySheet.Length == 0 || CopyText is not { } copy)
        {
            return;
        }

        try
        {
            await copy(RecoverySheet).WaitAsync(CopyLimit);
            CopyNote = "Copied. Paste it into your password manager now: other apps can read the clipboard.";
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or NotSupportedException)
        {
            CopyNote = "The desktop did not take it. Select the text and copy it yourself.";
        }
    }

    /// <summary>The sheet as text to keep: the code, each folder's header, and how to use them without DA Drive's sync.</summary>
    internal static string SheetText(RecoverySheet sheet)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine("DA Drive recovery sheet");
        text.AppendLine();
        text.AppendLine(sheet.Passphrase ? "Code type: chosen passphrase" : "Code type: generated, eight groups of four");
        text.AppendLine("Your DA Drive code:");
        text.AppendLine(sheet.Code);
        foreach (var folder in sheet.Folders)
        {
            text.AppendLine();
            text.AppendLine($"Encrypted folder \"{Services.DisplayText.Name(folder.Name)}\", header:");
            text.AppendLine(folder.Header);
        }

        text.AppendLine();
        text.AppendLine(sheet.Folders.Count == 0
            ? "No encrypted folder is set up on this computer."
            : "To open an encrypted folder downloaded from Proton Drive, without syncing: dadrive decrypt DOWNLOAD OUTPUT (add --header with the folder's header above if the download has no .dadrive-encrypted file).");
        text.Append("Keep this somewhere safe, such as a password manager. With it and your Proton account, anyone can open your encrypted folders; without the code, nobody can.");

        return text.ToString();
    }

    [RelayCommand]
    private void AskToForgetCode() => IsConfirmingForgetCode = true;

    [RelayCommand]
    private void CancelForgetCode() => IsConfirmingForgetCode = false;

    [RelayCommand]
    private async Task ForgetCodeAsync()
    {
        if (await TryAsync(() => Service.CallAsync(Methods.ForgetCode)))
        {
            IsConfirmingForgetCode = false;
            HideCode();
        }
    }
}
