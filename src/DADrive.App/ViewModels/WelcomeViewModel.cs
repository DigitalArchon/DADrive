// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>
/// The first screen: what DA Drive is, and signing in, with the password typed here (proved to Proton without being
/// sent) or, as the other way, on Proton's page in the browser.
/// </summary>
public sealed partial class WelcomeViewModel(IServiceClient service, Action<string> report) : ViewModelBase
{
    private string? _openedUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn), nameof(IsWorking), nameof(IsWaitingForBrowser))]
    public partial bool SignInInProgress { get; set; }

    /// <summary>The account's email or user name, as typed.</summary>
    [ObservableProperty]
    public partial string Username { get; set; } = string.Empty;

    /// <summary>The password, as typed; emptied as soon as it has been handed to the sync service.</summary>
    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    /// <summary>The answer to what the sign-in asks (a code, the second password); emptied once handed over.</summary>
    [ObservableProperty]
    public partial string Answer { get; set; } = string.Empty;

    /// <summary>What the sign-in waits for the user to type; null if nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAsking), nameof(AsksForCode), nameof(AsksForMailboxPassword), nameof(IsWorking))]
    public partial SignInQuestion? SignInAsks { get; set; }

    /// <summary>The user chose to sign in with the browser this time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsWaitingForBrowser))]
    public partial bool BrowserChosen { get; set; }

    public bool IsAsking => SignInAsks is not null;

    public bool AsksForCode => SignInAsks == SignInQuestion.Code;

    public bool AsksForMailboxPassword => SignInAsks == SignInQuestion.MailboxPassword;

    /// <summary>A sign-in with the password is with Proton: nothing to type until it answers.</summary>
    public bool IsWorking => SignInInProgress && SignInAsks is null && SignInUrl is null && !BrowserChosen;

    public bool IsWaitingForBrowser => SignInInProgress && (SignInUrl is not null || BrowserChosen);

    /// <summary>The service is still starting (perhaps waiting for the keyring): a session stored may yet be resumed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    public partial bool Starting { get; set; }

    public bool CanSignIn => !SignInInProgress && !Starting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsWaitingForBrowser))]
    public partial string? SignInUrl { get; set; }

    [ObservableProperty]
    public partial string? SignInError { get; set; }

    [ObservableProperty]
    public partial bool ShowLink { get; set; }

    [ObservableProperty]
    public partial bool IsTestDrive { get; set; }

    public void Update(ServiceState state)
    {
        SignInInProgress = state.Account.SignInInProgress;
        Starting = state.Account.Starting;
        SignInAsks = state.Account.SignInAsks;
        if (!SignInInProgress)
        {
            BrowserChosen = false;
        }
        SignInUrl = state.Account.SignInUrl;
        SignInError = state.Account.SignInError;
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

    /// <summary>Signs in with the password typed here. It is handed to the sync service only, and emptied here at once.</summary>
    [RelayCommand]
    private async Task SignInWithPasswordAsync()
    {
        var password = Password;
        Password = string.Empty;
        try
        {
            await service.CallAsync(Methods.SignInWithPassword, new PasswordSignInRequest(Username.Trim(), password));
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

    /// <summary>Gives the sign-in what it asked for (a code, the second password), emptied here at once.</summary>
    [RelayCommand]
    private async Task ContinueAsync()
    {
        var answer = Answer;
        Answer = string.Empty;
        try
        {
            await service.CallAsync(Methods.ContinueSignIn, new SignInAnswerRequest(answer));
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

    /// <summary>Signs in on Proton's page in the browser instead.</summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        BrowserChosen = true;
        try
        {
            await service.CallAsync(Methods.SignIn);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            BrowserChosen = false;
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
