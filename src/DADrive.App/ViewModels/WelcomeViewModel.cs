// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>The first screen: what DA Drive is, and signing in through the browser.</summary>
public sealed partial class WelcomeViewModel(IServiceClient service, Action<string> report) : ViewModelBase
{
    private string? _openedUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    public partial bool SignInInProgress { get; set; }

    /// <summary>The service is still starting (perhaps waiting for the keyring): a session stored may yet be resumed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    public partial bool Starting { get; set; }

    /// <summary>
    /// The keyring cannot be used, or has no key for what is kept here: there is no signing in until that is put
    /// right, and the service would refuse it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    public partial bool NeedsKeyring { get; set; }

    public bool CanSignIn => !SignInInProgress && !Starting && !NeedsKeyring;

    [ObservableProperty]
    public partial string? SignInUrl { get; set; }

    [ObservableProperty]
    public partial string? SignInError { get; set; }

    /// <summary>
    /// Something stopping the service from working properly (the keyring that could not be used, for one): said before
    /// signing in, not only after.
    /// </summary>
    [ObservableProperty]
    public partial string? Problem { get; set; }

    /// <summary>The desktop keyring could not be used, and may be tried again now.</summary>
    [ObservableProperty]
    public partial bool CanRetryKeyring { get; set; }

    /// <summary>
    /// The keyring has no key for what is kept on this computer: it can be tried again, or what was kept can be set
    /// aside. That is asked twice, as the code and folder keys kept here are not used again after it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStartAfresh))]
    public partial bool CanStartAfresh { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStartAfresh))]
    public partial bool IsConfirmingAfresh { get; set; }

    public bool ShowsStartAfresh => CanStartAfresh && !IsConfirmingAfresh;

    public static string AfreshQuestion =>
        "Start afresh on this computer? The sign-in, the DA Drive code and the keys of encrypted folders that DA Drive kept here are set aside and no longer used: "
        + "you sign in again, and your encrypted folders open again only once you paste your DA Drive code (or enter it from your recovery sheet). "
        + "If you do not have the code, find it first: on another computer that has it, or in your password manager. "
        + "What DA Drive recorded of your sync folders' content is set aside too, so Restore has nothing to go on for a file damaged before now. "
        + "Your files, here and on your Drive, and your list of sync folders stay as they are; and if the old key turns up in your keyring, what was set aside can still be opened with it.";

    [ObservableProperty]
    public partial bool ShowLink { get; set; }

    [ObservableProperty]
    public partial bool IsTestDrive { get; set; }

    public void Update(ServiceState state)
    {
        SignInInProgress = state.Account.SignInInProgress;
        Starting = state.Account.Starting;
        SignInUrl = state.Account.SignInUrl;
        SignInError = state.Account.SignInError;
        Problem = state.Problem;
        var idle = !state.Account.Starting && !state.Account.SignInInProgress && !state.Account.SignedIn;
        NeedsKeyring = state.Account.KeyringUnavailable || state.Account.StoredSecretsLocked;
        CanRetryKeyring = NeedsKeyring && idle;
        CanStartAfresh = state.Account.StoredSecretsLocked && idle;
        if (!CanStartAfresh)
        {
            IsConfirmingAfresh = false;
        }

        IsTestDrive = state.Account.BackendKind == "test";

        // The sign-in page opens in the browser by itself, once. Its address carries a key: it is not kept once the
        // sign-in is over.
        if (SignInUrl is { } url && url != _openedUrl)
        {
            _openedUrl = url;
            _ = BrowserPortal.TryOpenAsync(url);
        }
        else if (SignInUrl is null)
        {
            _openedUrl = null;
        }

        if (!SignInInProgress)
        {
            ShowLink = false;
        }
    }

    /// <summary>Signs in on Proton's page in the browser.</summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        try
        {
            await service.CallAsync(Methods.SignIn);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

    /// <summary>Has the service try the desktop keyring again: only when asked, as each try can put a question on the screen.</summary>
    [RelayCommand]
    private async Task RetryKeyringAsync()
    {
        try
        {
            await service.CallAsync(Methods.RetryKeyring);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

    [RelayCommand]
    private void AskStartAfresh() => IsConfirmingAfresh = CanStartAfresh;

    [RelayCommand]
    private void CancelStartAfresh() => IsConfirmingAfresh = false;

    /// <summary>Sets aside what the keyring has no key for, after the question: only reached through it.</summary>
    [RelayCommand]
    private async Task StartAfreshAsync()
    {
        if (!IsConfirmingAfresh)
        {
            return;
        }

        IsConfirmingAfresh = false;
        try
        {
            await service.CallAsync(Methods.StartAfresh);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        try
        {
            await service.CallAsync(Methods.CancelSignIn);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenAgain()
    {
        if (SignInUrl is { } url)
        {
            _ = BrowserPortal.TryOpenAsync(url);
        }
    }

    [RelayCommand]
    private void ToggleLink() => ShowLink = !ShowLink;
}
