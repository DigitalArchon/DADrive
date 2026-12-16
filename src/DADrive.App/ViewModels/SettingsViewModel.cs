// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed partial class SettingsViewModel(IServiceClient service, Action<string> report) : PageViewModel(service, report)
{
    private SettingsInfo? _saved;

    internal void AfterTrayMaintenance(Task earlier)
    {
        DocumentTypesSettled = NemoSettled = DolphinSettled = earlier;
    }

    public override string Title => "Settings";

    /// <summary>
    /// The Test Drive (<c>DADRIVE_BACKEND=test</c>, the stand-in Drive for trying the app out) changes nothing of the
    /// desktop: not the login entry, the file managers' extensions or the file types, which are one set for the user and
    /// would then lead to the Test Drive's service in place of the real one (public beta review of 7 December, second
    /// check). From the environment (<see cref="IsTestDrive"/>); a test sets it.
    /// </summary>
    internal bool LeavesDesktopAlone { get; set; } = IsTestDrive;

    /// <summary>Whether this app was started for the Test Drive.</summary>
    internal static bool IsTestDrive => Environment.GetEnvironmentVariable("DADRIVE_BACKEND") == "test";

    /// <summary>Where the autostart entry goes; another place in tests.</summary>
    internal static string AutostartEntry { get; set; } = Autostart.EntryPath(Environment.GetEnvironmentVariable);

    /// <summary>The user's data folder, where the app's icon that the autostart entry names is written; another in tests.</summary>
    internal static string DesktopDataHome { get; set; } = DocumentFileTypes.DataHome(Environment.GetEnvironmentVariable);

    private bool _settingAutostart;

    /// <summary>
    /// Whether DA Drive starts, in the tray, when the user logs in. The app's own setting, not the service's: it is
    /// applied at once, as an entry in the desktop's autostart folder.
    /// </summary>
    /// <remarks>
    /// Read with the other switches of this computer by <see cref="LoadDesktopSettingsAsync"/>, off the window's thread:
    /// it is a file in the user's home folder, which may be on a share that has stopped answering.
    /// </remarks>
    [ObservableProperty]
    public partial bool StartAtLogin { get; set; }

    partial void OnStartAtLoginChanged(bool value)
    {
        if (_settingAutostart || LeavesDesktopAlone)
        {
            return;
        }

        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        var dataHome = DesktopDataHome;
        var entry = AutostartEntry;
        var setting = Task.Run(() => Autostart.Set(entry, program, value, dataHome));
        SayIfNotDone(setting, "Starting at login");
        _ = setting.ContinueWith(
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

    private bool _settingDocumentTypes;

    /// <summary>What registers the two file types with the desktop; a test gives one that writes somewhere of its own.</summary>
    internal DocumentFileTypes DocumentTypes
    {
        get;
        set
        {
            field = value;
            _settingDocumentTypes = true;
            OpensDocuments = value.IsOn;
            _settingDocumentTypes = false;
        }
    } = new(DocumentFileTypes.DataHome(Environment.GetEnvironmentVariable));

    /// <summary>
    /// Whether a Proton Doc or Sheet's file in a sync folder opens in the browser when it is opened in the file
    /// manager. The app's own setting, applied at once: two small files in the user's data folder.
    /// </summary>
    [ObservableProperty]
    public partial bool OpensDocuments { get; set; }

    partial void OnOpensDocumentsChanged(bool value)
    {
        if (_settingDocumentTypes || LeavesDesktopAlone)
        {
            return;
        }

        var types = DocumentTypes;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        var asked = ++_documentTypesAsked;

        // One at a time, in the order asked for: two switches in quick succession write the same files.
        var setting = DocumentTypesSettled.ContinueWith(_ => types.Set(program, value), TaskScheduler.Default);
        SayIfNotDone(setting, "Opening Docs and Sheets in the browser");
        DocumentTypesSettled = setting.ContinueWith(
            done => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                // Not the last word any more: the change asked for after this one says how it ended.
                if (asked != _documentTypesAsked)
                {
                    return;
                }

                if (done.IsFaulted)
                {
                    // The switch shows what is there now, which a failure part-way may have left either way.
                    _settingDocumentTypes = true;
                    OpensDocuments = types.IsOn;
                    _settingDocumentTypes = false;
                    Report("That could not be changed: DA Drive could not write to your data folder (" + types.HandlerFile + ").");
                }
                else if (done.Result.Count > 0 && value)
                {
                    // Nothing else runs the tool for the user's own folder (not at login either), and without it the
                    // desktop does not know the two types: tried again at each start of the app, until it has run.
                    Report("Done, but your desktop has not taken it up yet: its tool for that (" + string.Join(", ", done.Result) + ") could not be run now. DA Drive runs it again each time it starts.");
                }
            }),
            TaskScheduler.Default);
    }

    private int _documentTypesAsked;

    /// <summary>
    /// At start: the login entry, if on, is made to start this program (see <see cref="Autostart.KeepCurrent"/>). Off
    /// the window's thread.
    /// </summary>
    public Task KeepAutostartCurrentAsync()
    {
        if (LeavesDesktopAlone)
        {
            return Task.CompletedTask;
        }

        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        var (entry, dataHome) = (AutostartEntry, DesktopDataHome);

        return Task.Run(() => Autostart.KeepCurrent(entry, program, dataHome));
    }

    /// <summary>The last change of <see cref="OpensDocuments"/> under way: a test waits for it.</summary>
    internal Task DocumentTypesSettled { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// At start: if the file types are on and the entry runs another program than this one (the AppImage was moved or
    /// replaced under another name), it is written again. Off the window's thread, and nothing is said if it fails:
    /// the switch in Settings does the same on the user's word.
    /// </summary>
    public Task KeepDocumentTypesCurrentAsync()
    {
        if (LeavesDesktopAlone)
        {
            return Task.CompletedTask;
        }

        var target = DocumentTypes;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);

        // In the same queue as the switch's own changes: one the user makes meanwhile is never undone by this.
        DocumentTypesSettled = DocumentTypesSettled.ContinueWith(
            _ =>
            {
                target.KeepCurrent(program);
            },
            TaskScheduler.Default);

        return DocumentTypesSettled;
    }

    private bool _settingNemo;

    /// <summary>What writes Nemo's extension; a test gives one that writes somewhere of its own.</summary>
    internal NemoExtension Nemo
    {
        get;
        set
        {
            field = value;
            _settingNemo = true;
            NemoMarks = value.IsOn;
            _settingNemo = false;
        }
    } = new(DocumentFileTypes.DataHome(Environment.GetEnvironmentVariable));

    /// <summary>Whether Nemo can run DA Drive's extension here (its Python support is installed): the switch shows only then.</summary>
    [ObservableProperty]
    public partial bool NemoAvailable { get; set; }

    /// <summary>Marks and a DA Drive menu in Nemo. The app's own setting, applied at once: files in the user's data folder.</summary>
    [ObservableProperty]
    public partial bool NemoMarks { get; set; }

    partial void OnNemoMarksChanged(bool value)
    {
        if (_settingNemo || LeavesDesktopAlone)
        {
            return;
        }

        var nemo = Nemo;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        var asked = ++_nemoAsked;

        // One at a time, in the order asked for: two switches in quick succession write the same files.
        var setting = NemoSettled.ContinueWith(_ => nemo.Set(program, value), TaskScheduler.Default);
        SayIfNotDone(setting, "Nemo's marks and menu");
        NemoSettled = setting.ContinueWith(
            done => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (asked != _nemoAsked || !done.IsFaulted)
                {
                    return;
                }

                _settingNemo = true;
                NemoMarks = nemo.IsOn;
                _settingNemo = false;
                Report("That could not be changed: DA Drive could not write to your data folder (" + nemo.ExtensionFile + ").");
            }),
            TaskScheduler.Default);
    }

    private int _nemoAsked;

    /// <summary>The last change of <see cref="NemoMarks"/> under way: a test waits for it.</summary>
    internal Task NemoSettled { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// At start: if Nemo's extension is on and runs another program than this one (the AppImage was moved or replaced
    /// under another name), or is of another version of DA Drive, it is written again. Off the window's thread, and
    /// nothing is said if it fails: the switch in Settings does the same on the user's word.
    /// </summary>
    public Task KeepNemoCurrentAsync()
    {
        if (LeavesDesktopAlone)
        {
            return Task.CompletedTask;
        }

        var target = Nemo;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);

        // In the same queue as the switch's own changes: one the user makes meanwhile is never undone by this.
        NemoSettled = NemoSettled.ContinueWith(
            _ =>
            {
                target.KeepCurrent(program);
            },
            TaskScheduler.Default);

        return NemoSettled;
    }

    private bool _settingFiles;

    /// <summary>What writes the extension for Files (GNOME); a test gives one that writes somewhere of its own.</summary>
    internal NemoExtension Files
    {
        get;
        set
        {
            field = value;
            _settingFiles = true;
            FilesMarks = value.IsOn;
            _settingFiles = false;
        }
    } = new(DocumentFileTypes.DataHome(Environment.GetEnvironmentVariable), files: true);

    /// <summary>Whether Files is installed here: the switch shows only then.</summary>
    [ObservableProperty]
    public partial bool FilesAvailable { get; set; }

    /// <summary>Whether Files can run the extension (its Python support is installed); if not, the switch says which package to install.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilesNeedsPackage))]
    public partial bool FilesCanRun { get; set; }

    /// <summary>Files is here, without its Python support: said, with the package to install.</summary>
    public bool FilesNeedsPackage => FilesAvailable && !FilesCanRun;

    public string FilesPackageHint => NemoExtension.FilesPackageHint;

    /// <summary>Marks and a DA Drive menu in Files. The app's own setting, applied at once: files in the user's data folder.</summary>
    [ObservableProperty]
    public partial bool FilesMarks { get; set; }

    partial void OnFilesMarksChanged(bool value)
    {
        if (_settingFiles || LeavesDesktopAlone)
        {
            return;
        }

        var extension = Files;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        var asked = ++_filesAsked;

        // In Nemo's queue: the two write the same emblems.
        var setting = NemoSettled.ContinueWith(_ => extension.Set(program, value), TaskScheduler.Default);
        SayIfNotDone(setting, "the marks and menu in Files");
        NemoSettled = setting.ContinueWith(
            done => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (asked != _filesAsked || !done.IsFaulted)
                {
                    return;
                }

                _settingFiles = true;
                FilesMarks = extension.IsOn;
                _settingFiles = false;
                Report("That could not be changed: DA Drive could not write to your data folder (" + extension.ExtensionFile + ").");
            }),
            TaskScheduler.Default);
    }

    private int _filesAsked;

    /// <summary>At start, as <see cref="KeepNemoCurrentAsync"/> does for Nemo, for the extension of Files.</summary>
    public Task KeepFilesCurrentAsync()
    {
        if (LeavesDesktopAlone)
        {
            return Task.CompletedTask;
        }

        var target = Files;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        NemoSettled = NemoSettled.ContinueWith(
            _ =>
            {
                target.KeepCurrent(program);
            },
            TaskScheduler.Default);

        return NemoSettled;
    }

    private bool _settingDolphin;

    /// <summary>What writes Dolphin's menu and marks; a test gives one that writes somewhere of its own.</summary>
    internal DolphinExtension Dolphin
    {
        get;
        set
        {
            field = value;
            _settingDolphin = true;
            DolphinOn = value.IsOn;
            _settingDolphin = false;
            DolphinNote = NoteOf(value, value.IsOn);
        }
    } = DolphinExtension.ForThisUser(Environment.GetEnvironmentVariable);

    /// <summary>Whether Dolphin is here: the switch shows only then.</summary>
    [ObservableProperty]
    public partial bool DolphinAvailable { get; set; }

    /// <summary>Marks and a DA Drive menu in Dolphin. The app's own setting, applied at once: files in the user's own folders.</summary>
    [ObservableProperty]
    public partial bool DolphinOn { get; set; }

    /// <summary>What the switch does here, beyond its description: the menu only, or when the marks show.</summary>
    [ObservableProperty]
    public partial string? DolphinNote { get; set; }

    /// <summary>The note for the switch, from the system's libraries: off the window's thread, but where a test sets it.</summary>
    private static string? NoteOf(DolphinExtension dolphin, bool on)
    {
        if (!dolphin.MarksAvailable)
        {
            return dolphin.SystemQt() is { } qt && qt < DolphinExtension.PluginQt
                ? $"Here, only the menu: the marks need Qt {DolphinExtension.PluginQt} or later, and this system has Qt {qt}."
                : "Here, only the menu: the marks need KDE Plasma 6, and a build of DA Drive that has them.";
        }

        return !on || dolphin.SessionHasPlugins() ? null
            : dolphin.IsPlasmaSession ? "The marks show in Dolphin from your next login."
            : "The marks show in Dolphin in a Plasma session, from your next login to one: here, only the menu.";
    }

    partial void OnDolphinOnChanged(bool value)
    {
        if (_settingDolphin || LeavesDesktopAlone)
        {
            return;
        }

        var dolphin = Dolphin;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        var asked = ++_dolphinAsked;

        // One at a time, in the order asked for: two switches in quick succession write the same files.
        var setting = DolphinSettled.ContinueWith(_ => dolphin.Set(program, value), TaskScheduler.Default);
        SayIfNotDone(setting, "Dolphin's marks and menu");
        DolphinSettled = setting.ContinueWith(
            done =>
            {
                // The note looks at the system's libraries: worked out here, off the window's thread.
                var on = dolphin.IsOn;
                var note = NoteOf(dolphin, on);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (asked != _dolphinAsked)
                    {
                        return;
                    }

                    if (done.IsFaulted)
                    {
                        _settingDolphin = true;
                        DolphinOn = on;
                        _settingDolphin = false;
                        Report("That could not be changed: DA Drive could not write to your own folders (" + dolphin.MenuFile + ").");
                    }

                    DolphinNote = note;
                });
            },
            TaskScheduler.Default);
    }

    private int _dolphinAsked;

    /// <summary>The last change of <see cref="DolphinOn"/> under way: a test waits for it.</summary>
    internal Task DolphinSettled { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// At start, as <see cref="KeepNemoCurrentAsync"/> does for Nemo: what is written is written again if it runs another
    /// program, or is another build's plugin.
    /// </summary>
    public Task KeepDolphinCurrentAsync()
    {
        if (LeavesDesktopAlone)
        {
            return Task.CompletedTask;
        }

        var dolphin = Dolphin;
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);

        // In the same queue as the switch's own changes: one the user makes meanwhile is never undone by this.
        DolphinSettled = DolphinSettled.ContinueWith(
            _ =>
            {
                dolphin.KeepCurrent(program);

                // The note looks at the system's libraries: worked out here, off the window's thread.
                var note = NoteOf(dolphin, dolphin.IsOn);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => DolphinNote = note);
            },
            TaskScheduler.Default);

        return DolphinSettled;
    }

    /// <summary>
    /// How long the user's own folders are given to answer, for the switches of this computer: one on a share that has
    /// stopped answering is not waited on by the window. Shorter in tests.
    /// </summary>
    internal TimeSpan DiskLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether the switches of this computer show what is there: until then (or when the home folder did not answer)
    /// they cannot be changed, as a change made then would be undone by what is read.
    /// </summary>
    [ObservableProperty]
    public partial bool DesktopSettingsKnown { get; private set; }

    /// <summary>What the switches of this computer say with the Test Drive, which changes none of them.</summary>
    internal const string TestDriveDesktopNote = "With the Test Drive, DA Drive changes nothing of your desktop: these are left as they are. Turn them on with DA Drive signed in to your Proton account.";

    /// <summary>Why the switches of this computer cannot be shown, when they cannot.</summary>
    [ObservableProperty]
    public partial string? DesktopSettingsNote { get; private set; }

    /// <summary>What <see cref="LoadDesktopSettingsAsync"/> reads; a test gives one that does not answer.</summary>
    internal Func<DesktopSettingsFound>? ReadDesktopSettings { get; set; }

    /// <summary>What was found of the switches of this computer.</summary>
    internal sealed record DesktopSettingsFound(bool StartAtLogin, bool OpensDocuments, bool NemoAvailable, bool NemoOn, bool DolphinAvailable, bool DolphinOn, bool FilesThere = false, bool FilesCanRun = false, bool FilesOn = false);

    private Task? _desktopLoad;

    /// <summary>
    /// Reads what the switches of this computer are to show: whether Nemo and Dolphin are here, and which of DA Drive's
    /// files are in the user's folders. They were read on the window's thread as the page was made: a home folder on a
    /// share that had stopped answering kept the window from coming up. Read on a thread of their own now, within
    /// <see cref="DiskLimit"/>; one that does not answer is said, and read again when the page is next shown.
    /// </summary>
    public Task LoadDesktopSettingsAsync()
    {
        if (_desktopLoad is { IsCompleted: false } running)
        {
            return running;
        }

        return _desktopLoad = LoadAsync();

        async Task LoadAsync()
        {
            if (LeavesDesktopAlone)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => DesktopSettingsNote = TestDriveDesktopNote);

                return;
            }

            // The objects as they are now: one a test puts in place meanwhile is not overwritten by what was read of these.
            var types = DocumentTypes;
            var nemo = Nemo;
            var dolphin = Dolphin;
            var files = Files;
            var entry = AutostartEntry;
            var read = ReadDesktopSettings ?? (() => new DesktopSettingsFound(
                Autostart.IsOn(entry), types.IsOn, NemoExtension.IsAvailable(), nemo.IsOn, DolphinExtension.IsAvailable(), dolphin.IsOn,
                NemoExtension.FilesIsThere(), NemoExtension.FilesCanRun(), files.IsOn));

            DesktopSettingsFound found;
            try
            {
                found = await Task.Run(read).WaitAsync(DiskLimit).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                var note = ex is TimeoutException
                    ? $"Your home folder has not answered for {DiskLimit.TotalSeconds:N0} seconds, so these cannot be shown or changed now. They are read again when you open Settings again."
                    : "These cannot be shown: your home folder could not be read.";
                Avalonia.Threading.Dispatcher.UIThread.Post(() => DesktopSettingsNote = note);

                return;
            }

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _settingAutostart = true;
                StartAtLogin = found.StartAtLogin;
                _settingAutostart = false;
                if (ReferenceEquals(DocumentTypes, types))
                {
                    _settingDocumentTypes = true;
                    OpensDocuments = found.OpensDocuments;
                    _settingDocumentTypes = false;
                }

                if (ReferenceEquals(Nemo, nemo))
                {
                    NemoAvailable = found.NemoAvailable;
                    _settingNemo = true;
                    NemoMarks = found.NemoOn;
                    _settingNemo = false;
                }

                if (ReferenceEquals(Files, files))
                {
                    FilesAvailable = found.FilesThere;
                    FilesCanRun = found.FilesCanRun;
                    _settingFiles = true;
                    FilesMarks = found.FilesOn;
                    _settingFiles = false;
                }

                if (ReferenceEquals(Dolphin, dolphin))
                {
                    DolphinAvailable = found.DolphinAvailable;
                    _settingDolphin = true;
                    DolphinOn = found.DolphinOn;
                    _settingDolphin = false;
                }

                DesktopSettingsNote = null;
                DesktopSettingsKnown = true;
            });
        }
    }

    /// <summary>Shown: what could not be read before is read again.</summary>
    public override Task ShownAsync() => DesktopSettingsKnown ? Task.CompletedTask : LoadDesktopSettingsAsync();

    /// <summary>
    /// Says when a switch's change has not finished within <see cref="DiskLimit"/>: written into the user's own folders,
    /// it waited without end on a home folder that had stopped answering, and the switch showed its new value with
    /// nothing said. The change goes on when the folder answers; later changes of the same switch queue behind it.
    /// </summary>
    private void SayIfNotDone(Task work, string what)
    {
        var limit = DiskLimit;
        _ = Task.Run(async () =>
        {
            if (await Task.WhenAny(work, Task.Delay(limit)).ConfigureAwait(false) != work)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Report(
                    $"{what} has not been changed yet: your home folder has not answered for {limit.TotalSeconds:N0} seconds. It is done when the folder answers again."));
            }
        });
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
    public partial decimal CacheGiB { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal UploadKiB { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal DownloadKiB { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool SealedCache { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial decimal DamageCheckDays { get; set; } = 30;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool FasterDamageCheck { get; set; }

    /// <summary>Whether the app says on the desktop when something is shared with the user.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool InvitationNotices { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool CheckEditorRoles { get; set; }

    [ObservableProperty]
    public partial bool ConfirmingDamageWipe { get; set; }

    [RelayCommand]
    private void AskDamageWipe() => ConfirmingDamageWipe = true;

    [RelayCommand]
    private void CancelDamageWipe() => ConfirmingDamageWipe = false;

    [RelayCommand]
    private async Task WipeDamageAsync()
    {
        if (await TryAsync(() => Service.CallAsync(Methods.WipeDamageRecords, null, TimeSpan.FromMinutes(2))))
        {
            ConfirmingDamageWipe = false;
            Report("The damage check will start a fresh record on this computer.");
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    public partial bool DetailedLog { get; set; }

    /// <summary>Where the detailed log is written while it is on, as the service says.</summary>
    [ObservableProperty]
    public partial string? DetailedLogPath { get; set; }

    [ObservableProperty]
    public partial bool IsConfirmingWipe { get; set; }

    /// <summary>
    /// Whether a setting differs from what the service has. The programs remembered are not edited here, only forgotten
    /// (each at once): they never count (once one was remembered, the page was changed for good, and followed the
    /// service no more).
    /// </summary>
    public bool IsChanged => _saved is not null && Current() != _saved with { AllowedPrograms = null, BlockedPrograms = null };

    /// <summary>The programs DA Drive remembers an answer for, of folders with files on demand: allowed first.</summary>
    public System.Collections.ObjectModel.ObservableCollection<RememberedProgram> RememberedPrograms { get; } = [];

    public bool HasRememberedPrograms => RememberedPrograms.Count > 0;

    [RelayCommand]
    private Task ForgetProgramAsync(RememberedProgram program) =>
        TryAsync(() => Service.CallAsync(Methods.ForgetProgram, new ForgetProgramRequest(program.Entry)));

    public override void Update(ServiceState state)
    {
        var wasChanged = IsChanged;
        var previous = _saved;
        _saved = state.Settings;
        DetailedLogPath = state.Settings.DetailedLogPath;
        ListSync.Update(
            RememberedPrograms,
            [.. (state.Settings.AllowedPrograms ?? []).Select(p => new RememberedProgram(p, true)), .. (state.Settings.BlockedPrograms ?? []).Select(p => new RememberedProgram(p, false))],
            r => r,
            r => r);
        OnPropertyChanged(nameof(HasRememberedPrograms));

        // What the user is still editing is left alone; only what they have not touched follows the service.
        if (!wasChanged || previous is null)
        {
            JournalEnabled = state.Settings.JournalEnabled;
            JournalRetentionDays = state.Settings.JournalRetentionDays;
            Threshold = state.Settings.MassRemovalThreshold;
            WindowMinutes = state.Settings.MassRemovalWindowMinutes;
            DetailedLog = state.Settings.DetailedLog;
            CacheGiB = state.Settings.CacheGiB;
            SealedCache = state.Settings.SealedCache;
            UploadKiB = state.Settings.UploadKiB;
            DownloadKiB = state.Settings.DownloadKiB;
            DamageCheckDays = state.Settings.DamageCheckDays;
            FasterDamageCheck = state.Settings.FasterDamageCheck;
            CheckEditorRoles = state.Settings.CheckEditorRoles;
            InvitationNotices = state.Settings.InvitationNotices;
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
            CacheGiB = saved.CacheGiB;
            SealedCache = saved.SealedCache;
            UploadKiB = saved.UploadKiB;
            DownloadKiB = saved.DownloadKiB;
            DamageCheckDays = saved.DamageCheckDays;
            FasterDamageCheck = saved.FasterDamageCheck;
            CheckEditorRoles = saved.CheckEditorRoles;
            InvitationNotices = saved.InvitationNotices;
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
            Report("The Drive history kept on this computer has been deleted.");
        }
    }

    private SettingsInfo Current() => new(
        JournalEnabled,
        (int)JournalRetentionDays,
        (int)Threshold,
        (int)WindowMinutes,
        DetailedLog,
        _saved?.DetailedLogPath,
        (int)DamageCheckDays,
        FasterDamageCheck,
        CheckEditorRoles,
        InvitationNotices,
        CacheGiB: (int)CacheGiB, SealedCache: SealedCache, UploadKiB: (int)UploadKiB, DownloadKiB: (int)DownloadKiB);
}

/// <summary>A program DA Drive remembers an answer for: by its program file, or (as answers were once kept) by its name.</summary>
public sealed record RememberedProgram(string Entry, bool Allowed)
{
    public string Name => Entry.StartsWith('/') ? Path.GetFileName(Entry) : Entry;

    public string Detail => (Allowed ? "Allowed" : "Blocked") + (Entry.StartsWith('/') ? $": {Entry}" : ", by its name alone: any program of that name");
}
