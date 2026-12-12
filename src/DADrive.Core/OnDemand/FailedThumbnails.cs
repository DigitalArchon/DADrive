// SPDX-License-Identifier: GPL-3.0-or-later
//
// How GNOME names its record of a failed thumbnail is as kosidhar/proton-drive-linux found it (src/sync/thumbnailCache.ts,
// MIT, (c) 2026 Gautam Chauhan).

using System.Security.Cryptography;
using System.Text;

namespace DADrive.Core.OnDemand;

/// <summary>
/// GNOME's thumbnailer keeps a record of each file it could not make a thumbnail of, so as not to try again: a file of a
/// folder with files on demand, refused to the thumbnailer while it was on the Drive only, got such a record, and would
/// never have a thumbnail. Once the file is fetched, its record goes.
/// </summary>
internal static class FailedThumbnails
{
    /// <summary>Where GNOME keeps the record of a file, by the file's full path as shown (on the mount).</summary>
    public static string RecordOf(string shownPath, string? cacheHome = null)
    {
        var hash = Convert.ToHexStringLower(MD5.HashData(Encoding.ASCII.GetBytes(UriOf(shownPath))));

        return Path.Combine(cacheHome ?? CacheHome(), "thumbnails", "fail", "gnome-thumbnail-factory", hash + ".png");
    }

    /// <summary>Forgets the record of a file, if there is one. Never fails: it only spares a missing thumbnail.</summary>
    public static void Forget(string shownPath)
    {
        try
        {
            File.Delete(RecordOf(shownPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The file's URI as GLib writes it (g_filename_to_uri): bytes outside its safe set percent-encoded, in capitals.</summary>
    internal static string UriOf(string path)
    {
        var uri = new StringBuilder("file://");
        foreach (var b in Encoding.UTF8.GetBytes(path))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || "-._~!$&'()*+,=:@/".Contains(c, StringComparison.Ordinal)))
            {
                uri.Append(c);
            }
            else
            {
                uri.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return uri.ToString();
    }

    private static string CacheHome()
    {
        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");

        return !string.IsNullOrEmpty(cache) && Path.IsPathRooted(cache)
            ? cache
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
    }
}
