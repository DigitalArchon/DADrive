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

    /// <summary>The code as the user types or pastes it.</summary>
    [ObservableProperty]
    public partial string TypedCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsConfirmingForgetCode { get; set; }

    /// <summary>Says the code was put on the clipboard, or that it could not be; empty otherwise.</summary>
    [ObservableProperty]
    public partial string CopyNote { get; set; } = string.Empty;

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
        }

        if (!CanForgetCode)
        {
            IsConfirmingForgetCode = false;
        }
        else
        {
            TypedCode = string.Empty;
            IsEnteringCode = false;
        }
    }

    internal static string DescribeCode(CodeInfo? code) => code switch
    {
        { Held: true } => $"This computer has your code. Check: {code.Check}. Those four letters and digits are the same on every computer that has the same code.",
        { Available: false } => "Not available here: the code needs a Proton account and the desktop keyring.",
        _ => "This computer has no code yet.",
    };

    [RelayCommand]
    private Task CreateCodeAsync() => TryAsync(async () =>
    {
        var answer = await Service.CallAsync<CodeAnswer>(Methods.CreateCode);
        ShownCode = answer?.Code ?? string.Empty;
        IsShowingCode = ShownCode.Length > 0;
        IsCodeNew = IsShowingCode;
    });

    [RelayCommand]
    private void StartEnteringCode()
    {
        TypedCode = string.Empty;
        IsEnteringCode = true;
    }

    [RelayCommand]
    private void CancelEnteringCode()
    {
        TypedCode = string.Empty;
        IsEnteringCode = false;
    }

    [RelayCommand]
    private async Task EnterCodeAsync()
    {
        var code = TypedCode;
        if (await TryAsync(() => Service.CallAsync(Methods.EnterCode, new CodeRequest(code))))
        {
            TypedCode = string.Empty;
            IsEnteringCode = false;
        }
    }

    [RelayCommand]
    private Task ShowCodeAsync() => TryAsync(async () =>
    {
        var answer = await Service.CallAsync<CodeAnswer>(Methods.ShowCode);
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
        HideCode();
        TypedCode = string.Empty;
        IsEnteringCode = false;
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
