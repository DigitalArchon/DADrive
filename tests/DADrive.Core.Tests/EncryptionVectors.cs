// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using DADrive.Encryption;

namespace DADrive.Core.Tests;

/// <summary>The test vectors for encrypted folders' formats (EncryptionVectors/README.md says where each is from).</summary>
internal static class EncryptionVectors
{
    private static readonly Lazy<JsonElement> TinkJson = new(() => Load("vectors/tink.json"));

    public static JsonElement Tink => TinkJson.Value;

    public static DADriveCode Code => DADriveCode.Parse(Tink.GetProperty("code").GetString())!;

    /// <summary>The folder key of the vectors.</summary>
    public static FolderKey Folder => FolderKey.From(Hex(Tink, "folderKey"), Hex(Tink, "folderId"));

    public static JsonElement Load(string name)
    {
        using var stream = typeof(EncryptionVectors).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"No {name} built in");
        using var document = JsonDocument.Parse(stream);

        return document.RootElement.Clone();
    }

    public static string Text(string name)
    {
        using var stream = typeof(EncryptionVectors).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"No {name} built in");
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }

    public static byte[] Hex(JsonElement element, string property) => Convert.FromHexString(element.GetProperty(property).GetString()!);

    /// <summary>The plain content of a content vector: byte i is (7 i + 3) mod 251.</summary>
    public static byte[] Pattern(long size)
    {
        var content = new byte[size];
        for (var i = 0; i < content.Length; i++)
        {
            content[i] = (byte)(((7 * (i % 251)) + 3) % 251);
        }

        return content;
    }
}
