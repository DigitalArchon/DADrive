// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace DADrive.App.Services;

/// <summary>
/// Makes the desktop open a Proton Doc or Sheet's file with DA Drive (<c>dadrive open</c>, see <see cref="OpenCommand"/>).
/// An AppImage installs nothing by itself, so this is written into the user's own data folder, when they turn it on
/// in Settings, and taken out again when they turn it off: the two file types, and a hidden entry that handles them.
/// </summary>
/// <param name="dataHome"><c>$XDG_DATA_HOME</c>, by default <c>~/.local/share</c>.</param>
/// <param name="refresh">
/// Has the desktop read a folder again with one of its own tools (given the tool and the folder); false if the tool is
/// not there or did not finish. By default the real tools, each given a limit.
/// </param>
public sealed class DocumentFileTypes(string dataHome, Func<string, string, bool>? refresh = null)
{
    private const string MimeTool = "update-mime-database";
    private const string DesktopTool = "update-desktop-database";

    /// <summary>How long each of the desktop's tools is given. They take a fraction of a second.</summary>
    private static readonly TimeSpan ToolLimit = TimeSpan.FromSeconds(20);

    private readonly Func<string, string, bool> _refresh = refresh ?? ((tool, folder) => Run(tool, folder, ToolLimit));

    /// <summary>The two file types, as the desktop's shared database of types takes them.</summary>
    public const string Types =
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <mime-info xmlns="http://www.freedesktop.org/standards/shared-mime-info">
          <mime-type type="application/vnd.proton.doc">
            <comment>Proton Doc</comment>
            <glob pattern="*.protondoc"/>
          </mime-type>
          <mime-type type="application/vnd.proton.sheet">
            <comment>Proton Sheet</comment>
            <glob pattern="*.protonsheet"/>
          </mime-type>
        </mime-info>

        """;

    public string TypesFile => Path.Combine(dataHome, "mime", "packages", "dadrive-proton-documents.xml");

    public string HandlerFile => Path.Combine(dataHome, "applications", "dadrive-open-document.desktop");

    /// <summary>Where the user's data folder is, by the desktop's rule.</summary>
    public static string DataHome(Func<string, string?> environment)
    {
        var dataHome = environment("XDG_DATA_HOME");

        return !string.IsNullOrEmpty(dataHome) && Path.IsPathRooted(dataHome)
            ? dataHome
            : Path.Combine(environment("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
    }

    /// <summary>The hidden entry: it is in no menu, and only says what opens the two types.</summary>
    /// <param name="icon">The app's icon file (<see cref="AppIcon"/>).</param>
    public static string Handler(string program, string icon) =>
        $"""
        [Desktop Entry]
        Type=Application
        Name=DA Drive
        Comment=Opens a Proton Doc or Sheet from a sync folder in the browser
        Exec={Autostart.Quote(program)} {OpenCommand.Name} %f
        Icon={Autostart.Value(icon)}
        Terminal=false
        NoDisplay=true
        MimeType=application/vnd.proton.doc;application/vnd.proton.sheet;

        """;

    public bool IsOn => File.Exists(TypesFile) && File.Exists(HandlerFile);

    internal void KeepCurrent(string? program)
    {
        try
        {
            if (program is not null && IsOn && !PointsAt(program))
            {
                Set(program, on: true);
            }
            else if (IsOn)
            {
                // Written, but the desktop's tools could not be run then: run now, as was said.
                RefreshIfStale();
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Whether the entry runs this program, with its icon there: after the AppImage was moved it does not, and is
    /// written again.
    /// </summary>
    public bool PointsAt(string program)
    {
        try
        {
            return File.Exists(HandlerFile) && File.ReadAllText(HandlerFile) == Handler(program, AppIcon.File(dataHome)) && AppIcon.IsThere(dataHome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes the two files, or removes them, and has the desktop read its folders again. Returns the desktop's tools
    /// that could not be run: without them the desktop does not take the change up (<see cref="RefreshIfStale"/> runs
    /// them later).
    /// </summary>
    /// <exception cref="IOException">The files could not be written.</exception>
    public IReadOnlyList<string> Set(string? program, bool on)
    {
        if (on)
        {
            if (program is null)
            {
                throw new IOException("The app's own program could not be found");
            }

            AppIcon.Write(dataHome);
            Write(TypesFile, Types);
            Write(HandlerFile, Handler(program, AppIcon.File(dataHome)));
        }
        else
        {
            Remove(TypesFile);
            Remove(HandlerFile);
        }

        var missing = new List<string>();
        foreach (var (tool, folder) in new[] { (MimeTool, Path.Combine(dataHome, "mime")), (DesktopTool, Path.Combine(dataHome, "applications")) })
        {
            if (Directory.Exists(folder) && !_refresh(tool, folder))
            {
                missing.Add(tool);
            }
        }

        return missing;
    }

    /// <summary>
    /// Has the desktop read its folders again where it has not since the files were written: the tools could not be run
    /// when the switch was turned on, and nothing else runs them for the user's own folder, at login or later. Without
    /// the type database's cache made anew, GNOME's and Cinnamon's file managers do not know the two types at all.
    /// Returns the tools that still could not be run.
    /// </summary>
    public IReadOnlyList<string> RefreshIfStale()
    {
        var missing = new List<string>();
        foreach (var (tool, folder, cache, written) in new[]
        {
            (MimeTool, Path.Combine(dataHome, "mime"), "mime.cache", TypesFile),
            (DesktopTool, Path.Combine(dataHome, "applications"), "mimeinfo.cache", HandlerFile),
        })
        {
            var cacheFile = Path.Combine(folder, cache);
            if (File.Exists(written) && (!File.Exists(cacheFile) || File.GetLastWriteTimeUtc(cacheFile) < File.GetLastWriteTimeUtc(written))
                && !_refresh(tool, folder))
            {
                missing.Add(tool);
            }
        }

        return missing;
    }

    /// <summary>Removes a file; one that is not there, in a folder that is not there, is removed already.</summary>
    private static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private static void Write(string path, string content)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(temporary, content);
            File.Move(temporary, path, overwrite: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    /// <summary>Runs one of the desktop's tools on a folder. A tool that has not ended at the limit is ended, and not waited for after that.</summary>
    internal static bool Run(string tool, string folder, TimeSpan limit)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(tool, [folder]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null)
            {
                return false;
            }

            // What it says is not wanted, and must not fill a pipe it then waits on.
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (process.WaitForExit(limit))
            {
                return process.ExitCode == 0;
            }

            process.Kill(entireProcessTree: true);

            return false;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // Not installed (a minimal desktop), or gone meanwhile.
            return false;
        }
    }
}
