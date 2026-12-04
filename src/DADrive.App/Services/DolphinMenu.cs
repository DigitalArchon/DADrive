// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.App.Services;

/// <summary>
/// DA Drive in Dolphin, KDE's file manager: a "DA Drive" part in its right-click menu, to show an item in DA Drive or
/// say whether it is synced and why. Dolphin's menus are "service menu" files that run a command; an AppImage installs
/// nothing by itself, so the file is written into the user's own data folder when they turn it on in Settings, and taken
/// out again when they turn it off. Dolphin offers no way to show the entries only in sync folders: they are on every
/// local file and folder, in one submenu, and say so when asked about something outside.
/// </summary>
/// <param name="dataHome"><c>$XDG_DATA_HOME</c>, by default <c>~/.local/share</c>.</param>
public sealed class DolphinMenu(string dataHome)
{
    /// <summary>Where KDE Frameworks 6 (Plasma 6) looks for a user's service menus.</summary>
    public string MenuFile => Path.Combine(dataHome, "kio", "servicemenus", "dadrive.desktop");

    /// <summary>Whether Dolphin is here to use it.</summary>
    public static bool IsAvailable(Func<string, bool>? exists = null) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Any(folder => (exists ?? File.Exists)(Path.Combine(folder, "dolphin")));

    public bool IsOn => File.Exists(MenuFile);

    /// <summary>The service menu: the program its entries run, and the app's icon file (<see cref="AppIcon"/>).</summary>
    public static string Text(string program, string icon) =>
        $"""
        [Desktop Entry]
        Type=Service
        MimeType=all/all;
        X-KDE-Protocols=file
        X-KDE-RequiredNumberOfUrls=1
        X-KDE-Submenu=DA Drive
        Icon={Autostart.Value(icon)}
        Actions=show;state;

        [Desktop Action show]
        Name=Show in DA Drive
        Icon={Autostart.Value(icon)}
        Exec={Autostart.Quote(program)} {ShowCommand.Name} %f

        [Desktop Action state]
        Name=Is it synced?
        Icon=dialog-information
        Exec={Autostart.Quote(program)} {StateCommand.Name} {StateCommand.Notify} %f

        """;

    /// <summary>
    /// Whether the menu runs this program, with its icon there: after the AppImage was moved it does not, and is
    /// written again.
    /// </summary>
    public bool PointsAt(string program)
    {
        try
        {
            return File.Exists(MenuFile) && File.ReadAllText(MenuFile) == Text(program, AppIcon.File(dataHome)) && AppIcon.IsThere(dataHome)
                && File.GetUnixFileMode(MenuFile).HasFlag(UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes the menu (with the icon it names), or removes it.</summary>
    /// <exception cref="IOException">It could not be written or removed.</exception>
    public void Set(string? program, bool on)
    {
        try
        {
            if (!on)
            {
                File.Delete(MenuFile);

                return;
            }

            if (program is null)
            {
                throw new IOException("The app's own program could not be found");
            }

            AppIcon.Write(dataHome);
            Directory.CreateDirectory(Path.GetDirectoryName(MenuFile)!);
            var staged = MenuFile + ".new";
            File.WriteAllText(staged, Text(program, AppIcon.File(dataHome)));

            // Plasma 6 runs a user's service menu only if the file may be run: it is a program, of a kind.
            File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(staged, MenuFile, overwrite: true);
        }
        catch (DirectoryNotFoundException) when (!on)
        {
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }
}
