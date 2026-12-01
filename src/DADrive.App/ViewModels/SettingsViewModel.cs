// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed partial class SettingsViewModel(IServiceClient service, Action<string> report) : PageViewModel(service, report)
{
    private SettingsInfo? _saved;

    public override string Title => "Settings";

    /// <summary>Where the autostart entry goes; another place in tests.</summary>
    internal static string AutostartEntry { get; set; } = Autostart.EntryPath(Environment.GetEnvironmentVariable);

    private bool _settingAutostart;

    /// <summary>
    /// Whether DA Drive starts, in the tray, when the user logs in. The app's own setting, not the service's: it is
    /// applied at once, as an entry in the desktop's autostart folder.
    /// </summary>
    [ObservableProperty]
    public partial bool StartAtLogin { get; set; } = Autostart.IsOn(AutostartEntry);

    partial void OnStartAtLoginChanged(bool value)
    {
        if (_settingAutostart)
        {
            return;
        }

        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        _ = Task.Run(() => Autostart.Set(AutostartEntry, program, value)).ContinueWith(
            done =>
            {
                if (done.IsFaulted)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        _settingAutostart = true;
                        StartAtLogin = !value;
                        _settingAutostart = false;
                        Report("Starting at login could not be changed: the autostart folder could not be written.");
                    });
                }
            },
            TaskScheduler.Default);
    }

    public override string Icon => "SettingsIcon";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool JournalEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal JournalRetentionDays { get; set; } = 90;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    [NotifyPropertyChangedFor(nameof(ThresholdWarning))]
    public partial decimal Threshold { get; set; } = 100;

    /// <summary>At or above this, the brake is off in practice: no ordinary mistake removes that many files at once.</summary>
    public const int ThresholdOffInPractice = 10_000;

    public string? ThresholdWarning => Threshold >= ThresholdOffInPractice
        ? $"At {Threshold:N0} files, this protection is off in practice: a mistake or a program that removes many files goes through without being asked about."
        : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal WindowMinutes { get; set; } = 10;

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
        DetailedLog,
        _saved?.DetailedLogPath);
}
