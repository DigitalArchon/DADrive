// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using System.Text.Json;
using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>
/// DA Drive in Nemo, Cinnamon's file manager, or in Files, GNOME's (<paramref name="files"/>): a mark on each item of a
/// sync folder, and a "DA Drive" menu. An AppImage installs nothing by itself, so the extension and the emblems it shows
/// are written into the user's own data folder when they turn it on in Settings, and taken out again when they turn it
/// off. The file manager runs it with its Python support (python-nemo, on Mint by default; for Files nautilus-python,
/// which Fedora and Ubuntu do not install by default), in the windows it opens after.
/// </summary>
/// <param name="dataHome"><c>$XDG_DATA_HOME</c>, by default <c>~/.local/share</c>.</param>
public sealed class NemoExtension(string dataHome, bool files = false)
{
    /// <summary>The emblems, by the name each has in the extension (and its file, with ".svg").</summary>
    public static readonly IReadOnlyList<string> Emblems = ["dadrive-synced", "dadrive-syncing", "dadrive-held", "dadrive-not-synced", "dadrive-problem", "dadrive-away", "dadrive-kept"];

    /// <summary>Where distributions put Nemo's Python support: Debian and Ubuntu (and Mint), Fedora, Arch.</summary>
    private static readonly string[] PythonSupport =
    [
        "/usr/lib/x86_64-linux-gnu/nemo/extensions-3.0/libnemo-python.so",
        "/usr/lib64/nemo/extensions-3.0/libnemo-python.so",
        "/usr/lib/nemo/extensions-3.0/libnemo-python.so",
    ];

    /// <summary>The same for Files (version 43 and later): Debian and Ubuntu, Fedora, Arch.</summary>
    private static readonly string[] FilesPythonSupport =
    [
        "/usr/lib/x86_64-linux-gnu/nautilus/extensions-4/libnautilus-python.so",
        "/usr/lib64/nautilus/extensions-4/libnautilus-python.so",
        "/usr/lib/nautilus/extensions-4/libnautilus-python.so",
    ];

    /// <summary>Where Files' own library is, without its Python support: Files is there, and the support can be installed.</summary>
    private static readonly string[] FilesItself =
    [
        "/usr/bin/nautilus",
    ];

    /// <summary>The package that gives Files its Python support, by distribution, for saying which one to install.</summary>
    public static string FilesPackageHint => "Install your distribution's Python support for Files (Fedora: nautilus-python; Ubuntu and Debian: python3-nautilus; Arch: python-nautilus), then close Files' windows.";

    public string ExtensionFile => files
        ? Path.Combine(dataHome, "nautilus-python", "extensions", "dadrive-files.py")
        : Path.Combine(dataHome, "nemo-python", "extensions", "dadrive-nemo.py");

    public string EmblemFolder => Path.Combine(dataHome, "icons", "hicolor", "scalable", "emblems");

    /// <summary>Whether Nemo can run the extension here: its Python support is installed.</summary>
    public static bool IsAvailable(Func<string, bool>? exists = null) => PythonSupport.Any(exists ?? File.Exists);

    /// <summary>Whether Files can run the extension here: its Python support is installed.</summary>
    public static bool FilesCanRun(Func<string, bool>? exists = null) => FilesPythonSupport.Any(exists ?? File.Exists);

    /// <summary>Whether Files is installed (whether or not it can run the extension yet).</summary>
    public static bool FilesIsThere(Func<string, bool>? exists = null) => FilesItself.Any(exists ?? File.Exists);

    public bool IsOn => File.Exists(ExtensionFile);

    internal void KeepCurrent(string? program)
    {
        try
        {
            if (program is not null && IsOn && !PointsAt(program))
            {
                Set(program, on: true);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// The extension as it is written: with the program its menu runs, the name of DA Drive's folders, the app's icon
    /// file (<see cref="AppIcon"/>) for its menu, and the file manager it is for.
    /// </summary>
    public static string Text(string program, string folderName, string icon, bool files = false) =>
        Resource("dadrive-nemo.py")
            .Replace("\"@DADRIVE_APP@\"", PythonString(program), StringComparison.Ordinal)
            .Replace("\"@DADRIVE_FOLDER_NAME@\"", PythonString(folderName), StringComparison.Ordinal)
            .Replace("\"@DADRIVE_ICON@\"", PythonString(icon), StringComparison.Ordinal)
            .Replace("\"@DADRIVE_HOST@\"", PythonString(files ? "nautilus" : "nemo"), StringComparison.Ordinal);

    /// <summary>
    /// A text as a Python string literal reads it back. Not as JSON writes it: JSON gives a character beyond the Basic
    /// Multilingual Plane (an emoji in a folder's name) as two halves, which Python reads as two characters that are not
    /// one, and the program's path was then one that is not there. Characters as they are (the file is UTF-8), but
    /// the quote, the backslash, and anything that would end or hide a line, which are escaped.
    /// </summary>
    internal static string PythonString(string text)
    {
        var literal = new StringBuilder("\"");
        foreach (var rune in text.EnumerateRunes())
        {
            literal.Append(rune.Value switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                < 0x20 or 0x7f => $"\\x{rune.Value:x2}",
                _ when Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator =>
                    rune.Value <= 0xFFFF ? $"\\u{rune.Value:x4}" : $"\\U{rune.Value:x8}",
                _ => rune.ToString(),
            });
        }

        return literal.Append('"').ToString();
    }

    /// <summary>
    /// Whether the extension runs this program, with its icon there: after the AppImage was moved it does not, and is
    /// written again.
    /// </summary>
    public bool PointsAt(string program)
    {
        try
        {
            return File.Exists(ExtensionFile) && File.ReadAllText(ExtensionFile) == Text(program, AppFolders.Name, AppIcon.File(dataHome), files) && AppIcon.IsThere(dataHome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes the extension and its emblems, or removes them.</summary>
    /// <exception cref="IOException">They could not be written or removed.</exception>
    public void Set(string? program, bool on)
    {
        if (on)
        {
            if (program is null)
            {
                throw new IOException("The app's own program could not be found");
            }

            // The emblems and the icon first: the extension names them as soon as Nemo loads it.
            foreach (var emblem in Emblems)
            {
                Write(Path.Combine(EmblemFolder, emblem + ".svg"), Resource(emblem + ".svg"));
            }

            AppIcon.Write(dataHome);
            Write(ExtensionFile, Text(program, AppFolders.Name, AppIcon.File(dataHome), files));
        }
        else
        {
            Remove(ExtensionFile);

            // The emblems are the other file manager's too, while its extension is on.
            if (!new NemoExtension(dataHome, !files).IsOn)
            {
                foreach (var emblem in Emblems)
                {
                    Remove(Path.Combine(EmblemFolder, emblem + ".svg"));
                }
            }
        }
    }

    internal static string Resource(string name)
    {
        using var stream = typeof(NemoExtension).Assembly.GetManifestResourceStream("DADrive.Desktop." + name)
            ?? throw new InvalidOperationException("The build left out " + name);
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }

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
            var staged = path + ".new";
            File.WriteAllText(staged, content);
            File.Move(staged, path, overwrite: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }
}
