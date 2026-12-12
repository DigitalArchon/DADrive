// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DADrive.Core.Docs;

/// <summary>
/// A Proton Doc written out as Markdown, the way Proton's own "Download as Markdown" writes it: Lexical's
/// <c>$convertToMarkdownString</c> (lexical 0.53, packages/lexical-markdown) with the transformers Proton's editor
/// adds (WebClients, docs-editor: Utils/MarkdownTransformers.ts: a table with a divider after a header row and
/// <c>&lt;br/&gt;</c> for a line break in a cell, and a horizontal rule written <c>***</c>). It reads the document's
/// tree as the reader gives it (<see cref="DocsNative.Tree"/>), which is how Lexical's Yjs binding stores the
/// editor's nodes. tests/DADrive.Core.Tests/DocsFixtures holds documents written by Proton's editor libraries and
/// the Markdown Lexical makes of them, which this must make too.
/// </summary>
/// <remarks>
/// One difference, on purpose, where Proton's export leaves images out: a picture held in the document itself (a
/// <c>data:</c> address) is written <c>![alt](address)</c>, and a picture at an address on the web as a link to it,
/// <c>[Image: alt](address)</c>. Not as a picture: a Markdown reader fetches a picture's address as soon as the file
/// is opened, from a server anyone who can edit the document chose, which would learn when and from where the
/// exported file is read. A link is followed only on the reader's own word. (Such a picture was written as one
/// until the review of 12 December, finding 6.)
/// </remarks>
internal static partial class DocsMarkdown
{
    // Lexical's text formats (lexical, LexicalConstants.ts).
    private const int Bold = 1;
    private const int Italic = 2;
    private const int Strikethrough = 4;
    private const int Code = 16;
    private const int Highlight = 128;

    /// <summary>The text formats Markdown has a mark for, in the order Lexical's export applies them.</summary>
    private static readonly (int Format, string Tag)[] Marks = [(Bold, "**"), (Highlight, "=="), (Italic, "*"), (Strikethrough, "~~")];

    private const int ListIndent = 4;

    /// <summary>A table cell whose row is the table's header (Lexical's TableCellHeaderStates.ROW).</summary>
    private const int HeaderRow = 1;

    /// <summary>
    /// How deep the tree's JSON may go: the library nests elements 64 deep at most, and each level of them is a few
    /// levels of JSON.
    /// </summary>
    private const int MostJsonDepth = 256;

    /// <summary>The Markdown of a document's tree (the JSON <see cref="DocsNative.Tree"/> gives).</summary>
    public static string Write(ReadOnlySpan<byte> tree) => Write(tree.ToArray(), out _);

    /// <summary>
    /// The Markdown of a document's tree, read once: with how many updates the library still held back at the end
    /// (their predecessors never came), which the tree says beside its root.
    /// </summary>
    public static string Write(ReadOnlyMemory<byte> tree, out int held)
    {
        using var json = JsonDocument.Parse(tree, new JsonDocumentOptions { MaxDepth = MostJsonDepth });
        held = json.RootElement.TryGetProperty("held", out var h) && h.TryGetInt32(out var count) ? count : 0;
        var root = json.RootElement.GetProperty("root");

        return Export(Element.Read(root));
    }

    // --- The document's nodes, as Lexical has them.

    private abstract class Node
    {
        public required string Type { get; init; }

        public Element? Parent { get; set; }

        /// <summary>
        /// Where the node is among its parent's children, set as it is added (children are only ever added at the
        /// end). Looked up by searching the list, each run of text in a paragraph searched it twice: a paragraph of
        /// 20,000 runs took half a second to write (review of 12 December).
        /// </summary>
        public int Index { get; set; }

        public Node? Previous => Parent is { } parent && Index > 0 ? parent.Children[Index - 1] : null;

        public Node? Next => Parent is { } parent && Index < parent.Children.Count - 1 ? parent.Children[Index + 1] : null;

        public abstract string TextContent { get; }
    }

    private sealed class Element : Node
    {
        public Dictionary<string, JsonElement> Attributes { get; } = new(StringComparer.Ordinal);

        public List<Node> Children { get; } = [];

        /// <summary>Lexical's inline elements: those that sit in a run of text rather than stand as blocks.</summary>
        public bool IsInline => Type is "link" or "autolink" or "comment-thread-mark" or "proton-node" or "mark";

        public override string TextContent
        {
            get
            {
                // ElementNode.getTextContent: a block's text, with an empty line between it and the next.
                var text = new StringBuilder();
                for (var i = 0; i < Children.Count; i++)
                {
                    var child = Children[i];
                    text.Append(child.TextContent);
                    if (child is Element { IsInline: false } && i != Children.Count - 1)
                    {
                        text.Append("\n\n");
                    }
                }

                return text.ToString();
            }
        }

        public string? Text(string name) => Attributes.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        public long? Number(string name) => Attributes.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? (long)number : null;

        public bool Flag(string name) => Attributes.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

        /// <summary>A value of the node's state (Lexical's NodeState, stored as a map under <c>__state</c>).</summary>
        public string? State(string name) => StateOf(Attributes, name);

        /// <summary>An element of the tree (an XmlText), its runs of text and embedded nodes read into Lexical's nodes.</summary>
        public static Element Read(JsonElement json, string? type = null)
        {
            var element = new Element { Type = type ?? "root" };
            if (json.TryGetProperty("a", out var attributes) && attributes.ValueKind == JsonValueKind.Object)
            {
                foreach (var attribute in attributes.EnumerateObject())
                {
                    element.Attributes[attribute.Name] = attribute.Value;
                }
            }

            if (!json.TryGetProperty("c", out var children) || children.ValueKind != JsonValueKind.Array)
            {
                return element;
            }

            // A text node is a map of its properties followed by its characters; a line break, a map alone.
            TextNode? text = null;
            foreach (var child in children.EnumerateArray())
            {
                var kind = child.TryGetProperty("k", out var k) ? k.GetString() : null;
                switch (kind)
                {
                    case "s":
                        var characters = child.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                        if (text is null)
                        {
                            text = new TextNode { Type = "text", Format = 0 };
                            element.Add(text);
                        }

                        text.Text.Append(characters);
                        break;
                    case "map":
                        text = null;
                        var properties = child.TryGetProperty("v", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
                        var mapType = properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("__type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                        if (mapType == "linebreak")
                        {
                            element.Add(new LineBreak { Type = mapType, HardBreak = properties.ValueKind == JsonValueKind.Object ? StateOf(properties.EnumerateObject().ToDictionary(o => o.Name, o => o.Value), "mdHardLineBreak") ?? "" : "" });
                        }
                        else
                        {
                            var format = properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("__format", out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetDouble(out var number) && double.IsFinite(number) ? (int)number : 0;
                            text = new TextNode { Type = mapType.Length > 0 ? mapType : "text", Format = format };
                            element.Add(text);
                        }

                        break;
                    case "text":
                        text = null;
                        var childType = child.TryGetProperty("a", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("__type", out var ct) && ct.ValueKind == JsonValueKind.String ? ct.GetString() ?? "" : "";
                        element.Add(Read(child, childType));
                        break;
                    case "elem":
                        text = null;
                        element.Add(Decorator.Read(child));
                        break;
                    default:
                        text = null;
                        break;
                }
            }

            return element;
        }

        private void Add(Node node)
        {
            node.Parent = this;
            node.Index = Children.Count;
            Children.Add(node);
        }
    }

    private sealed class TextNode : Node
    {
        public required int Format { get; init; }

        public StringBuilder Text { get; } = new();

        public override string TextContent => Text.ToString();

        public bool Has(int format) => (Format & format) != 0;
    }

    private sealed class LineBreak : Node
    {
        public required string HardBreak { get; init; }

        public override string TextContent => "\n";
    }

    /// <summary>A node Lexical draws itself rather than as text: a horizontal rule, an image, a page break.</summary>
    private sealed class Decorator : Node
    {
        public Dictionary<string, JsonElement> Attributes { get; } = new(StringComparer.Ordinal);

        public override string TextContent => Type switch
        {
            // Their getTextContent: Lexical's HorizontalRuleNode and Proton's PageBreakNode are a line; the rest nothing.
            "horizontalrule" or "page-break" or "pagebreak" => "\n",
            _ => "",
        };

        public static Decorator Read(JsonElement json)
        {
            var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (json.TryGetProperty("a", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                foreach (var attribute in a.EnumerateObject())
                {
                    attributes[attribute.Name] = attribute.Value;
                }
            }

            var type = attributes.TryGetValue("__type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            var decorator = new Decorator { Type = type };
            foreach (var (name, value) in attributes)
            {
                decorator.Attributes[name] = value;
            }

            return decorator;
        }

        public string? Text(string name) => Attributes.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? StateOf(Dictionary<string, JsonElement> attributes, string name) =>
        attributes.TryGetValue("__state", out var state) && state.ValueKind == JsonValueKind.Object
        && state.TryGetProperty("v", out var values) && values.ValueKind == JsonValueKind.Object
        && values.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // --- Lexical's export (createMarkdownExport, not keeping new lines as they are: Proton's way).

    /// <summary>The Markdown of a node's children: the document's, or a table cell's.</summary>
    private static string Export(Element container)
    {
        var output = new List<string>();
        var children = container.Children;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (TopLevel(child) is { } result)
            {
                // Blocks of text a blank line apart, an empty paragraph a line of its own.
                output.Add(i > 0 && !IsEmptyParagraph(child) && !IsEmptyParagraph(children[i - 1]) ? "\n" + result : result);
            }
        }

        return string.Join('\n', output);
    }

    private static string? TopLevel(Node node)
    {
        if (node is Element element)
        {
            switch (element.Type)
            {
                case "code":
                    return CodeBlock(element);
                case "table":
                    return Table(element);
                case "list" or "custom-list":
                    return List(element, 0);
                case "heading":
                    var level = element.Text("__tag") is { Length: 2 } tag && tag[0] == 'h' && tag[1] is >= '1' and <= '6' ? tag[1] - '0' : 1;
                    return new string('#', level) + " " + Children(element);
                case "quote":
                    return string.Join('\n', Children(element).Split('\n').Select(line => "> " + line));
            }

            return Children(element);
        }

        return node switch
        {
            Decorator { Type: "horizontalrule" } => "***",
            Decorator image when Image(image) is { } written => written,
            Decorator decorator => decorator.TextContent,
            _ => null,
        };
    }

    private static string CodeBlock(Element code)
    {
        var text = code.TextContent;
        var fence = code.State("mdCodeFence") is { } kept && FenceOnly().IsMatch(kept) ? kept : "```";
        if (text.Contains(fence, StringComparison.Ordinal))
        {
            var longest = Backticks().Matches(text).Select(run => run.Length).DefaultIfEmpty(0).Max();
            if (longest > 0)
            {
                fence = new string('`', longest + 1);
            }
        }

        var language = code.Text("__language") ?? "";
        var meta = language.Length > 0 ? code.State("mdCodeMeta") ?? "" : "";

        return fence + language + (meta.Length > 0 ? " " + meta : "") + (text.Length > 0 ? "\n" + text : "") + "\n" + fence;
    }

    private static string Table(Element table)
    {
        var output = new List<string>();
        foreach (var row in table.Children.OfType<Element>().Where(row => row.Type == "tablerow"))
        {
            var cells = new List<string>();
            var isHeaderRow = false;
            foreach (var cell in row.Children.OfType<Element>().Where(cell => cell.Type == "tablecell"))
            {
                cells.Add(Export(cell).Replace("\n", "<br/>", StringComparison.Ordinal));
                isHeaderRow |= cell.Number("__headerState") == HeaderRow;
            }

            output.Add($"| {string.Join(" | ", cells)} |");
            if (isHeaderRow)
            {
                output.Add($"| {string.Join(" | ", cells.Select(_ => "---"))} |");
            }
        }

        return string.Join('\n', output);
    }

    private static string List(Element list, int depth)
    {
        var output = new List<string>();
        var index = 0;
        var listType = list.Text("__listType") ?? "bullet";
        var marker = list.State("mdListMarker") is "-" or "*" or "+" ? list.State("mdListMarker")! : "-";
        var start = list.Number("__start") ?? 1;
        foreach (var item in list.Children.OfType<Element>().Where(item => item.Type == "listitem"))
        {
            if (item.Children is [Element { Type: "list" or "custom-list" } nested])
            {
                var nestedResult = List(nested, depth + 1);
                if (nestedResult.Length > 0)
                {
                    output.Add(nestedResult);
                }

                continue;
            }

            var indent = new string(' ', depth * ListIndent);
            var prefix = listType switch
            {
                "number" => string.Create(CultureInfo.InvariantCulture, $"{start + index}. "),
                "check" => $"{marker} [{(item.Flag("__checked") ? 'x' : ' ')}] ",
                _ => marker + " ",
            };
            var text = Children(item);
            if (listType != "number")
            {
                text = NumberedLookalike().Replace(text, "$1\\$2", 1);
            }

            output.Add(indent + prefix + text);
            index++;
        }

        return string.Join('\n', output);
    }

    /// <summary>An element's children as text with its marks ($exportChildren).</summary>
    private static string Children(Element element, List<(int Format, string Tag)>? unclosed = null, List<(int Format, string Tag)>? unclosable = null)
    {
        unclosed ??= [];
        unclosable ??= [];
        var output = new StringBuilder();
        foreach (var child in element.Children)
        {
            switch (child)
            {
                case Element { Type: "link" } link:
                    output.Append(Link(link, Children(link, unclosed, [.. unclosable, .. unclosed])));
                    break;
                case LineBreak lineBreak:
                    output.Append(lineBreak.HardBreak).Append('\n');
                    break;
                case TextNode text:
                    output.Append(TextFormat(text, text.TextContent, unclosed, unclosable));
                    break;
                case Element inner:
                    output.Append(Children(inner, unclosed, unclosable));
                    break;
                case Decorator decorator:
                    output.Append(Image(decorator) ?? decorator.TextContent);
                    break;
            }
        }

        return output.ToString();
    }

    private static string Link(Element link, string text)
    {
        var rawUrl = link.Text("__url") ?? "";
        var title = link.Text("__title");
        if (title is not null)
        {
            title = CharacterReference().Replace(title, "&#38;").Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        }

        var escaped = CharacterReference().Replace(rawUrl, "&#38;");
        var url = rawUrl.Length == 0 || rawUrl.Any(IsJavaScriptSpace)
            ? "<" + PointyEscapes().Replace(escaped, "\\$1").Replace("\r", "&#13;", StringComparison.Ordinal).Replace("\n", "&#10;", StringComparison.Ordinal) + ">"
            : LeadingAngle().Replace(RawEscapes().Replace(escaped, "\\$1"), "\\<", 1);

        return string.IsNullOrEmpty(title) ? $"[{text}]({url})" : $"[{text}]({url} \"{title}\")";
    }

    /// <summary>
    /// An image as Markdown: a picture held in its own address as a picture, one at an address on the web as a link to
    /// it (see the class's remarks); null for any other address.
    /// </summary>
    private static string? Image(Decorator decorator)
    {
        if (decorator.Type != "image" || decorator.Text("__src") is not { } source)
        {
            return null;
        }

        var held = source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
        if (!held && !source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (source.Any(c => IsJavaScriptSpace(c) || c is '(' or ')' or '<' or '>'))
        {
            return null;
        }

        var alt = Escape(decorator.Text("__altText") ?? "");

        return held ? $"![{alt}]({source})" : alt.Length == 0 ? $"[Image]({source})" : $"[Image: {alt}]({source})";
    }

    /// <summary>A run of text with its marks (Lexical's exportTextFormat), opening and closing them across runs.</summary>
    private static string TextFormat(TextNode node, string textContent, List<(int Format, string Tag)> unclosed, List<(int Format, string Tag)> unclosable)
    {
        var isCode = node.Has(Code);
        var output = isCode ? textContent : Escape(textContent);
        string leading, trimmed, trailing;
        bool whitespaceOnly;
        if (isCode)
        {
            var longest = BacktickRuns().Matches(textContent).Select(run => run.Length).DefaultIfEmpty(0).Max();
            var fence = new string('`', longest + 1);
            var padded = textContent.Length == 0 || textContent.Contains('`', StringComparison.Ordinal)
                || (IsJavaScriptSpace(textContent[0]) && IsJavaScriptSpace(textContent[^1]))
                ? $" {textContent} "
                : textContent;
            (leading, trimmed, trailing, whitespaceOnly) = ("", fence + padded + fence, "", false);
        }
        else
        {
            var start = 0;
            while (start < output.Length && IsJavaScriptSpace(output[start]))
            {
                start++;
            }

            var end = output.Length;
            while (end > start && IsJavaScriptSpace(output[end - 1]))
            {
                end--;
            }

            (leading, trimmed, trailing) = (output[..start], output[start..end], output[end..]);
            whitespaceOnly = trimmed.Length == 0;
        }

        var opening = new StringBuilder();
        var closingBefore = new StringBuilder();
        var closingAfter = new StringBuilder();
        var previous = node.Previous as TextNode;
        var next = node.Next as TextNode;
        foreach (var (format, tag) in Marks)
        {
            if (!whitespaceOnly && CheckHasFormat(node, format) && (!CheckHasFormat(previous, format) || !unclosed.Any(open => open.Tag == tag)))
            {
                unclosed.Add((format, tag));
                opening.Append(tag);
            }
        }

        for (var i = 0; i < unclosed.Count; i++)
        {
            var nodeHas = node.Has(unclosed[i].Format);
            var nextHas = next?.Has(unclosed[i].Format) == true;
            if (nodeHas && nextHas)
            {
                continue;
            }

            var unhandled = new List<(int Format, string Tag)>(unclosed);
            while (unhandled.Count > i)
            {
                var tag = unhandled[^1];
                unhandled.RemoveAt(unhandled.Count - 1);
                if (unclosable.Any(other => other.Tag == tag.Tag))
                {
                    continue;
                }

                if (!nodeHas)
                {
                    closingBefore.Append(tag.Tag);
                }
                else if (!nextHas)
                {
                    closingAfter.Append(tag.Tag);
                }

                unclosed.RemoveAt(unclosed.Count - 1);
            }

            break;
        }

        if (whitespaceOnly && !isCode)
        {
            return closingBefore + output;
        }

        return string.Concat(closingBefore.ToString(), leading, opening.ToString(), trimmed, closingAfter.ToString(), trailing);
    }

    private static bool CheckHasFormat(TextNode? node, int format) =>
        node is not null && node.Has(format) && (format == Code || !node.TextContent.All(IsJavaScriptSpace));

    /// <summary>
    /// Lexical's escaping of plain text: <c>* _ ` ~ \</c> with a backslash; <c>[ ]</c>, a <c>&lt;</c> before anything
    /// but a space, and a <c>&amp;</c> that could start a reference as numeric references.
    /// </summary>
    private static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var atEnd = i == text.Length - 1;
            switch (c)
            {
                case '*' or '_' or '`' or '~' or '\\':
                    escaped.Append('\\').Append(c);
                    break;
                case '[' or ']':
                case '<' when atEnd || !IsJavaScriptSpace(text[i + 1]):
                case '&' when atEnd || text[i + 1] == '#':
                    escaped.Append("&#").Append(((int)c).ToString(CultureInfo.InvariantCulture)).Append(';');
                    break;
                default:
                    escaped.Append(c);
                    break;
            }
        }

        return escaped.ToString();
    }

    private static bool IsEmptyParagraph(Node node) =>
        node is Element { Type: "paragraph" } paragraph
        && (paragraph.Children.Count == 0
            || (paragraph.Children is [TextNode only] && only.TextContent.Length <= 3 && only.TextContent.All(IsJavaScriptSpace)));

    /// <summary>JavaScript's <c>\s</c>, which Lexical's patterns use (not quite .NET's).</summary>
    private static bool IsJavaScriptSpace(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00a0' or '\u1680' or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff'
        || c is >= '\u2000' and <= '\u200a';

    [GeneratedRegex("^`{3,}\\z")]
    private static partial Regex FenceOnly();

    [GeneratedRegex("`{3,}")]
    private static partial Regex Backticks();

    [GeneratedRegex("`+")]
    private static partial Regex BacktickRuns();

    /// <summary>A list item's text that would read as a numbered item: its dot escaped.</summary>
    [GeneratedRegex(@"^([\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff]{0,3}[0-9]+)(\.[\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff])")]
    private static partial Regex NumberedLookalike();

    /// <summary>An <c>&amp;</c> that starts a character reference.</summary>
    [GeneratedRegex("&(?=#[0-9]+;|#[Xx][0-9A-Fa-f]+;|[A-Za-z][0-9A-Za-z]*;)")]
    private static partial Regex CharacterReference();

    [GeneratedRegex(@"([\\<>])")]
    private static partial Regex PointyEscapes();

    [GeneratedRegex(@"([\\()])")]
    private static partial Regex RawEscapes();

    [GeneratedRegex("^<")]
    private static partial Regex LeadingAngle();
}
