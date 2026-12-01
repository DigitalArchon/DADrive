// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;

namespace DADrive.App.Tests;

public sealed class DisplayTextTests
{
    [Fact]
    public void A_name_that_hides_its_extension_with_a_direction_override_is_shown_as_it_is()
    {
        // Shown raw, "invoice" + right-to-left override + "fdp.exe" reads as "invoiceexe.pdf".
        Assert.Equal("invoice\uFFFDfdp.exe", DisplayText.Safe("invoice\u202Efdp.exe"));
    }

    [Fact]
    public void Every_direction_control_is_made_visible_and_ordinary_text_is_left_alone()
    {
        foreach (var control in "\u061C\u200E\u200F\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069")
        {
            Assert.Equal("a\uFFFDb", DisplayText.Safe($"a{control}b"));
        }

        const string ordinary = "Rapport annuel 2026 — آمار.pdf";
        Assert.Same(ordinary, DisplayText.Safe(ordinary));
    }

    /// <summary>A name with a line break in it would show a second line of its own making under it.</summary>
    [Fact]
    public void Line_breaks_and_other_control_characters_are_made_visible()
    {
        foreach (var control in "\n\r\t\u0000\u001B\u007F\u0085\u2028\u2029")
        {
            Assert.Equal("a\uFFFDb", DisplayText.Safe($"a{control}b"));
        }
    }

    /// <summary>Padded out, a name would show only its start; cut in the middle, its real ending shows.</summary>
    [Fact]
    public void A_very_long_name_is_cut_in_the_middle_so_that_its_extension_shows()
    {
        var padded = "invoice.pdf" + new string(' ', 200) + ".exe";

        var shown = DisplayText.Name(padded);

        Assert.Equal(DisplayText.LongestName, shown.Length);
        Assert.StartsWith("invoice.pdf", shown, StringComparison.Ordinal);
        Assert.EndsWith(".exe", shown, StringComparison.Ordinal);
        Assert.Contains("…", shown, StringComparison.Ordinal);
        Assert.Equal("report.pdf", DisplayText.Name("report.pdf"));
    }
}
