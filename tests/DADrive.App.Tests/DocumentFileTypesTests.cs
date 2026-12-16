// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>Registering Proton Docs and Sheets with the desktop, from Settings: two files in the user's data folder.</summary>
public sealed class DocumentFileTypesTests : IDisposable
{
    private readonly string _dataHome = Path.Combine(Path.GetTempPath(), "dad-types-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<(string Tool, string Folder)> _refreshed = [];

    public void Dispose()
    {
        if (Directory.Exists(_dataHome))
        {
            Directory.Delete(_dataHome, recursive: true);
        }
    }

    [Fact]
    public void Turned_on_it_writes_the_types_and_a_hidden_entry_that_runs_this_program_and_off_removes_both()
    {
        var types = new DocumentFileTypes(_dataHome, Refresh(works: true));
        Assert.False(types.IsOn);

        const string program = "/home/jamie/Apps/DA Drive $1 50%.AppImage";
        Assert.Empty(types.Set(program, on: true));
        Assert.True(types.IsOn);

        // The two types by their endings, as the desktop's database takes them.
        var xml = System.Xml.Linq.XDocument.Load(types.TypesFile);
        System.Xml.Linq.XNamespace ns = "http://www.freedesktop.org/standards/shared-mime-info";
        Assert.Equal(
            [("application/vnd.proton.doc", "*.protondoc"), ("application/vnd.proton.sheet", "*.protonsheet")],
            xml.Root!.Elements(ns + "mime-type").Select(type => (type.Attribute("type")!.Value, type.Element(ns + "glob")!.Attribute("pattern")!.Value)));

        // The entry: in no menu, for the two types, and running "open" with the file. A path with a space, a dollar
        // and a percent sign is written so that the desktop reads back the same path.
        var entry = File.ReadAllLines(types.HandlerFile);
        Assert.Contains("NoDisplay=true", entry);
        Assert.Contains("MimeType=application/vnd.proton.doc;application/vnd.proton.sheet;", entry);
        Assert.Contains("Exec=\"/home/jamie/Apps/DA Drive \\\\$1 50%%.AppImage\" open %f", entry);
        Assert.True(types.PointsAt(program));
        Assert.False(types.PointsAt("/home/jamie/Downloads/DADrive.AppImage"));

        // The desktop is asked to read both folders again, each with its own tool.
        Assert.Equal([("update-mime-database", Path.Combine(_dataHome, "mime")), ("update-desktop-database", Path.Combine(_dataHome, "applications"))], _refreshed);

        // With the app's icon, as a file in DA Drive's data folder; an entry whose icon has gone is written again.
        Assert.Contains("Icon=" + AppIcon.File(_dataHome), entry);
        Assert.True(AppIcon.IsThere(_dataHome));
        File.Delete(AppIcon.File(_dataHome));
        Assert.False(types.PointsAt(program));
        types.Set(program, on: true);
        Assert.True(types.PointsAt(program));

        // Off: both files are gone, and the desktop reads again.
        _refreshed.Clear();
        Assert.Empty(types.Set(program, on: false));
        Assert.False(types.IsOn);
        Assert.False(File.Exists(types.TypesFile) || File.Exists(types.HandlerFile));
        Assert.Equal(2, _refreshed.Count);
    }

    [Fact]
    public void A_desktop_without_its_tools_is_said_and_the_files_are_written_all_the_same()
    {
        var types = new DocumentFileTypes(_dataHome, Refresh(works: false));

        Assert.Equal(["update-mime-database", "update-desktop-database"], types.Set("/opt/dadrive", on: true));
        Assert.True(types.IsOn);
    }

    /// <summary>
    /// The app said "your desktop takes it up when you next log in" where its tools could not be run; nothing runs them
    /// for the user's own folder at login, and without the type database made anew GNOME's and Cinnamon's file managers
    /// never know the two types. They are run again where what was written is newer than what they made.
    /// </summary>
    [Fact]
    public void Tools_that_could_not_be_run_are_run_again_until_they_have_been()
    {
        var works = false;
        var types = new DocumentFileTypes(_dataHome, (tool, folder) =>
        {
            _refreshed.Add((tool, folder));
            if (works)
            {
                // What the real tools make, after what they read.
                File.WriteAllText(Path.Combine(folder, tool == "update-mime-database" ? "mime.cache" : "mimeinfo.cache"), "made");
            }

            return works;
        });
        Assert.Equal(2, types.Set("/opt/dadrive", on: true).Count);

        _refreshed.Clear();
        Assert.Equal(["update-mime-database", "update-desktop-database"], types.RefreshIfStale());
        Assert.Equal(2, _refreshed.Count);

        works = true;
        Assert.Empty(types.RefreshIfStale());

        // Once they have run, not again; nor where it is off.
        _refreshed.Clear();
        Assert.Empty(types.RefreshIfStale());
        Assert.Empty(_refreshed);
        works = false;
        types.Set("/opt/dadrive", on: false);
        _refreshed.Clear();
        Assert.Empty(types.RefreshIfStale());
        Assert.Empty(_refreshed);
    }

    /// <summary>
    /// Settings read the user's folders as the window was made (whether Nemo and Dolphin are here, and which of DA
    /// Drive's files are there), on the window's thread: a home folder on a share that had stopped answering kept the
    /// window from coming up. They are read on a thread of their own, within a limit, and a folder that does not answer
    /// is said, with the switches left unchangeable until they are known.
    /// </summary>
    [Fact]
    public Task Settings_reads_the_users_folders_off_the_windows_thread_and_says_when_they_do_not_answer() => Headless.RunAsync(async () =>
    {
        string? said = null;
        var settings = new ViewModels.SettingsViewModel(new FakeService { State = FakeService.Busy() }, message => said = message) { DiskLimit = TimeSpan.FromMilliseconds(200) };
        var readingOnUiThread = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.ReadDesktopSettings = () =>
        {
            readingOnUiThread.TrySetResult(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
            if (!answer.Task.Wait(TimeSpan.FromSeconds(45)))
            {
                throw new InvalidOperationException("The test did not release the folder read.");
            }

            return new(StartAtLogin: true, OpensDocuments: true, NemoAvailable: true, NemoOn: false, DolphinAvailable: false, DolphinOn: false);
        };

        try
        {
            var loading = settings.LoadDesktopSettingsAsync();
            Assert.False(await readingOnUiThread.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            var reading = System.Diagnostics.Stopwatch.StartNew();
            await loading.WaitAsync(TimeSpan.FromSeconds(20));

            // Given up at the page's own limit (200 ms here), not at the 10 s a real page waits: the limit is honoured.
            Assert.True(reading.Elapsed < TimeSpan.FromSeconds(5), $"gave up after {reading.Elapsed}");
            Headless.Settle();
            Assert.False(settings.DesktopSettingsKnown);
            Assert.Contains("has not answered", settings.DesktopSettingsNote, StringComparison.Ordinal);
            Assert.False(settings.StartAtLogin);
        }
        finally
        {
            answer.TrySetResult();
        }

        // It answers again: read when the page is next shown.
        settings.DiskLimit = TimeSpan.FromSeconds(10);
        await settings.ShownAsync();
        Headless.Settle();
        Assert.True(settings.DesktopSettingsKnown);
        Assert.Null(settings.DesktopSettingsNote);
        Assert.True(settings.StartAtLogin && settings.OpensDocuments && settings.NemoAvailable);
        Assert.Null(said);
    });

    /// <summary>
    /// Public beta review of 7 December, second check: the Test Drive rewrote Nemo's extension for its own service at start,
    /// and its login switch wrote the one login entry, which then started the real profile. With the Test Drive, nothing
    /// of the desktop is read or written: the switches stay unchangeable, and say why.
    /// </summary>
    [Fact]
    public Task With_the_Test_Drive_nothing_of_the_desktop_is_written() => Headless.RunAsync(async () =>
    {
        string? said = null;
        var settings = new ViewModels.SettingsViewModel(new FakeService { State = FakeService.Busy() }, message => said = message) { LeavesDesktopAlone = true };
        settings.DocumentTypes = new DocumentFileTypes(_dataHome, (_, _) => true);
        settings.ReadDesktopSettings = () => throw new InvalidOperationException("the desktop was read");

        await settings.KeepDocumentTypesCurrentAsync();
        await settings.KeepNemoCurrentAsync();
        await settings.KeepFilesCurrentAsync();
        await settings.KeepDolphinCurrentAsync();
        await settings.LoadDesktopSettingsAsync();
        Headless.Settle();
        Assert.False(settings.DesktopSettingsKnown);
        Assert.Equal(ViewModels.SettingsViewModel.TestDriveDesktopNote, settings.DesktopSettingsNote);

        settings.OpensDocuments = true;
        await settings.DocumentTypesSettled;
        Assert.False(settings.DocumentTypes.IsOn);
        Assert.False(Directory.Exists(_dataHome) && Directory.EnumerateFileSystemEntries(_dataHome, "*", SearchOption.AllDirectories).Any());
        Assert.Null(said);
    });

    /// <summary>
    /// A switch's change waited on the home folder without a limit: on one that had stopped answering, the switch showed
    /// its new value and nothing was said. Now it is said when it has not finished within the limit.
    /// </summary>
    [Fact]
    public Task A_switch_whose_change_does_not_finish_in_time_says_so() => Headless.RunAsync(async () =>
    {
        string? said = null;
        var settings = new ViewModels.SettingsViewModel(new FakeService { State = FakeService.Busy() }, message => said = message) { DiskLimit = TimeSpan.FromMilliseconds(200) };
        using var answer = new ManualResetEventSlim();
        settings.DocumentTypes = new DocumentFileTypes(_dataHome, (tool, folder) => answer.Wait(TimeSpan.FromSeconds(30)));

        settings.OpensDocuments = true;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (said is null)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "nothing was said");
            await Task.Delay(20);
            Headless.Settle();
        }

        Assert.Contains("Opening Docs and Sheets in the browser has not been changed yet", said, StringComparison.Ordinal);

        // It finishes when the folder answers.
        answer.Set();
        await settings.DocumentTypesSettled;
        Assert.True(settings.DocumentTypes.IsOn);
    });

    [Fact]
    public void The_real_tools_are_given_a_limit_and_one_that_is_not_there_is_not_waited_for()
    {
        // No stand-in: the tools this computer has, or has not, run on a folder of the test's own.
        var types = new DocumentFileTypes(_dataHome);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var missing = types.Set("/opt/dadrive", on: true);

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(45));
        Assert.True(types.IsOn);

        // A tool this computer does not have is said to be missing (one it has may still fail on a desktop of its own).
        foreach (var tool in new[] { "update-mime-database", "update-desktop-database" })
        {
            var there = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries).Any(folder => File.Exists(Path.Combine(folder, tool)));
            if (!there)
            {
                Assert.Contains(tool, missing);
            }
        }
    }

    [Fact]
    public async Task A_tool_that_does_not_end_is_ended_at_its_limit_and_not_waited_for()
    {
        Directory.CreateDirectory(_dataHome);
        var tool = Path.Combine(_dataHome, "stuck-tool");
        var pidFile = Path.Combine(_dataHome, "stuck-tool.pid");
        await File.WriteAllTextAsync(tool, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 600\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(DocumentFileTypes.Run(tool, _dataHome, TimeSpan.FromMilliseconds(300)));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"took {started.Elapsed}");

        // It was ended, not left running. On a busy machine it can be ended before its first line has written its
        // number (the read of that file failed, 16 December): then nothing runs that has the tool's own path in its
        // command line either, as it ends the shell that runs the tool at its first line.
        if (!File.Exists(pidFile))
        {
            while (Directory.EnumerateDirectories("/proc").Any(Runs))
            {
                Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), "the tool is still running");
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            return;
        }

        var pid = int.Parse((await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken)).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        while (Running(pid))
        {
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), "the tool is still running");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        bool Runs(string process)
        {
            try
            {
                return File.ReadAllText(Path.Combine(process, "cmdline")).Contains(tool, StringComparison.Ordinal)
                    && Running(int.Parse(Path.GetFileName(process), System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                return false;
            }
        }

        // Gone, or ended and not yet reaped.
        static bool Running(int pid)
        {
            try
            {
                return !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }
    }

    [Fact]
    public Task The_switch_in_Settings_turns_it_on_and_off_and_says_when_the_desktop_takes_it_up_later() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var works = true;
        model.Settings.DocumentTypes = new DocumentFileTypes(_dataHome, (tool, folder) => works);
        model.SelectedPage = model.Settings;
        Headless.Settle();
        Assert.False(model.Settings.OpensDocuments);
        Headless.Screenshot(window, "11c-settings-open-documents");

        model.Settings.OpensDocuments = true;
        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        Assert.True(model.Settings.DocumentTypes.IsOn);
        Assert.Null(model.Message);

        model.Settings.OpensDocuments = false;
        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        Assert.False(model.Settings.DocumentTypes.IsOn);

        // The desktop's tools are not there: it is on, and the user is told when it takes effect.
        works = false;
        model.Settings.OpensDocuments = true;
        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        Assert.True(model.Settings.DocumentTypes.IsOn);
        Assert.Contains("runs it again each time it starts", model.Message, StringComparison.Ordinal);

        // The data folder cannot be written: the switch goes back, and that is said.
        model.Settings.OpensDocuments = false;
        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        var blocked = Path.Combine(_dataHome, "blocked");
        await File.WriteAllTextAsync(blocked, "a file where a folder would have to be");
        model.Settings.DocumentTypes = new DocumentFileTypes(blocked, (tool, folder) => true);
        model.Settings.OpensDocuments = true;
        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        Assert.False(model.Settings.OpensDocuments);
        Assert.Contains("could not write to your data folder", model.Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task Switched_on_and_off_in_quick_succession_the_files_and_the_switch_end_as_last_asked() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (_, model) = Headless.Open(service);

        // The desktop's tool is slow, so that each change is still under way when the next is asked for.
        model.Settings.DocumentTypes = new DocumentFileTypes(_dataHome, (tool, folder) =>
        {
            Thread.Sleep(40);

            return true;
        });
        for (var round = 0; round < 3; round++)
        {
            model.Settings.OpensDocuments = true;
            model.Settings.OpensDocuments = false;
        }

        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        Assert.False(model.Settings.OpensDocuments);
        Assert.False(model.Settings.DocumentTypes.IsOn);
        Assert.False(File.Exists(model.Settings.DocumentTypes.TypesFile) || File.Exists(model.Settings.DocumentTypes.HandlerFile));
        Assert.Null(model.Message);

        model.Settings.OpensDocuments = false;
        model.Settings.OpensDocuments = true;
        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        Assert.True(model.Settings.OpensDocuments && model.Settings.DocumentTypes.IsOn);

        // Off where there is nothing to turn off (the folder itself is gone): done, not an error.
        Directory.Delete(_dataHome, recursive: true);
        model.Settings.OpensDocuments = false;
        await model.Settings.DocumentTypesSettled;
        Headless.Settle();
        Assert.False(model.Settings.OpensDocuments);
        Assert.Null(model.Message);
    });

    private Func<string, string, bool> Refresh(bool works) => (tool, folder) =>
    {
        _refreshed.Add((tool, folder));

        return works;
    };
}
