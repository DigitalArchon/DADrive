// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Data.Converters;

namespace DADrive.App.Services;

/// <summary>
/// Names of files and folders (and text with names in it) made safe to show. A name is chosen by whoever made the item,
/// and on the Drive the server can show any name it has. A name with an invisible right-to-left override in it is shown
/// partly backwards, so that a program named "invoice", the override, then "fdp.exe" reads as "invoiceexe.pdf". Each
/// such control is shown as the replacement character instead, and so is a line break or other control character, so
/// that a name cannot make a line of its own under it. Only the display changes: the item keeps its real name.
/// </summary>
public static class DisplayText
{
    /// <summary>The longest name shown whole in a list; a longer one is cut in the middle.</summary>
    public const int LongestName = 90;

    /// <summary>For views: <c>{Binding Name, Converter={x:Static services:DisplayText.Converter}}</c>.</summary>
    public static FuncValueConverter<string?, string?> Converter { get; } = new(text => text is null ? null : Safe(text));

    /// <summary>For a name in a list: made safe, and cut in the middle if very long, so that its end (the extension) shows.</summary>
    public static FuncValueConverter<string?, string?> NameConverter { get; } = new(text => text is null ? null : Name(text));

    // Only for locally formatted, multiline text. A remote name must always use Safe.
    public static string Lines(string text) => string.Join('\n', text.Split('\n').Select(Safe));

    public static string Safe(string text)
    {
        if (!text.Any(IsHidden))
        {
            return text;
        }

        return string.Create(text.Length, text, (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = IsHidden(source[i]) ? '\uFFFD' : source[i];
            }
        });
    }

    /// <summary>
    /// A name made safe, and cut in the middle when it is very long: a name padded out ("invoice.pdf", many spaces,
    /// ".exe") would otherwise show only its start, cut off at the window's edge.
    /// </summary>
    public static string Name(string name)
    {
        var safe = Safe(name);
        if (safe.Length <= LongestName)
        {
            return safe;
        }

        const int Tail = 30;

        return string.Concat(safe.AsSpan(0, LongestName - Tail - 1), "…", safe.AsSpan(safe.Length - Tail));
    }

    private static bool IsHidden(char c) => IsDirectionControl(c) || IsInvisible(c) || char.IsControl(c) || c is '\u2028' or '\u2029';

    /// <summary>
    /// Characters that show as nothing, so that two names that look the same can differ ("invoice.pdf" and one with a
    /// zero-width space in it): zero-width spaces, word joiners, the byte order mark, the soft hyphen, invisible
    /// operators. Joiners that scripts and emoji need (U+200C, U+200D) are left.
    /// </summary>
    private static bool IsInvisible(char c) =>
        c is '\u00AD' or '\u180E' or '\u200B' or (>= '\u2060' and <= '\u2064') or '\uFEFF';

    /// <summary>
    /// The Unicode controls that change the direction of the text around them (embeddings, overrides and isolates), and
    /// the direction marks.
    /// </summary>
    private static bool IsDirectionControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
