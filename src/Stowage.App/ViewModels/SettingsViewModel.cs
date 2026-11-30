// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stowage.App.Services;
using Stowage.Ipc;

namespace Stowage.App.ViewModels;

public sealed partial class SettingsViewModel(IServiceClient service, Action<string> report) : PageViewModel(service, report)
{
    private SettingsInfo? _saved;

    public override string Title => "Settings";

    public override string Icon => "SettingsIcon";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool JournalEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal JournalRetentionDays { get; set; } = 90;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal Threshold { get; set; } = 100;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal WindowMinutes { get; set; } = 10;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal QuietMinutes { get; set; } = 5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool DetailedLog { get; set; }

    /// <summary>Where the detailed log is written while it is on, as the service says.</summary>
    [ObservableProperty]
    public partial string? DetailedLogPath { get; set; }

    [ObservableProperty]
    public partial bool IsConfirmingWipe { get; set; }

    public bool IsChanged => _saved is not null && Current() != _saved;

    public override void Update(ServiceState state)
    {
        var wasChanged = IsChanged;
        var previous = _saved;
        _saved = state.Settings;
        DetailedLogPath = state.Settings.DetailedLogPath;

        // What the user is still editing is left alone; only what they have not touched follows the service.
        if (!wasChanged || previous is null)
        {
            JournalEnabled = state.Settings.JournalEnabled;
            JournalRetentionDays = state.Settings.JournalRetentionDays;
            Threshold = state.Settings.MassRemovalThreshold;
            WindowMinutes = state.Settings.MassRemovalWindowMinutes;
            QuietMinutes = state.Settings.MassRemovalQuietMinutes;
            DetailedLog = state.Settings.DetailedLog;
        }

        OnPropertyChanged(nameof(IsChanged));
    }

    [RelayCommand]
    private Task SaveAsync() => TryAsync(() => Service.CallAsync(Methods.UpdateSettings, Current()));

    [RelayCommand]
    private void Revert()
    {
        if (_saved is { } saved)
        {
            JournalEnabled = saved.JournalEnabled;
            JournalRetentionDays = saved.JournalRetentionDays;
            Threshold = saved.MassRemovalThreshold;
            WindowMinutes = saved.MassRemovalWindowMinutes;
            QuietMinutes = saved.MassRemovalQuietMinutes;
            DetailedLog = saved.DetailedLog;
        }
    }

    [RelayCommand]
    private void AskToWipe() => IsConfirmingWipe = true;

    [RelayCommand]
    private void CancelWipe() => IsConfirmingWipe = false;

    [RelayCommand]
    private async Task WipeAsync()
    {
        if (await TryAsync(() => Service.CallAsync(Methods.WipeJournal)))
        {
            IsConfirmingWipe = false;
            Report("The change journal's history has been deleted.");
        }
    }

    private SettingsInfo Current() => new(
        JournalEnabled,
        (int)JournalRetentionDays,
        (int)Threshold,
        (int)WindowMinutes,
        (int)QuietMinutes,
        DetailedLog,
        _saved?.DetailedLogPath);
}
