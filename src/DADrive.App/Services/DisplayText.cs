// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Data.Converters;

namespace DADrive.App.Services;

/// <summary>
/// Names of files and folders (and text with names in it) made safe to show. A name is chosen by whoever made the item,
/// and on the Drive the server can show any name it has. A name with an invisible right-to-left override in it is shown
/// partly backwards, so that a program named "invoice", the override, then "fdp.exe" reads as "invoiceexe.pdf". Each
/// such control is shown as the replacement character instead. Only the display changes: the item keeps its real name.
/// </summary>
public static class DisplayText
{
    /// <summary>For views: <c>{Binding Name, Converter={x:Static services:DisplayText.Converter}}</c>.</summary>
    public static FuncValueConverter<string?, string?> Converter { get; } = new(text => text is null ? null : Safe(text));

    public static string Safe(string text)
    {
        if (!text.Any(IsDirectionControl))
        {
            return text;
        }

        return string.Create(text.Length, text, (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = IsDirectionControl(source[i]) ? '\uFFFD' : source[i];
            }
        });
    }

    /// <summary>
    /// The Unicode controls that change the direction of the text around them (embeddings, overrides and isolates), and
    /// the direction marks.
    /// </summary>
    private static bool IsDirectionControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
