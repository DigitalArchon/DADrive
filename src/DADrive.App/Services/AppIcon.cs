// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>
/// DA Drive's icon as a file of its own in DA Drive's data folder, for what the desktop shows of it outside the app: the
/// autostart and document entries and Nemo's menu name it by this path. An AppImage's own icon is inside it, at a path
/// that changes on every start, and the user's icon theme is not DA Drive's to add to. It stays with DA Drive's other
/// files when an entry is taken out.
/// </summary>
public static class AppIcon
{
    /// <param name="dataHome"><c>$XDG_DATA_HOME</c>, by default <c>~/.local/share</c>.</param>
    public static string File(string dataHome) => Path.Combine(dataHome, AppFolders.Name, "dadrive.png");

    /// <summary>Whether it is there as it is written.</summary>
    public static bool IsThere(string dataHome)
    {
        try
        {
            return System.IO.File.ReadAllBytes(File(dataHome)).AsSpan().SequenceEqual(Image());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes it, unless it is there already.</summary>
    /// <exception cref="IOException">It could not be written.</exception>
    public static void Write(string dataHome)
    {
        if (IsThere(dataHome))
        {
            return;
        }

        var path = File(dataHome);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var staged = path + ".new";
            System.IO.File.WriteAllBytes(staged, Image());
            System.IO.File.Move(staged, path, overwrite: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private static byte[] Image()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("DADrive.Desktop.dadrive.png")
            ?? throw new InvalidOperationException("The build left out the app's icon");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        return copy.ToArray();
    }
}
