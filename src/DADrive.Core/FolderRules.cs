// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.RegularExpressions;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>
/// What a sync folder leaves out, written as a <c>.gitignore</c> is: one pattern to a line, read from the folder's top.
/// </summary>
/// <remarks>
/// <para>
/// As git reads them: a blank line and one that begins with <c>#</c> say nothing; <c>*</c> stands for any run of
/// characters within one name, <c>?</c> for one character, <c>[a-z]</c> for one of a set; a pattern that ends in a slash
/// is for folders only; one with a slash at its beginning or in its middle is a path from the top of the sync folder,
/// and any other may match a name at any depth; <c>**/</c> at the beginning stands for any folders, <c>/**</c> at the
/// end for all that is inside, <c>/**/</c> for no folder or several; a backslash takes the next character as it is; and
/// a pattern that begins with <c>!</c> takes back what an earlier one left out. The last pattern that matches an item
/// decides. What is in a folder that is left out is left out with it, whatever a later pattern says, as in git.
/// </para>
/// <para>
/// Names are compared as they are written (capitals and small letters differ), as git does on Linux.
/// </para>
/// </remarks>
internal sealed class FolderRules
{
    /// <summary>The most rules a folder takes, and the most characters of all of them and of one.</summary>
    internal const int MostRules = 100;

    internal const int MostCharacters = 4096;

    internal const int LongestRule = 1024;

    private readonly Rule[] _rules;

    private FolderRules(Rule[] rules) => _rules = rules;

    /// <summary>The rules as they are kept: each line as written, without the blank ones; null if they say nothing.</summary>
    /// <exception cref="ServiceException">A line that cannot be a pattern, or too many.</exception>
    internal static string? Normalize(string? text)
    {
        if (text is null)
        {
            return null;
        }

        if (text.Length > MostCharacters)
        {
            throw new ServiceException($"The rules for what is left out can hold up to {MostCharacters:N0} characters.");
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(Trimmed).Where(line => line.Length > 0).ToArray();
        var rules = lines.Select(Read).OfType<Rule>().ToArray();
        if (rules.Length > MostRules)
        {
            throw new ServiceException($"A sync folder takes at most {MostRules} rules for what is left out.");
        }

        return rules.Length == 0 ? null : string.Join('\n', lines);
    }

    /// <summary>The rules read; null if there are none.</summary>
    internal static FolderRules? Parse(string? text) =>
        Normalize(text) is { } valid && valid.Split('\n').Select(Read).OfType<Rule>().ToArray() is { Length: > 0 } rules ? new FolderRules(rules) : null;

    /// <summary>
    /// Whether an item is left out, by its own place alone: for whoever goes through a folder from its top and does not
    /// go into a folder that is left out (the sync engine, on both sides). Given the item's path from the top of the
    /// sync folder, with <c>/</c> between its parts, and whether it is a folder.
    /// </summary>
    internal static Func<string, bool, bool>? Compile(string? text) =>
        Parse(text) is { } rules ? (path, isFolder) => rules.Of(path, isFolder) is not null : null;

    internal bool HasPathRules => _rules.Any(rule => rule.FromTop);

    internal bool IsExcluded(string path, bool isFolder) => Excluding(path, isFolder) is not null;

    /// <summary>The rule that leaves an item out, by its own place alone; null if none does.</summary>
    internal string? Of(string path, bool isFolder)
    {
        string? by = null;
        var name = path[(path.LastIndexOf('/') + 1)..];
        foreach (var rule in _rules)
        {
            if ((!rule.FoldersOnly || isFolder) && rule.Matches(path, name))
            {
                by = rule.Takes ? rule.Text : null;
            }
        }

        return by;
    }

    /// <summary>
    /// The rule that leaves an item out, its own or that of a folder it is in; null if none does. For whoever is given
    /// an item's whole path and has not come to it from the top.
    /// </summary>
    internal string? Excluding(string path, bool isFolder)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            if (Of(path[..slash], isFolder: true) is { } above)
            {
                return above;
            }
        }

        return Of(path, isFolder);
    }

    /// <summary>A line without what git does not read of it: spaces at its end, unless the last is kept by a backslash.</summary>
    private static string Trimmed(string line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] == ' ')
        {
            // Pairs of backslashes quote each other. Only an unpaired one keeps the space.
            var before = end - 1;
            while (before > 0 && line[before - 1] == '\\') before--;
            if ((end - 1 - before) % 2 != 0) break;
            end--;
        }

        return line[..end].TrimStart(' ', '\t').Length == 0 ? string.Empty : line[..end];
    }

    private static Rule? Read(string line)
    {
        if (line.Length == 0 || line[0] == '#')
        {
            return null;
        }

        if (line.Length > LongestRule || line.Any(char.IsControl))
        {
            throw new ServiceException($"A rule for what is left out is one line of up to {LongestRule:N0} characters: {Shown(line)}");
        }

        var pattern = line;
        var takes = false;
        if (pattern[0] == '!')
        {
            takes = true;
            pattern = pattern[1..];
        }

        var foldersOnly = pattern.EndsWith('/') && !pattern.EndsWith("\\/", StringComparison.Ordinal);
        if (foldersOnly)
        {
            pattern = pattern[..^1];
        }

        // A slash at the beginning or in the middle: a path from the top of the sync folder.
        var fromTop = pattern.Contains('/');
        if (pattern.StartsWith('/'))
        {
            pattern = pattern[1..];
        }

        var parts = pattern.Split('/');
        if (pattern.Length == 0 || parts.Any(part => part is "" or "." or ".."))
        {
            throw new ServiceException($"This is not a pattern for what is left out (write it as in a .gitignore file, as a path from the top of the sync folder): {Shown(line)}");
        }

        try
        {
            return new Rule(line, !takes, foldersOnly, fromTop, pattern);
        }
        catch (RegexParseException)
        {
            throw new ServiceException($"Check the character set in this rule for what is left out. A range must run from low to high. {Shown(line)}");
        }
        catch (NotSupportedException)
        {
            throw new ServiceException($"This rule for what is left out is too complex. Simplify it and try again. {Shown(line)}");
        }
    }

    private static string Shown(string line) => line.Length <= 80 ? line : line[..80] + "…";

    /// <summary>One pattern, ready to be compared with.</summary>
    private sealed class Rule
    {
        internal bool FromTop { get; }
        private readonly string? _exactly;
        private readonly string? _ending;
        private readonly Regex? _pattern;

        public Rule(string text, bool takes, bool foldersOnly, bool fromTop, string pattern)
        {
            Text = text;
            Takes = takes;
            FoldersOnly = foldersOnly;
            FromTop = fromTop;

            // Most rules are a name, or a star and an ending: compared as text. Anything else is a regular expression,
            // of the kind that takes time in proportion to the text and no more, whatever the pattern.
            if (pattern.IndexOfAny(['*', '?', '[', '\\']) < 0)
            {
                _exactly = pattern;
            }
            else if (!fromTop && pattern.Length > 1 && pattern[0] == '*' && pattern.IndexOfAny(['*', '?', '[', '\\'], 1) < 0)
            {
                _ending = pattern[1..];
            }
            else
            {
                // A newline is an ordinary character in a Linux name, even at its end.
                _pattern = new Regex(@"\A" + Translated(pattern) + @"\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.Singleline);
            }
        }

        /// <summary>The line as it was written.</summary>
        public string Text { get; }

        /// <summary>Whether it leaves out what it matches; false for one that takes that back (<c>!</c>).</summary>
        public bool Takes { get; }

        public bool FoldersOnly { get; }

        /// <param name="path">The item's path from the top of the sync folder.</param>
        /// <param name="name">Its last part.</param>
        public bool Matches(string path, string name)
        {
            // Not from the top: a pattern for a name, at any depth.
            var subject = FromTop ? path : name;

            return _exactly is not null ? string.Equals(subject, _exactly, StringComparison.Ordinal)
                : _ending is not null ? subject.EndsWith(_ending, StringComparison.Ordinal)
                : _pattern!.IsMatch(subject);
        }

        private static string Translated(string pattern)
        {
            var regex = new StringBuilder();
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                switch (c)
                {
                    case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*'
                        && (i == 0 || pattern[i - 1] == '/') && (i + 2 == pattern.Length || pattern[i + 2] == '/'):
                        if (i + 2 == pattern.Length)
                        {
                            // "/**" at the end: all that is inside.
                            regex.Append(".*");
                            i++;
                        }
                        else
                        {
                            // "**/" at the beginning, or "/**/": no folder, or several.
                            regex.Append("(?:.*/)?");
                            i += 2;
                        }

                        break;

                    case '*':
                        regex.Append("[^/]*");
                        break;

                    case '?':
                        regex.Append("[^/]");
                        break;

                    case '[' when Set(pattern, i) is var (set, end) && set is not null:
                        regex.Append(set);
                        i = end;
                        break;

                    case '\\' when i + 1 < pattern.Length:
                        regex.Append(Regex.Escape(pattern[++i].ToString()));
                        break;

                    default:
                        regex.Append(Regex.Escape(c.ToString()));
                        break;
                }
            }

            return regex.ToString();
        }

        /// <summary>A set of characters (<c>[a-z]</c>, <c>[!abc]</c>) as a regular expression's, and where it ends; null if the bracket is not closed.</summary>
        private static (string? Set, int End) Set(string pattern, int start)
        {
            var i = start + 1;
            var not = i < pattern.Length && pattern[i] is '!' or '^';
            if (not)
            {
                i++;
            }

            var first = i;
            var set = new StringBuilder();
            for (; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == ']' && i > first)
                {
                    // Never a slash, whatever the set says: a name does not hold one.
                    return (not ? $"[^/{set}]" : $"[{set}-[/]]", i);
                }

                if (c == '\\' && i + 1 < pattern.Length)
                {
                    c = pattern[++i];
                }
                else if (c == '-' && i > first && i + 1 < pattern.Length && pattern[i + 1] != ']')
                {
                    set.Append('-');
                    continue;
                }

                set.Append(c is '\\' or ']' or '[' or '^' or '-' ? "\\" + c : c.ToString());
            }

            return (null, start);
        }
    }
}
