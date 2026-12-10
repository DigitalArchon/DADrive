// SPDX-License-Identifier: GPL-3.0-or-later
//
// Rewrites NuGet packages so that the same contents always give the same file: every entry keeps its name, order and
// bytes, and gets one fixed time. `dotnet pack` stamps entries with the time of packing and of each file, so packing the
// same build twice gave different files, and NuGet's lock files (which pin a hash of the whole package) refused the
// second one. Run by build/build-upstream.sh:
//
//   dotnet run build/normalize-nupkg.cs -- <package.nupkg>...

// Run as it is, not compiled ahead of time (a program run this way is by default, and would download the compiler's
// packages, which no lock file pins); it uses no packages at all, so it restores nothing.
#:property PublishAot=false
#:property NuGetAudit=false

using System.IO.Compression;

var fixedTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

foreach (var path in args)
{
    var entries = new List<(string Name, byte[] Data)>();
    using (var package = ZipFile.OpenRead(path))
    {
        foreach (var entry in package.Entries)
        {
            using var input = entry.Open();
            using var data = new MemoryStream();
            input.CopyTo(data);
            entries.Add((entry.FullName, data.ToArray()));
        }
    }

    var temporary = path + ".normalizing";
    using (var output = File.Create(temporary))
    using (var package = new ZipArchive(output, ZipArchiveMode.Create))
    {
        foreach (var (name, data) in entries)
        {
            var entry = package.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = fixedTime;
            entry.ExternalAttributes = 0;
            using var stream = entry.Open();
            stream.Write(data);
        }
    }

    File.Move(temporary, path, overwrite: true);
}
