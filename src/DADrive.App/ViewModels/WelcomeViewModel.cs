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

    public bool CanSignIn => !SignInInProgress && !Starting;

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
        CanRetryKeyring = state.Account.KeyringUnavailable && !state.Account.Starting && !state.Account.SignInInProgress && !state.Account.SignedIn;
        IsTestDrive = state.Account.BackendKind == "test";

        // The sign-in page opens in the browser by itself, once. Its address carries a key: it is not kept once the
        // sign-in is over.
        if (SignInUrl is { } url && url != _openedUrl)
        {
            _openedUrl = url;
            Desktop.OpenPrivately(url);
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
            Desktop.OpenPrivately(url);
        }
    }

    [RelayCommand]
    private void ToggleLink() => ShowLink = !ShowLink;
}
