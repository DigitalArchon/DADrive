// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Configuration;

/// <summary>Where DA Drive keeps things, following the XDG base directory conventions.</summary>
public sealed record DADrivePaths(string ConfigDirectory, string DataDirectory, string RuntimeDirectory)
{
    /// <summary>Settings and the list of sync folders.</summary>
    public string SettingsFile => Path.Combine(ConfigDirectory, "settings.json");

    public string FoldersFile => Path.Combine(ConfigDirectory, "folders.json");

    /// <summary>
    /// The folders with files on demand: a list of their own, which no version of DA Drive before them reads. To an earlier
    /// version such a folder does not exist; in its list, it would be an ordinary folder full of empty files, to upload
    /// over the Drive's.
    /// </summary>
    public string OnDemandFoldersFile => Path.Combine(ConfigDirectory, "ondemand-folders.json");

    /// <summary>
    /// For each folder with files on demand, by its number: its store ("store", which the engine syncs and the mount
    /// shows) and its engine's records ("engine"). Not under <see cref="EngineStateDirectory"/>, which an earlier version
    /// of DA Drive tidies of records it does not know.
    /// </summary>
    public string OnDemandDirectory => Path.Combine(DataDirectory, "ondemand");

    // A previous release treats every entry in folders.json as bidirectional and sweeps unknown engine data.
    public string ArchivesFile => Path.Combine(ConfigDirectory, "archives.json");

    public string ArchivesDirectory => Path.Combine(DataDirectory, "archives");

    public string ArchiveEngineOf(int id) => Path.Combine(ArchivesDirectory, id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public string OnDemandStoreOf(int folderId) => Path.Combine(OnDemandDirectory, folderId.ToString(System.Globalization.CultureInfo.InvariantCulture), "store");

    public string OnDemandEngineOf(int folderId) => Path.Combine(OnDemandDirectory, folderId.ToString(System.Globalization.CultureInfo.InvariantCulture), "engine");

    /// <summary>
    /// The sync folders no earlier version of DA Drive may see (<see cref="SyncFolder.HiddenFromEarlier"/>), of every
    /// kind: a list of their own, which no earlier version reads. It read them from the list of sync folders and synced
    /// them without their rules, uploading what the rules left out (live-readiness review of 16 December, finding 3).
    /// </summary>
    public string LaterFoldersFile => Path.Combine(ConfigDirectory, "later-folders.json");

    /// <summary>
    /// The engine records of those of them that are ordinary sync folders: not under <see cref="EngineStateDirectory"/>,
    /// which an earlier version tidies of records it does not know. (Those with files on demand and archives keep theirs
    /// where their kind does.)
    /// </summary>
    public string LaterEngineDirectory => Path.Combine(DataDirectory, "later-engine");

    public string LaterEngineOf(int id) => Path.Combine(LaterEngineDirectory, id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The sync engine's own records, one folder per sync folder.</summary>
    public string EngineStateDirectory => Path.Combine(DataDirectory, "engine");

    public string VaultDirectory => Path.Combine(DataDirectory, "vault");

    public string JournalDirectory => Path.Combine(DataDirectory, "journal");

    /// <summary>What is held for the user's answer (removals, damaged files, Drive items), kept across restarts.</summary>
    public string SafetyFile => Path.Combine(DataDirectory, "safety.json");

    /// <summary>
    /// The second mark of a change to <see cref="SafetyFile"/> not saved, in the runtime folder: one that is made where the
    /// first could not be (the same disk as the record, full or not writable). It lasts until the computer is turned off.
    /// </summary>
    public string SafetyUnsavedSpareMark => Path.Combine(RuntimeDirectory, "safety.json.unsaved");

    /// <summary>Where the Drive's copy of a damaged file is downloaded before it is put back; emptied at each start.</summary>
    public string RestoreDirectory => Path.Combine(DataDirectory, "restore");

    /// <summary>What each folder download from the Drive page has brought, while its folder has its working name: what lets it be resumed.</summary>
    public string FolderDownloadsDirectory => Path.Combine(DataDirectory, "folder-downloads");

    /// <summary>The socket the app talks to the sync service through.</summary>
    public string SocketPath => Path.Combine(RuntimeDirectory, "daemon.sock");

    /// <summary>
    /// The running service's process ID, start time and program, written as it starts: so the app can end it before it
    /// answers (<see cref="DADrive.Ipc.ServiceProcessFile"/>).
    /// </summary>
    public string ProcessIdFile => Path.Combine(RuntimeDirectory, DADrive.Ipc.ServiceProcessFile.Name);

    /// <summary>
    /// Where the service's log files are (XDG_STATE_HOME, or ~/.local/state, then the app's own folder). Known here so
    /// that it is never made a sync folder, or part of one: the log changes with every sync, and would go up without end.
    /// </summary>
    public string LogDirectory { get; init; } = DefaultLogDirectory();

    public static string DefaultLogDirectory()
    {
        var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(stateHome) || !Path.IsPathRooted(stateHome))
        {
            stateHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        }

        return Path.Combine(stateHome, AppFolders.Name);
    }

    public static DADrivePaths FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string Base(string variable, string fallback)
        {
            var value = Environment.GetEnvironmentVariable(variable);

            return !string.IsNullOrEmpty(value) && Path.IsPathRooted(value) ? value : fallback;
        }

        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtime) || !Path.IsPathRooted(runtime))
        {
            // Without a runtime directory there is no private place for the socket; one is made in the data directory.
            runtime = Path.Combine(Base("XDG_DATA_HOME", Path.Combine(home, ".local", "share")), AppFolders.Name, "run");
        }
        else
        {
            runtime = Path.Combine(runtime, AppFolders.Name);
        }

        return new DADrivePaths(
            Path.Combine(Base("XDG_CONFIG_HOME", Path.Combine(home, ".config")), AppFolders.Name),
            Path.Combine(Base("XDG_DATA_HOME", Path.Combine(home, ".local", "share")), AppFolders.Name),
            runtime);
    }

    /// <summary>Creates the directories, readable by the user only.</summary>
    public void EnsureExist()
    {
        foreach (var directory in (string[])[ConfigDirectory, DataDirectory, RuntimeDirectory, EngineStateDirectory, OnDemandDirectory, ArchivesDirectory, LaterEngineDirectory])
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
