// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.App.Services;

/// <summary>What the tray icon's corner says at a glance (the owner, 2026-12-07: the icon was always the same).</summary>
internal enum TrayBadge
{
    /// <summary>The plain icon: nothing to say (no sync folders yet).</summary>
    None,

    /// <summary>Everything synced, nothing to do: a green tick.</summary>
    Synced,

    /// <summary>Syncing, starting, or looking for changes: blue arrows.</summary>
    Syncing,

    /// <summary>Paused: a grey pause sign.</summary>
    Paused,

    /// <summary>Something needs the user (signed out, held changes, a failure): a red exclamation mark.</summary>
    Attention,

    /// <summary>Not connected to the service, or Proton not reachable: a grey dash.</summary>
    Offline,
}

/// <summary>
/// Draws the tray icon with its badge, onto the 64 x 64 icon in the tray's own pixel format (ARGB, one byte each, alpha
/// first). Drawn here, smoothly edged, with no image library: the tray process loads no window toolkit.
/// </summary>
internal static class TrayIcon
{
    internal const int Size = 64;

    private const double Centre = 48.5;
    private const double RingRadius = 15;
    private const double BadgeRadius = 13;

    internal static byte[] Draw(byte[] plain, TrayBadge badge)
    {
        var pixels = (byte[])plain.Clone();
        if (badge == TrayBadge.None)
        {
            return pixels;
        }

        var (r, g, b) = badge switch
        {
            TrayBadge.Synced => (0x2E, 0x9E, 0x4F),
            TrayBadge.Syncing => (0x2B, 0x7B, 0xD6),
            TrayBadge.Attention => (0xD9, 0x3A, 0x2B),
            _ => (0x6E, 0x74, 0x7C),
        };
        var symbol = Symbol(badge);

        for (var y = (int)(Centre - RingRadius - 1); y < Size; y++)
        {
            for (var x = (int)(Centre - RingRadius - 1); x < Size; x++)
            {
                double px = x + 0.5, py = y + 0.5;
                var d = Math.Sqrt(((px - Centre) * (px - Centre)) + ((py - Centre) * (py - Centre)));

                // A white ring, so the badge stands apart from the icon under it; the badge's colour; the white sign.
                Blend(pixels, x, y, 255, 255, 255, Cover(RingRadius - d));
                Blend(pixels, x, y, r, g, b, Cover(BadgeRadius - d));
                var sign = 0.0;
                foreach (var (x1, y1, x2, y2, width) in symbol)
                {
                    sign = Math.Max(sign, Cover((width / 2) - Distance(px, py, Centre + x1, Centre + y1, Centre + x2, Centre + y2)));
                }

                Blend(pixels, x, y, 255, 255, 255, sign);
            }
        }

        return pixels;
    }

    /// <summary>The sign's strokes, from the badge's centre: start, end and width.</summary>
    private static (double X1, double Y1, double X2, double Y2, double Width)[] Symbol(TrayBadge badge) => badge switch
    {
        TrayBadge.Synced => [(-6, 0.5, -1.8, 4.8, 3.2), (-1.8, 4.8, 6.2, -4.6, 3.2)],
        TrayBadge.Syncing =>
        [
            (-3.8, 6.2, -3.8, -5.2, 2.4), (-3.8, -6.2, -7.4, -2.4, 2.4), (-3.8, -6.2, -0.2, -2.4, 2.4),
            (3.8, -6.2, 3.8, 5.2, 2.4), (3.8, 6.2, 0.2, 2.4, 2.4), (3.8, 6.2, 7.4, 2.4, 2.4),
        ],
        TrayBadge.Paused => [(-3.4, -5.6, -3.4, 5.6, 3.6), (3.4, -5.6, 3.4, 5.6, 3.6)],
        TrayBadge.Attention => [(0, -6.6, 0, 1.4, 3.4), (0, 5.4, 0, 5.4, 3.8)],
        TrayBadge.Offline => [(-6, 0, 6, 0, 3.4)],
        _ => [],
    };

    /// <summary>How much of a pixel an edge this far inside it covers: a pixel-wide ramp, for smooth edges.</summary>
    private static double Cover(double inside) => Math.Clamp(inside + 0.5, 0, 1);

    private static double Distance(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1, dy = y2 - y1;
        var length = (dx * dx) + (dy * dy);
        var t = length == 0 ? 0 : Math.Clamp((((px - x1) * dx) + ((py - y1) * dy)) / length, 0, 1);
        double cx = x1 + (t * dx), cy = y1 + (t * dy);
        return Math.Sqrt(((px - cx) * (px - cx)) + ((py - cy) * (py - cy)));
    }

    /// <summary>Lays a colour of this much cover over one pixel (straight alpha, as the tray format is).</summary>
    private static void Blend(byte[] pixels, int x, int y, int r, int g, int b, double cover)
    {
        if (cover <= 0 || x < 0 || y < 0 || x >= Size || y >= Size)
        {
            return;
        }

        var i = ((y * Size) + x) * 4;
        var below = pixels[i] / 255.0;
        var alpha = cover + (below * (1 - cover));
        byte Mix(int top, byte under) => (byte)Math.Round(((top * cover) + (under * below * (1 - cover))) / alpha);
        pixels[i + 1] = Mix(r, pixels[i + 1]);
        pixels[i + 2] = Mix(g, pixels[i + 2]);
        pixels[i + 3] = Mix(b, pixels[i + 3]);
        pixels[i] = (byte)Math.Round(alpha * 255);
    }
}
