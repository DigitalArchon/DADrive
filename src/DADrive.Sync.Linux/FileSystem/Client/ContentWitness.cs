// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>The SHA-256 and SHA-1 of a file's content.</summary>
public sealed record ContentHashes(byte[] Sha256, byte[] Sha1);

/// <summary>
/// Told what a local file holds whenever its whole content passes through the file layer: when it is read for an
/// upload (provided it did not change while it was read), and when it is written from a download (once it has its
/// name). That is what silent corruption is later checked against: a file whose size and time are as recorded but
/// whose content is not.
/// </summary>
/// <remarks>Called on the sync engine's threads: it must return at once and must not throw.</remarks>
public interface IContentWitness
{
    void Saw(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes);
}
