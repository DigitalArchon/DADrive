// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Avalonia.Styling;
using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>
/// The window's look, read from the desktop portal before the window protects its memory (after that, the portal
/// refuses the process: seen on KDE and Hyprland on 8 December, and the window was light on a dark desktop). Against
/// a private bus and a stand-in portal, never the desktop's own.
/// </summary>
public sealed class DesktopThemeTests
{
    [Theory]
    [InlineData(1u, "Dark")]
    [InlineData(2u, "Light")]
    [InlineData(0u, null)]
    public async Task The_desktops_colour_scheme_is_read_from_the_portal(uint scheme, string? expected)
    {
        await using var bus = await PrivateBus.StartAsync();
        using var portal = Start("python3", [Path.Combine(AppContext.BaseDirectory, "Desktop", "theme_portal.py"), bus.Address, scheme.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var ready = await portal.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.SkipWhen(ready is null && portal.WaitForExit(5000) && portal.ExitCode == 77, "Needs the Python D-Bus and GLib bindings for the stand-in portal");
        try
        {
            Assert.Equal("ready", ready);
            // What the portal says is read right; the window's own short limit is for a desktop that does not answer
            // (below). On a busy machine connecting alone took longer than that limit (p330-2-ubuntu, 16 December).
            Assert.Equal(expected, DesktopTheme.Read(bus.Address, TimeSpan.FromSeconds(20))?.Key?.ToString());
        }
        finally
        {
            portal.Kill();
        }
    }

    [Fact]
    public async Task Without_a_portal_the_window_is_left_to_the_toolkit_at_once()
    {
        await using var bus = await PrivateBus.StartAsync();
        var asked = Stopwatch.StartNew();
        Assert.Null(DesktopTheme.Read(bus.Address));
        Assert.True(asked.Elapsed < TimeSpan.FromSeconds(3), $"took {asked.Elapsed}");
        Assert.Null(DesktopTheme.Read("unix:path=/nonexistent/bus"));
    }

    [Fact]
    public void The_portals_values_mean_what_its_specification_says() =>
        Assert.Equal([ThemeVariant.Dark, ThemeVariant.Light, null, null], new uint[] { 1, 2, 0, 7 }.Select(DesktopTheme.FromColorScheme));

    private static Process Start(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.Environment.Remove("DBUS_SESSION_BUS_ADDRESS");
        return Process.Start(start)!;
    }

    /// <summary>A D-Bus daemon of the test's own, gone when the test ends.</summary>
    private sealed class PrivateBus(Process daemon, string address) : IAsyncDisposable
    {
        public string Address { get; } = address;

        public static async Task<PrivateBus> StartAsync()
        {
            Assert.SkipUnless(File.Exists("/usr/bin/dbus-daemon"), "Needs dbus-daemon");

            // With no services to start: by the desktop's own configuration the bus started the real portal of the
            // computer the tests run on, which then answered.
            var config = Path.Combine(AppContext.BaseDirectory, $"private-bus-{Guid.NewGuid():N}.conf");
            await File.WriteAllTextAsync(config, """
                <!DOCTYPE busconfig PUBLIC "-//freedesktop//DTD D-Bus Bus Configuration 1.0//EN" "http://www.freedesktop.org/standards/dbus/1.0/busconfig.dtd">
                <busconfig>
                  <type>session</type>
                  <listen>unix:tmpdir=/tmp</listen>
                  <auth>EXTERNAL</auth>
                  <policy context="default">
                    <allow send_destination="*" eavesdrop="true"/>
                    <allow eavesdrop="true"/>
                    <allow own="*"/>
                  </policy>
                </busconfig>
                """, TestContext.Current.CancellationToken);
            var daemon = Start("dbus-daemon", [$"--config-file={config}", "--nofork", "--print-address=1"]);
            var address = await daemon.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            File.Delete(config);
            Assert.False(string.IsNullOrEmpty(address), "dbus-daemon gave no address");
            return new PrivateBus(daemon, address!);
        }

        public async ValueTask DisposeAsync()
        {
            daemon.Kill();
            await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            daemon.Dispose();
        }
    }
}
