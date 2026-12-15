// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Enumeration;
using DADrive.Ipc;

namespace DADrive.Core;

internal static class FolderRules
{
    internal static string? Normalize(string? text)
    {
        if (text is null) return null;
        if (text.Length > 4096) throw new ServiceException("Exclusions can contain up to 4096 characters.");
        var rules = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        if (rules.Length > 100) throw new ServiceException("Use at most 100 exclusion rules.");
        foreach (var rule in rules)
        {
            var name = Pattern(rule);
            if (name is "" or "." or ".." || name.Length > 255 || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl))
                throw new ServiceException("Use one name or pattern per line. A slash is allowed only at the start or end.");
        }
        return rules.Length == 0 ? null : string.Join('\n', rules);
    }

    private static string Pattern(string rule)
    {
        var name = rule.StartsWith('/') ? rule[1..] : rule;
        return name.EndsWith('/') ? name[..^1] : name;
    }

    internal static Func<string, bool, bool, bool>? Compile(string? text)
    {
        if (Normalize(text) is not { } valid) return null;
        var rules = valid.Split('\n').Select(r => (Pattern: Pattern(r), Root: r.StartsWith('/'), Folder: r.EndsWith('/'))).ToArray();
        return (name, folder, root) =>
        {
            foreach (var rule in rules)
                if ((!rule.Root || root) && (!rule.Folder || folder) &&
                    FileSystemName.MatchesSimpleExpression(rule.Pattern, name, ignoreCase: false)) return true;
            return false;
        };
    }
}
