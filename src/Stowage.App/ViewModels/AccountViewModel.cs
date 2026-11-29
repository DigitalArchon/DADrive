// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stowage.App.Services;
using Stowage.Ipc;

namespace Stowage.App.ViewModels;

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

    public override void Update(ServiceState state)
    {
        Name = state.Account.Name ?? string.Empty;
        IsTestDrive = state.Account.BackendKind == "test";
        if (state.Account is { UsedBytes: { } used, TotalBytes: { } total } && total > 0)
        {
            StoragePercent = Math.Clamp(100.0 * used / total, 0, 100);
            StorageText = $"{Desktop.Bytes(used)} of {Desktop.Bytes(total)} used";
        }
    }

    [RelayCommand]
    private void AskToSignOut() => IsConfirmingSignOut = true;

    [RelayCommand]
    private void CancelSignOut() => IsConfirmingSignOut = false;

    [RelayCommand]
    private async Task SignOutAsync()
    {
        if (await TryAsync(() => Service.CallAsync(Methods.SignOut, timeout: TimeSpan.FromSeconds(60))))
        {
            IsConfirmingSignOut = false;
        }
    }
}

public sealed class AboutViewModel(IServiceClient service, Action<string> report) : PageViewModel(service, report)
{
    public override string Title => "About";

    public override string Icon => "InfoIcon";

    public string Version { get; } = typeof(AboutViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}
