// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Styling;
using Tmds.DBus.Protocol;

namespace DADrive.App.Services;

/// <summary>
/// Whether the desktop asks for a dark or a light look, read from the desktop portal once, before the window protects
/// its memory. Once it has (not dumpable), the portal cannot look the process up and refuses every request, the
/// window toolkit's own question for the theme included: the window was light on a dark desktop.
/// </summary>
internal static class DesktopTheme
{
    private const string Portal = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";

    /// <summary>The longest the window waits for the answer at its start: a desktop without a portal is not waited for.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    /// <summary>Dark or light as the desktop asks for it; null where it asks for neither, or does not answer in time.</summary>
    /// <param name="address">The session bus; the desktop's own if not given (tests give a private one).</param>
    /// <param name="limit">How long the answer is waited for; <see cref="Limit"/> if not given.</param>
    public static ThemeVariant? Read(string? address = null, TimeSpan? limit = null)
    {
        try
        {
            return Task.Run(() => ReadAsync(address ?? Address.Session)).WaitAsync(limit ?? Limit).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<ThemeVariant?> ReadAsync(string? address)
    {
        if (address is null)
        {
            return null;
        }

        using var connection = new Connection(address);
        await connection.ConnectAsync().ConfigureAwait(false);
        var scheme = await connection.CallMethodAsync(ReadOne(connection), static (message, _) =>
        {
            // ReadOne answers a variant holding the value (an unsigned number): 1 dark, 2 light, 0 no preference.
            var reader = message.GetBodyReader();
            reader.ReadSignature("u"u8);
            return reader.ReadUInt32();
        }).ConfigureAwait(false);

        return FromColorScheme(scheme);
    }

    /// <summary>The portal's color-scheme: 1 is dark, 2 is light, anything else no preference.</summary>
    internal static ThemeVariant? FromColorScheme(uint scheme) => scheme switch
    {
        1 => ThemeVariant.Dark,
        2 => ThemeVariant.Light,
        _ => null,
    };

    private static MessageBuffer ReadOne(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Portal, PortalPath, "org.freedesktop.portal.Settings", "ReadOne", "ss");
        writer.WriteString("org.freedesktop.appearance");
        writer.WriteString("color-scheme");
        return writer.CreateMessage();
    }
}
