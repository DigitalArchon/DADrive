// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>Starting at login: the entry in the desktop's autostart folder, as desktops read it back.</summary>
public sealed class DesktopSessionTests
{
    [Fact]
    public void The_entry_starts_the_app_in_the_tray_from_the_AppImage_file_not_its_mount()
    {
        var environment = new Dictionary<string, string>
        {
            ["APPIMAGE"] = "/home/someone/Applications/DADrive.AppImage",
            ["APPDIR"] = "/tmp/.mount_DADrivXYZ",
        };

        var program = Autostart.Program(environment.GetValueOrDefault, "/tmp/.mount_DADrivXYZ/usr/lib/dadrive/app/", "/tmp/.mount_DADrivXYZ/usr/lib/dadrive/app/dadrive");

        Assert.Equal("/home/someone/Applications/DADrive.AppImage", program);
        Assert.Contains("Exec=\"/home/someone/Applications/DADrive.AppImage\" --tray\n", Autostart.Entry(program!, "/home/someone/.local/share/dadrive/dadrive.png"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Run from the copy the AppImage makes of its programs, the desktop still starts the AppImage: the copy goes when
    /// another version replaces it.
    /// </summary>
    [Fact]
    public void Run_from_the_AppImage_s_copy_the_entry_starts_the_AppImage_not_the_copy()
    {
        var environment = new Dictionary<string, string>
        {
            ["DADRIVE_APPIMAGE"] = "/home/someone/Applications/DADrive.AppImage",
            ["DADRIVE_UNPACKED"] = "/home/someone/.local/share/dadrive/install/1.0.0-0123456789abcdef",
        };

        var program = Autostart.Program(
            environment.GetValueOrDefault,
            "/home/someone/.local/share/dadrive/install/1.0.0-0123456789abcdef/app/",
            "/home/someone/.local/share/dadrive/install/1.0.0-0123456789abcdef/app/dadrive");

        Assert.Equal("/home/someone/Applications/DADrive.AppImage", program);
    }

    /// <summary>A program started from the app inherits the two variables: they say nothing about where it runs from.</summary>
    [Fact]
    public void The_copy_s_variables_inherited_by_another_program_are_not_followed()
    {
        var environment = new Dictionary<string, string>
        {
            ["DADRIVE_APPIMAGE"] = "/home/someone/Applications/DADrive.AppImage",
            ["DADRIVE_UNPACKED"] = "/home/someone/.local/share/dadrive/install/1.0.0-0123456789abcdef",
        };

        var program = Autostart.Program(environment.GetValueOrDefault, "/opt/dadrive/app/", "/opt/dadrive/app/dadrive");

        Assert.Equal("/opt/dadrive/app/dadrive", program);
    }

    /// <summary>
    /// A notification's body may hold what the Drive's server said (a reason it gave for refusing a file): where the
    /// desktop reads the body as markup, none of it may become a link, an image to fetch, or other formatting.
    /// </summary>
    [Theory]
    [InlineData("Not synced: refused.", "Not synced: refused.")]
    [InlineData("<a href=\"https://example.invalid/\">Sign in again here</a>", "&lt;a href=\"https://example.invalid/\"&gt;Sign in again here&lt;/a&gt;")]
    [InlineData("<img src=\"https://example.invalid/pixel\"/>", "&lt;img src=\"https://example.invalid/pixel\"/&gt;")]
    [InlineData("Tom & Jerry &amp; co", "Tom &amp; Jerry &amp;amp; co")]
    public void Text_in_a_notification_s_body_is_never_read_as_markup(string text, string escaped)
    {
        Assert.Equal(escaped, SessionDesktop.EscapeMarkup(text));
    }

    /// <summary>
    /// At login the app can start before the panel that shows tray icons. Started for the tray, it looks again for a
    /// while before it decides there is none (asked once, it said "There is no system tray here" and left); started for
    /// its window, it asks once.
    /// </summary>
    [Fact]
    public async Task Started_for_the_tray_the_app_waits_a_while_for_a_tray_to_come()
    {
        var asked = 0;
        Task<bool> ComesThirdTime() => Task.FromResult(Interlocked.Increment(ref asked) >= 3);
        var limit = TimeSpan.FromSeconds(30);
        var every = TimeSpan.FromMilliseconds(10);

        Assert.True(await SessionDesktop.WaitForTrayHostAsync(startedForTray: true, limit, every, ComesThirdTime, TestContext.Current.CancellationToken));
        Assert.Equal(3, asked);

        asked = 0;
        Assert.False(await SessionDesktop.WaitForTrayHostAsync(startedForTray: false, limit, every, ComesThirdTime, TestContext.Current.CancellationToken));
        Assert.Equal(1, asked);

        // None comes: it gives up at its limit.
        asked = 0;
        Assert.False(await SessionDesktop.WaitForTrayHostAsync(startedForTray: true, TimeSpan.FromMilliseconds(200), every, () => Task.FromResult(Interlocked.Increment(ref asked) < 0), TestContext.Current.CancellationToken));
        Assert.True(asked > 1);
    }

    [Fact]
    public void Outside_an_AppImage_the_entry_starts_the_apps_own_program()
    {
        var program = Autostart.Program(_ => null, "/opt/dadrive/app/", "/opt/dadrive/app/dadrive");

        Assert.Equal("/opt/dadrive/app/dadrive", program);
    }

    /// <summary>A path is read back from an Exec line twice (as a string, then as an argument): each of these survives both.</summary>
    [Theory]
    [InlineData("/home/me/My Apps/DADrive.AppImage", "\"/home/me/My Apps/DADrive.AppImage\"")]
    [InlineData("/home/me/R&D/dadrive", "\"/home/me/R&D/dadrive\"")]
    [InlineData("/home/me/100%/dadrive", "\"/home/me/100%%/dadrive\"")]
    [InlineData("/home/me/a\"b/dadrive", "\"/home/me/a\\\\\"b/dadrive\"")]
    [InlineData("/home/me/$HOME/dadrive", "\"/home/me/\\\\$HOME/dadrive\"")]
    [InlineData("/home/me/back\\slash/dadrive", "\"/home/me/back\\\\\\\\slash/dadrive\"")]
    [InlineData("/home/me/two\nlines/dadrive", "\"/home/me/two\\nlines/dadrive\"")]
    public void A_path_with_spaces_or_special_characters_is_quoted_as_a_desktop_entry_wants(string path, string quoted)
    {
        Assert.Equal(quoted, Autostart.Quote(path));
    }

    /// <summary>The icon is named by its path, which a desktop entry reads back with its own escapes.</summary>
    [Theory]
    [InlineData("/home/me/.local/share/dadrive/dadrive.png", "Icon=/home/me/.local/share/dadrive/dadrive.png\n")]
    [InlineData("/home/me/My Data/dadrive/dadrive.png", "Icon=/home/me/My Data/dadrive/dadrive.png\n")]
    [InlineData("/home/me/back\\slash/dadrive.png", "Icon=/home/me/back\\\\slash/dadrive.png\n")]
    [InlineData("/home/me/two\nlines/dadrive.png", "Icon=/home/me/two\\nlines/dadrive.png\n")]
    public void The_entry_names_the_apps_icon_by_its_file(string icon, string line)
    {
        Assert.Contains(line, Autostart.Entry("/opt/dadrive/app/dadrive", icon), StringComparison.Ordinal);
    }

    [Fact]
    public void Turning_it_on_writes_the_entry_and_the_icon_it_names_and_off_removes_the_entry()
    {
        var entry = Path.Combine(TestSetup.Folder, "own", "autostart", "dadrive.desktop");
        var dataHome = Path.Combine(TestSetup.Folder, "own", "data");

        Autostart.Set(entry, "/opt/dadrive/app/dadrive", on: true, dataHome);
        Assert.True(Autostart.IsOn(entry));
        Assert.StartsWith("[Desktop Entry]\n", File.ReadAllText(entry), StringComparison.Ordinal);
        Assert.Contains("Icon=" + AppIcon.File(dataHome) + "\n", File.ReadAllText(entry), StringComparison.Ordinal);
        Assert.True(AppIcon.IsThere(dataHome));
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], File.ReadAllBytes(AppIcon.File(dataHome))[..4]);

        Autostart.Set(entry, "/opt/dadrive/app/dadrive", on: false, dataHome);
        Assert.False(Autostart.IsOn(entry));
    }

    /// <summary>
    /// Live-readiness review of 16 December, finding 3: the login entry named the AppImage it was turned on from, and
    /// went on starting that one after a newer one ran: an earlier version then synced this profile as it knew. On each
    /// start, an entry that is on starts this program; one that is off stays off; one that names it already is left alone.
    /// </summary>
    [Fact]
    public void At_start_a_login_entry_that_is_on_starts_this_program_not_another()
    {
        var entry = Path.Combine(TestSetup.Folder, "stale", "autostart", "dadrive.desktop");
        var dataHome = Path.Combine(TestSetup.Folder, "stale", "data");

        // Off: stays off.
        Autostart.KeepCurrent(entry, "/home/me/Apps/DADrive-new.AppImage", dataHome);
        Assert.False(Autostart.IsOn(entry));

        // On for the version before: made to start this one.
        Autostart.Set(entry, "/home/me/Apps/DADrive-1.2.0-beta.1.AppImage", on: true, dataHome);
        Autostart.KeepCurrent(entry, "/home/me/Apps/DADrive-new.AppImage", dataHome);
        Assert.Contains("Exec=\"/home/me/Apps/DADrive-new.AppImage\" --tray\n", File.ReadAllText(entry), StringComparison.Ordinal);
        Assert.DoesNotContain("beta.1", File.ReadAllText(entry), StringComparison.Ordinal);

        // Already this one: not written again.
        var written = File.GetLastWriteTimeUtc(entry);
        File.SetLastWriteTimeUtc(entry, written.AddMinutes(-5));
        Autostart.KeepCurrent(entry, "/home/me/Apps/DADrive-new.AppImage", dataHome);
        Assert.Equal(written.AddMinutes(-5), File.GetLastWriteTimeUtc(entry));
    }
}
