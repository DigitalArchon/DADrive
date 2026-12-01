// SPDX-License-Identifier: GPL-3.0-or-later
//
// Writes the third-party notices shipped in the AppImage: every package published into the app and the sync service
// (from their .deps.json files, the .NET runtime included), and every Rust crate built into the crypto library (from
// `cargo metadata`, following normal dependencies only, so only code that ships), each with its licence, copyright and
// home, and the licence and notice files it carries. A text that several carry (the Apache licence, say) is written out
// once and referred to by number. The same inputs always give the same file. Run by build/build-appimage.sh:
//
//   dotnet run build/notices.cs -- <output> <cargo metadata JSON> <NuGet packages folder> <deps.json>...

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

var output = args[0];
var cargoMetadata = args[1];
var packagesRoot = args[2];
var depsFiles = args[3..];

var texts = new List<(string Hash, string Text)>();
var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);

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
    }
}

// --- Rust crates, from the crate's dependency graph.
using (var metadata = JsonDocument.Parse(File.ReadAllText(cargoMetadata)))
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
        entries.TryAdd($"Rust {name} {version}", Entry($"{name} {version} (Rust crate)", licence, authors.Count > 0 ? string.Join(", ", authors) : null, Text("repository"), LicenceFiles(folder), licence));
    }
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

// The number of a carried text that is the Apache License 2.0 itself; one is always among the crates' texts.
int ApacheText()
{
    var index = texts.FindIndex(t => t.Text.Contains("Apache License", StringComparison.Ordinal) && t.Text.Contains("Version 2.0, January 2004", StringComparison.Ordinal)
        && t.Text.Contains("TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION", StringComparison.Ordinal));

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

        var text = File.ReadAllText(file).ReplaceLineEndings("\n");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var index = texts.FindIndex(t => t.Hash == hash);
        if (index < 0)
        {
            texts.Add((hash, text));
            index = texts.Count - 1;
        }

        numbers.Add(index + 1);
    }

    return numbers;
}

static (string Id, string Version) Split(string library)
{
    var slash = library.LastIndexOf('/');

    return (library[..slash], library[(slash + 1)..]);
}

public static partial class Program
{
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
