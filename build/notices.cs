// SPDX-License-Identifier: GPL-3.0-or-later
//
// Writes the third-party notices shipped in the AppImage: every package published into the app and the sync service
// (from their .deps.json files, the .NET runtime included), and every Rust crate built into the crypto library (from
// `cargo metadata`, following normal dependencies only, so only code that ships), each with its licence, copyright and
// home, and the licence and notice files it carries. A text that several carry (the Apache licence, say) is written out
// once and referred to by number. The same inputs always give the same file. Run by build/build-appimage.sh:
//
//   dotnet run build/notices.cs -- <output> <cargo metadata JSON>[,<cargo metadata JSON>...] <NuGet packages folder> <deps.json>...
//
// Several Rust libraries' metadata are given separated by commas (Proton's crypto library, DA Drive's reader of Proton
// Docs). A library of DA Drive's own (GPL-3.0-or-later, as DA Drive) is not a third party's: its crates are listed, not it.

// Run as it is, not compiled ahead of time (a program run this way is by default, and would download the compiler's
// packages, which no lock file pins); it uses no packages at all, so it restores nothing.
#:property PublishAot=false
#:property NuGetAudit=false

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

var output = args[0];
var cargoMetadata = args[1].Split(',', StringSplitOptions.RemoveEmptyEntries);
var packagesRoot = args[2];
var depsFiles = args[3..];

var texts = new List<(string Hash, string Text)>();
var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
var withFonts = new List<(string Id, string Version, string Folder)>();

// --- .NET packages, from what was published.
foreach (var deps in depsFiles)
{
    using var document = JsonDocument.Parse(File.ReadAllText(deps));
    foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject())
    {
        var type = library.Value.GetProperty("type").GetString();
        if (type is not ("package" or "runtimepack"))
        {
            continue;
        }

        var (id, version) = Split(library.Name);
        id = id.StartsWith("runtimepack.", StringComparison.Ordinal) ? id["runtimepack.".Length..] : id;
        var folder = Path.Combine(packagesRoot, id.ToLowerInvariant(), version);
        if (!Directory.Exists(folder))
        {
            throw new InvalidOperationException($"package {id} {version} is not in {packagesRoot}");
        }

        var nuspec = XDocument.Load(Directory.GetFiles(folder, "*.nuspec").Single());
        string? Field(string name) => nuspec.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
        var licence = Field("license") is { Length: > 0 } expression ? expression : Field("licenseUrl") ?? "not stated";

        // Proton's own packages, packed locally from its sources (build/build-upstream.sh), state none: their licences
        // are shipped beside this file.
        if (id.StartsWith("Proton.", StringComparison.Ordinal) && licence == "not stated")
        {
            entries.TryAdd($"NuGet {id} {version}", $"{id} {version} (built from Proton's sources)\n  Licence: MIT, Proton AG: see sdk/ and dotnet-crypto/ beside this file\n");
            continue;
        }

        entries.TryAdd($"NuGet {id} {version}", Entry($"{id} {version} (NuGet)", licence, Field("copyright"), Field("projectUrl"), LicenceFiles(folder), licence));
        withFonts.Add((id, version, folder));
    }
}

// --- Code of others in DA Drive's own sources, by what it follows. kosidhar/proton-drive-linux states MIT with this
// copyright: DA Drive's mount follows its list of background readers, its way of telling file managers of changes made
// behind a mount, and its naming of GNOME's failed thumbnails (src/dadrive-mount, src/DADrive.Core/OnDemand).
entries.TryAdd(
    "Source kosidhar/proton-drive-linux",
    "kosidhar/proton-drive-linux (parts of the mount of folders with files on demand follow it)\n  Licence: MIT\n  Copyright (c) 2026 Gautam Chauhan\n  https://github.com/kosidhar/proton-drive-linux\n  Text: the standard MIT text, at the end\n");

// Lexical states MIT with this copyright: DA Drive's Markdown export of Proton Docs follows its Markdown export
// ($convertToMarkdownString, packages/lexical-markdown; src/DADrive.Core/Docs/DocsMarkdown.cs).
entries.TryAdd(
    "Source facebook/lexical",
    "Lexical (the Markdown export of Proton Docs follows its Markdown export)\n  Licence: MIT\n  Copyright (c) Meta Platforms, Inc. and affiliates.\n  https://github.com/facebook/lexical\n  Text: the standard MIT text, at the end\n");

// --- Rust crates, from each library's dependency graph.
foreach (var cargoFile in cargoMetadata)
{
using (var metadata = JsonDocument.Parse(File.ReadAllText(cargoFile)))
{
    var root = metadata.RootElement;
    var packages = root.GetProperty("packages").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetString()!);
    var nodes = root.GetProperty("resolve").GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);
    var start = root.GetProperty("resolve").GetProperty("root").GetString()!;
    var shipped = new HashSet<string>(StringComparer.Ordinal);
    var queue = new Queue<string>([start]);
    while (queue.TryDequeue(out var id))
    {
        if (!shipped.Add(id))
        {
            continue;
        }

        foreach (var dep in nodes[id].GetProperty("deps").EnumerateArray())
        {
            // Normal dependencies are built into the library; build scripts and dev dependencies are not.
            if (dep.GetProperty("dep_kinds").EnumerateArray().Any(k => k.GetProperty("kind").ValueKind == JsonValueKind.Null))
            {
                queue.Enqueue(dep.GetProperty("pkg").GetString()!);
            }
        }
    }

    foreach (var id in shipped)
    {
        var package = packages[id];
        string? Text(string name) => package.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var name = Text("name")!;
        var version = Text("version")!;
        var folder = Path.GetDirectoryName(Text("manifest_path")!)!;
        var authors = package.GetProperty("authors").EnumerateArray().Select(a => a.GetString()).ToList();
        var licence = Text("license") ?? (Text("license_file") is { } file ? $"see {file}" : "not stated");
        if (name.StartsWith("dadrive-", StringComparison.Ordinal))
        {
            // DA Drive's own.
            continue;
        }

        entries.TryAdd($"Rust {name} {version}", Entry($"{name} {version} (Rust crate)", licence, authors.Count > 0 ? string.Join(", ", authors) : null, Text("repository"), LicenceFiles(folder), licence));
    }
}
}

// --- Fonts built into the packages' DLLs (once the crates have given the Apache text some of them refer to).
foreach (var (id, version, folder) in withFonts)
{
    AddEmbeddedFonts(id, version, folder);
}

var result = new StringBuilder();
result.Append("""
    Third-party notices for DA Drive

    DA Drive is free software under the GNU General Public License, version 3 or later (see LICENSE). It is built on
    the code listed here, each under its own licence. Proton's own code (the Windows sync engine and app logic, the
    Drive SDK and Proton.Cryptography) has its licences beside this file, under windows-drive/, sdk/ and dotnet-crypto/.

    Each entry gives the licence as the component states it, its copyright or authors, its home, and the numbers of
    the licence and notice texts it carries, which follow the list.


    """);
foreach (var entry in entries.Values)
{
    result.Append(entry).Append('\n');
}

result.Append("\n\nLicence and notice texts\n========================\n");
for (var i = 0; i < texts.Count; i++)
{
    result.Append($"\n[{i + 1}]\n").Append(texts[i].Text.TrimEnd()).Append('\n');
}

result.Append($"\n[standard MIT text, for components that state \"MIT\" and carry no text of their own]\n{Mit}\n");
result.Append($"\n[standard BSD 3-Clause text, for components that state \"BSD-3-Clause\" and carry no text of their own]\n{Bsd3}\n");
File.WriteAllText(output, result.ToString().ReplaceLineEndings("\n"));

string Entry(string title, string licence, string? copyright, string? home, List<int> carried, string expression)
{
    var lines = new StringBuilder($"{title}\n  Licence: {licence}\n");
    if (!string.IsNullOrWhiteSpace(copyright))
    {
        lines.Append($"  Copyright: {copyright.ReplaceLineEndings(" ")}\n");
    }

    if (!string.IsNullOrWhiteSpace(home))
    {
        lines.Append($"  Home: {home}\n");
    }

    lines.Append(carried.Count > 0
        ? $"  Texts: {string.Join(", ", carried.Select(n => $"[{n}]"))}\n"
        : expression switch
        {
            _ when expression.Contains("MIT", StringComparison.Ordinal) => "  Text: the standard MIT text, at the end\n",
            "BSD-3-Clause" => "  Text: the standard BSD 3-Clause text, at the end\n",
            "Apache-2.0" => $"  Text: [{ApacheText()}]\n",
            _ when expression.StartsWith("http", StringComparison.Ordinal) => $"  Text: {expression}\n",
            _ => $"  Text: https://spdx.org/licenses/{expression}.html\n",
        });

    return lines.ToString();
}

// Fonts built into a package's DLLs come under their own licences, not the package's, and the package carries neither
// (public beta review of 7 December: Inter, under the SIL Open Font License, was listed only as Avalonia's MIT). Each
// is listed with the copyright its own name table gives, checked against the DLL, and the full text of its licence. A
// DLL with a font in it that is not known here stops the build, to be looked at and added.
void AddEmbeddedFonts(string id, string version, string folder)
{
    var lib = Path.Combine(folder, "lib");
    if (!Directory.Exists(lib))
    {
        return;
    }

    foreach (var dll in Directory.GetFiles(lib, "*.dll", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
        var bytes = File.ReadAllBytes(dll);
        if (!System.Text.RegularExpressions.Regex.IsMatch(Encoding.Latin1.GetString(bytes), @"\.(ttf|otf|ttc|woff2?)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            continue;
        }

        var name = Path.GetFileName(dll);
        var font = EmbeddedFonts.FirstOrDefault(f => f.Package == id && f.Dll == name)
            ?? throw new InvalidOperationException($"{id} {version}: {name} has a font built in that build/notices.cs does not know; find its licence and add it to EmbeddedFonts");

        // The copyright as the font's name table has it (UTF-16, big-endian): a font changed by an update fails here.
        if (bytes.AsSpan().IndexOf(Encoding.BigEndianUnicode.GetBytes(font.Copyright)) < 0)
        {
            throw new InvalidOperationException($"{id} {version}: the font in {name} no longer says \"{font.Copyright}\"; check its licence and update EmbeddedFonts");
        }

        var licenceText = font.Licence switch
        {
            "OFL-1.1" => Number(Ofl),
            "Apache-2.0" => ApacheText(),
            _ => throw new InvalidOperationException($"no text for {font.Licence}"),
        };
        entries.TryAdd($"NuGet {id} {version} font {font.Title}", Entry($"{font.Title} (font built into {name}, {id} {version})", font.Licence, font.Copyright, font.Home, [licenceText], font.Licence));
    }
}

// The number of a text, written out once.
int Number(string text)
{
    text = text.ReplaceLineEndings("\n");
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    var index = texts.FindIndex(t => t.Hash == hash);
    if (index < 0)
    {
        texts.Add((hash, text));
        index = texts.Count - 1;
    }

    return index + 1;
}

// The number of a carried text that is the Apache License 2.0 itself; one is always among the crates' texts. One that
// is that licence alone, rather than a file of notices that has it somewhere inside (SkiaSharp's, say).
int ApacheText()
{
    bool IsApache(string text) => text.Contains("Apache License", StringComparison.Ordinal) && text.Contains("Version 2.0, January 2004", StringComparison.Ordinal)
        && text.Contains("TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION", StringComparison.Ordinal);
    var index = texts.FindIndex(t => IsApache(t.Text) && t.Text.TrimStart().StartsWith("Apache License", StringComparison.Ordinal));
    index = index >= 0 ? index : texts.FindIndex(t => IsApache(t.Text));

    return index >= 0 ? index + 1 : throw new InvalidOperationException("no Apache License 2.0 text among those carried");
}

// The licence and notice files a package or crate carries at its top, each text numbered once.
List<int> LicenceFiles(string folder)
{
    var numbers = new List<int>();
    foreach (var file in Directory.GetFiles(folder).OrderBy(f => f, StringComparer.Ordinal))
    {
        var name = Path.GetFileName(file).ToUpperInvariant();
        if (!(name.StartsWith("LICENSE", StringComparison.Ordinal) || name.StartsWith("LICENCE", StringComparison.Ordinal)
            || name.StartsWith("COPYING", StringComparison.Ordinal) || name.StartsWith("NOTICE", StringComparison.Ordinal)
            || name.StartsWith("THIRD-PARTY-NOTICES", StringComparison.Ordinal) || name.StartsWith("COPYRIGHT", StringComparison.Ordinal)))
        {
            continue;
        }

        numbers.Add(Number(File.ReadAllText(file)));
    }

    return numbers;
}

static (string Id, string Version) Split(string library)
{
    var slash = library.LastIndexOf('/');

    return (library[..slash], library[(slash + 1)..]);
}

/// <summary>A font built into a package's DLL, with the copyright its name table gives and its own licence.</summary>
internal sealed record EmbeddedFont(string Package, string Dll, string Title, string Licence, string Copyright, string Home);

public static partial class Program
{
    private static readonly EmbeddedFont[] EmbeddedFonts =
    [
        new("Avalonia.Fonts.Inter", "Avalonia.Fonts.Inter.dll", "Inter 3.019 typeface", "OFL-1.1", "Copyright 2020 The Inter Project Authors (https://github.com/rsms/inter)", "https://github.com/rsms/inter"),
        new("Avalonia", "Avalonia.Dialogs.dll", "Roboto Light 2.137 typeface", "Apache-2.0", "Copyright 2011 Google Inc. All Rights Reserved.", "https://github.com/googlefonts/roboto"),
    ];

    // The SIL Open Font License 1.1, as published (https://openfontlicense.org/open-font-license-official-text/).
    private const string Ofl = """
        SIL OPEN FONT LICENSE

        Version 1.1 - 26 February 2007

        PREAMBLE

        The goals of the Open Font License (OFL) are to stimulate worldwide development of collaborative font projects, to support the font creation efforts of academic and linguistic communities, and to provide a free and open framework in which fonts may be shared and improved in partnership with others.

        The OFL allows the licensed fonts to be used, studied, modified and redistributed freely as long as they are not sold by themselves. The fonts, including any derivative works, can be bundled, embedded, redistributed and/or sold with any software provided that any reserved names are not used by derivative works. The fonts and derivatives, however, cannot be released under any other type of license. The requirement for fonts to remain under this license does not apply to any document created using the fonts or their derivatives.

        DEFINITIONS

        "Font Software" refers to the set of files released by the Copyright Holder(s) under this license and clearly marked as such. This may include source files, build scripts and documentation.

        "Reserved Font Name" refers to any names specified as such after the copyright statement(s).

        "Original Version" refers to the collection of Font Software components as distributed by the Copyright Holder(s).

        "Modified Version" refers to any derivative made by adding to, deleting, or substituting — in part or in whole — any of the components of the Original Version, by changing formats or by porting the Font Software to a new environment.

        "Author" refers to any designer, engineer, programmer, technical writer or other person who contributed to the Font Software.

        PERMISSION & CONDITIONS

        Permission is hereby granted, free of charge, to any person obtaining a copy of the Font Software, to use, study, copy, merge, embed, modify, redistribute, and sell modified and unmodified copies of the Font Software, subject to the following conditions:

        1) Neither the Font Software nor any of its individual components, in Original or Modified Versions, may be sold by itself.

        2) Original or Modified Versions of the Font Software may be bundled, redistributed and/or sold with any software, provided that each copy contains the above copyright notice and this license. These can be included either as stand-alone text files, human-readable headers or in the appropriate machine-readable metadata fields within text or binary files as long as those fields can be easily viewed by the user.

        3) No Modified Version of the Font Software may use the Reserved Font Name(s) unless explicit written permission is granted by the corresponding Copyright Holder. This restriction only applies to the primary font name as presented to the users.

        4) The name(s) of the Copyright Holder(s) or the Author(s) of the Font Software shall not be used to promote, endorse or advertise any Modified Version, except to acknowledge the contribution(s) of the Copyright Holder(s) and the Author(s) or with their explicit written permission.

        5) The Font Software, modified or unmodified, in part or in whole, must be distributed entirely under this license, and must not be distributed under any other license. The requirement for fonts to remain under this license does not apply to any document created using the Font Software.

        TERMINATION

        This license becomes null and void if any of the above conditions are not met.

        DISCLAIMER

        THE FONT SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO ANY WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF COPYRIGHT, PATENT, TRADEMARK, OR OTHER RIGHT. IN NO EVENT SHALL THE COPYRIGHT HOLDER BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, INCLUDING ANY GENERAL, SPECIAL, INDIRECT, INCIDENTAL, OR CONSEQUENTIAL DAMAGES, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF THE USE OR INABILITY TO USE THE FONT SOFTWARE OR FROM OTHER DEALINGS IN THE FONT SOFTWARE.
        """;

    private const string Bsd3 = """
        Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
        following conditions are met:

        1. Redistributions of source code must retain the above copyright notice, this list of conditions and the
           following disclaimer.
        2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the
           following disclaimer in the documentation and/or other materials provided with the distribution.
        3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote
           products derived from this software without specific prior written permission.

        THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
        INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
        DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
        SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
        SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY,
        WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
        OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
        """;

    private const string Mit = """
        Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
        documentation files (the "Software"), to deal in the Software without restriction, including without limitation
        the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to
        permit persons to whom the Software is furnished to do so, subject to the following conditions:

        The above copyright notice and this permission notice shall be included in all copies or substantial portions of
        the Software.

        THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
        THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
        AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
        TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
        SOFTWARE.
        """;
}
