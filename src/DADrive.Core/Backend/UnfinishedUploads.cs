// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Backend;

/// <summary>
/// The folder uploads that are not done, kept in the vault from when their folder is opened until they are: DA Drive
/// closed, updated or killed meanwhile, their lines are there again after it, with Resume (the owner, 2026-12-26).
/// </summary>
/// <remarks>
/// <para>
/// In the vault, encrypted as everything in it is: a record names a folder of this computer, a place on the Drive (in an
/// encrypted folder, perhaps, or an archive with a code of its own) and the folders in it. Without a vault nothing is kept.
/// </para>
/// <para>
/// A record that is a little old costs nothing but time: what it does not say was made or sent is found on the Drive by
/// its name when the upload is resumed, and told from another by its content, as for any folder that was there.
/// </para>
/// </remarks>
internal sealed class UnfinishedUploads(SecretVault vault, ILogger logger)
{
    internal const string ItemPrefix = "upload-";

    private const int Format = 1;

    /// <param name="V">The format of the record.</param>
    /// <param name="Account">The account whose Drive it goes to.</param>
    /// <param name="Archives">The archives with a code of their own that it goes into: its line is shown while they are open here.</param>
    /// <param name="Here">The folder of this computer, for as far as it can be known again after a restart.</param>
    /// <param name="Ended">How the last run ended; null if it was under way, or waited its turn.</param>
    /// <param name="Said">What its line said of that.</param>
    internal sealed record Record(
        int V,
        string Account,
        string LocalFolder,
        string Name,
        string ParentId,
        DrivePlace? Place,
        IReadOnlyList<string> Archives,
        DateTime StartedUtc,
        DateTime SavedUtc,
        FolderIdentity? Here,
        string? Destination,
        bool Begun,
        ActivityStatus? Ended,
        string? Said,
        IReadOnlyDictionary<string, string> Folders,
        IReadOnlyDictionary<string, string> Unanswered,
        IReadOnlyDictionary<string, string[]> Sent)
    {
        /// <summary>The upload as it was asked for, to be resumed.</summary>
        public FolderUpload.Asked ToAsked(string key)
        {
            var asked = new FolderUpload.Asked(LocalFolder, Name, ParentId, Place, key)
            {
                StartedUtc = StartedUtc,
                Before = Here,
                Archives = Archives,
                Destination = Destination,
                Begun = Begun,
                Over = true,
                Settled = true,
                FromBefore = true,
                KeepsSent = Sent.Count > 0,
            };
            foreach (var (path, id) in Folders)
            {
                asked.Folders[path] = id;
            }

            foreach (var (path, id) in Unanswered)
            {
                asked.Unanswered[path] = id;
            }

            foreach (var (id, sent) in Sent)
            {
                if (sent is [{ } revision, { } sha1])
                {
                    asked.Sent[id] = (revision, sha1);
                }
            }

            return asked;
        }
    }

    /// <summary>The record of an upload as it is now.</summary>
    /// <remarks>What was sent is in it only where it has to be (<see cref="FolderUpload.Asked.KeepsSent"/>): it is by far the most of a record.</remarks>
    public static Record Of(FolderUpload.Asked asked, string account, ActivityStatus? ended, string? said) => new(
        Format,
        account,
        asked.LocalFolder,
        asked.Name,
        asked.ParentId,
        asked.Place,
        asked.Archives,
        asked.StartedUtc,
        DateTime.UtcNow,
        asked.Before,
        asked.Destination,
        asked.Begun,
        ended,
        said,
        asked.Folders,
        asked.Unanswered,
        asked.KeepsSent ? asked.Sent.ToDictionary(s => s.Key, s => new[] { s.Value.Revision, s.Value.Sha1 }, StringComparer.Ordinal) : new Dictionary<string, string[]>());

    /// <summary>
    /// Writes an upload's record, as it is when its turn to be written comes. One that is forgotten meanwhile leaves
    /// none behind. Waits for the disk: not on a thread that must go on, nor under a lock.
    /// </summary>
    /// <param name="last">DA Drive ends: nothing is written of it after this.</param>
    public void Save(FolderUpload.Asked asked, Func<Record?> now, bool last = false)
    {
        lock (asked.Saving)
        {
            if (asked.Closed)
            {
                return;
            }

            asked.Closed = last;
            try
            {
                if (!asked.Forgotten && now() is { } record)
                {
                    vault.Write(ItemPrefix + asked.Key, JsonSerializer.SerializeToUtf8Bytes(record));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("An unfinished upload could not be written down ({ExceptionType}): closed now, DA Drive would not know of it", ex.GetType().Name);
            }

            if (asked.Forgotten)
            {
                Delete(ItemPrefix + asked.Key);
            }
        }
    }

    /// <summary>Deletes an upload's record: it is done, or taken off the list. Waits for the disk, as <see cref="Save"/> does.</summary>
    public void Forget(FolderUpload.Asked asked, bool last = false)
    {
        asked.Forgotten = true;
        Save(asked, static () => null, last);
    }

    /// <summary>Deletes every record (signed out). The uploads still ending are marked <see cref="FolderUpload.Asked.Forgotten"/> before.</summary>
    public void ForgetAll()
    {
        try
        {
            vault.DeleteAll(ItemPrefix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The records of unfinished uploads could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// The uploads of an account that are not done, in the order they were started. Those of another go: they are for
    /// whoever signs in again, not for somebody else. So does a record that cannot be read.
    /// </summary>
    public IReadOnlyList<(FolderUpload.Asked Asked, Record Record)> TakeUp(string account)
    {
        var found = new List<(FolderUpload.Asked, Record)>();
        try
        {
            foreach (var item in vault.Names(ItemPrefix))
            {
                try
                {
                    if (vault.Read(item) is { } bytes && JsonSerializer.Deserialize<Record>(bytes) is { V: Format } record && record.Account == account && IsWhole(record))
                    {
                        found.Add((record.ToAsked(item[ItemPrefix.Length..]), record));

                        continue;
                    }
                }
                catch (Exception ex) when (ex is VaultItemUnreadableException or JsonException or NotSupportedException)
                {
                    logger.LogWarning("The record of an unfinished upload could not be read ({ExceptionType}) and is deleted", ex.GetType().Name);
                }

                Delete(item);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The records of unfinished uploads could not be read ({ExceptionType})", ex.GetType().Name);
        }

        return [.. found.OrderBy(f => f.Item2.StartedUtc)];
    }

    /// <summary>Says what a record must: one without is not one DA Drive wrote.</summary>
    private static bool IsWhole(Record record) =>
        record is { LocalFolder.Length: > 0, Name.Length: > 0, ParentId.Length: > 0, Archives: not null, Folders: not null, Unanswered: not null, Sent: not null } && Path.IsPathRooted(record.LocalFolder);

    private void Delete(string item)
    {
        try
        {
            vault.Delete(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The record of an unfinished upload could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
    }
}

/// <summary>
/// A folder of this computer, for as far as it can be known again after a restart, when its device may have another
/// number and, on some file systems, the folder too.
/// </summary>
/// <param name="Type">The kind of file system it is on.</param>
/// <param name="FileSystem">Which one (<see cref="LinuxFs.GetFileSystemId"/>).</param>
/// <param name="Id">Its file ID; 0 if it has none.</param>
internal sealed record FolderIdentity(long Type, ulong FileSystem, long Id, ulong Inode)
{
    private const long Xfs = 0x58465342;

    /// <summary>
    /// Whether the folder now at its path can be this one. On ext4 and btrfs that is certain; XFS keeps the folder's number
    /// but not its own; of others (a USB stick's FAT, a share) nothing lasts but the kind, and the path has to do.
    /// </summary>
    public bool CanBe(FolderIdentity now) => now.Type == Type && (SupportedFileSystem.IsSupported(Type) ? (now.FileSystem, now.Id) == (FileSystem, Id) : Type != Xfs || now.Inode == Inode);
}
