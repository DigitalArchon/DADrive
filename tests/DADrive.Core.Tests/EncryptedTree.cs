// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using DADrive.Encryption;

namespace DADrive.Core.Tests;

/// <summary>
/// An encrypted folder as a download from Proton's web app holds it: every name and every file's content encrypted with
/// the folder's key, and the header file at its top. Written as a zip (as the web app gives it) or as a folder (that zip
/// unpacked), for the tools that open one without DA Drive's sync.
/// </summary>
internal sealed class EncryptedTree(DADriveCode code)
{
    public FolderKey Key { get; } = FolderKey.New();

    public byte[] Header => field ??= FolderHeader.Seal(code, Key);

    /// <summary>Plain paths ("a/b.txt") and their content; null for a folder.</summary>
    public Dictionary<string, byte[]?> Items { get; } = new(StringComparer.Ordinal);

    /// <summary>Entries put in as they are, not encrypted: what someone added on the web, or changed.</summary>
    public Dictionary<string, byte[]> Foreign { get; } = new(StringComparer.Ordinal);

    public bool WithHeader { get; set; } = true;

    /// <summary>The encrypted path of a plain one.</summary>
    public string Encrypt(string path)
    {
        using var names = new NameCipher(Key);

        return string.Join('/', path.Split('/').Select(names.Encrypt));
    }

    public async Task<byte[]> EncryptAsync(byte[] content)
    {
        using var stream = new EncryptingReadStream(new MemoryStream(content), Key, content.Length);
        var encrypted = new MemoryStream();
        await stream.CopyToAsync(encrypted, TestContext.Current.CancellationToken);

        return encrypted.ToArray();
    }

    /// <summary>The zip the web app gives for a folder: everything under one top folder of the folder's (plain) name.</summary>
    public async Task WriteZipAsync(string path, string? top = "Private")
    {
        await using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        var prefix = top is null ? string.Empty : top + "/";
        foreach (var (name, content) in await EntriesAsync())
        {
            if (content is null)
            {
                zip.CreateEntry(prefix + name + "/");
                continue;
            }

            await using var entry = zip.CreateEntry(prefix + name, CompressionLevel.NoCompression).Open();
            await entry.WriteAsync(content, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The same, unpacked. Names in the denser form are longer than a file system holds: leave those out of <see cref="Items"/>.</summary>
    public async Task WriteFolderAsync(string path)
    {
        Directory.CreateDirectory(path);
        foreach (var (name, content) in await EntriesAsync())
        {
            var target = Path.Combine(path, name);
            if (content is null)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, content, TestContext.Current.CancellationToken);
        }
    }

    private async Task<List<(string Name, byte[]? Content)>> EntriesAsync()
    {
        var entries = new List<(string, byte[]?)>();
        if (WithHeader)
        {
            entries.Add((FolderHeader.FileName, Header));
        }

        foreach (var (path, content) in Items)
        {
            entries.Add((Encrypt(path), content is null ? null : await EncryptAsync(content)));
        }

        foreach (var (path, content) in Foreign)
        {
            entries.Add((path, content));
        }

        return entries;
    }
}
