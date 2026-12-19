// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using System.Text;
using DADrive.Core.Encrypted;
using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Tests;

/// <summary>
/// The encryption layer on its own, between a scripted stand-in for Proton's client and whatever is above: what goes
/// down is encrypted, what comes up is plain, and what was not made with the folder's key never comes up as an item.
/// The stand-in behaves as Proton's client does where it matters: it checks the name and size it is told against its
/// own, pushes downloads into a stream, and reads uploads from one.
/// </summary>
public sealed class EncryptionLayerTests : IDisposable
{
    private const string Root = "encrypted-root";

    private readonly FolderKey _key = FolderKey.New();
    private readonly EncryptedFolder _folder;
    private readonly Drive _drive = new();
    private readonly Witness _witness = new();
    private readonly IFileSystemClient<string> _client;

    public EncryptionLayerTests()
    {
        _folder = new EncryptedFolder(Root, _key);
        _client = new EncryptedFileSystemClientFactory(new Factory(_drive), new OneEncryptedFolder(_folder), _witness).CreateClient(default);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task A_listing_comes_up_in_plain_without_the_header_and_what_is_not_ours_comes_up_held()
    {
        var content = await EncryptAsync("the will");
        _drive.Add(Root, File("header", Root, FolderHeader.FileName, 82));
        _drive.Add(Root, File("will", Root, Enc("will.txt"), content.Length).WithSha1Digest("0123").WithRevisionId("r1"));
        _drive.Add(Root, Folder("papers", Root, Enc("Papers")));
        _drive.Add(Root, File("web", Root, "added on the web.txt", 200));
        _drive.Add(Root, Folder("webFolder", Root, "New folder"));
        _drive.Add(Root, File("small", Root, Enc("too small.bin"), 55));
        _drive.Add(Root, File("otherKey", Root, new NameCipher(FolderKey.New()).Encrypt("another folder's.txt"), 100));
        _drive.Add(Root, EncryptedFileSystemClient.Held("unreadable", Root, isFolder: false));

        var listed = await ListAsync(Root);

        Assert.Equal(["otherKey", "papers", "small", "unreadable", "web", "webFolder", "will"], listed.Select(i => i.Id).Order());
        var will = listed.Single(i => i.Id == "will");
        Assert.Equal(("will.txt", 8L, false, null, "r1"), (will.Name, will.Size, will.IsHeld, will.Sha1Digest, will.RevisionId));
        Assert.Equal(("Papers", false), (listed.Single(i => i.Id == "papers").Name, listed.Single(i => i.Id == "papers").IsHeld));

        // Held: the ID and where it is, and nothing else. No name comes up as the Drive has it.
        foreach (var id in new[] { "web", "webFolder", "small", "otherKey", "unreadable" })
        {
            var held = listed.Single(i => i.Id == id);
            Assert.True(held.IsHeld, id);
            Assert.Equal((string.Empty, Root), (held.Name, held.ParentId));
        }

        Assert.True(listed.Single(i => i.Id == "webFolder").Attributes.HasFlag(FileAttributes.Directory));
        Assert.Equal(
            [("otherKey", ForeignReason.Name, true), ("small", ForeignReason.Size, true), ("web", ForeignReason.Name, true), ("webFolder", ForeignReason.Name, true)],
            _witness.Foreign.Order());
        Assert.Equal(["header"], _witness.Headers);
        Assert.Equal(["papers", "will"], _witness.PassedIds.Order());

        // A file called like the header anywhere but at the folder's top is an item like any other that is not ours.
        _drive.Add("papers", File("deepHeader", "papers", FolderHeader.FileName, 82));
        Assert.True(Assert.Single(await ListAsync("papers")).IsHeld);
    }

    [Fact]
    public async Task One_item_asked_about_comes_up_in_plain_and_the_question_goes_down_as_the_Drive_has_it()
    {
        var size = ContentFormat.EncryptedSize(8);
        _drive.Add(Root, File("will", Root, Enc("will.txt"), size).WithRevisionId("r1"));
        _drive.Add(Root, Folder("papers", Root, Enc("Papers")));
        _drive.Add(Root, File("web", Root, "added on the web.txt", 200));
        _drive.Info[Root] = Folder(Root, "top", "Private");

        // The stand-in refuses a name or size that is not its own, as Proton's client does ("has diverged").
        var fresh = await _client.GetInfoAsync(NodeInfo<string>.File().WithId("will").WithParentId(Root).WithName("will.txt").WithSize(8), Ct);
        Assert.Equal(("will.txt", 8L), (fresh.Name, fresh.Size));
        Assert.Equal((Enc("will.txt"), size), (_drive.Asked[^1].Name, _drive.Asked[^1].Size));

        // Asked by its ID alone (the Drive page does): no name goes down, and the answer still comes up in plain.
        Assert.Equal("Papers", (await _client.GetInfoAsync(NodeInfo<string>.Directory().WithId("papers"), Ct)).Name);
        Assert.Equal(string.Empty, _drive.Asked[^1].Name);

        // The encrypted folder itself: its own name is plain, and stays as it is.
        Assert.Equal("Private", (await _client.GetInfoAsync(NodeInfo<string>.Directory().WithId(Root), Ct)).Name);

        // Not ours: "try again later", and the witness is told. Never the name as the Drive has it.
        var foreign = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.GetInfoAsync(NodeInfo<string>.File().WithId("web").WithParentId(Root), Ct));
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, foreign.ErrorCode);
        Assert.Contains(("web", ForeignReason.Name, true), _witness.Foreign);
    }

    [Fact]
    public async Task What_is_made_renamed_moved_or_removed_goes_down_under_encrypted_names()
    {
        _drive.Add(Root, Folder("papers", Root, Enc("Papers")));
        _drive.Add(Root, File("will", Root, Enc("will.txt"), ContentFormat.EncryptedSize(8)));

        var made = await _client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(Root).WithName("Фото 2026").WithPath("/home/me/Private/Фото 2026"), Ct);
        Assert.Equal(("Фото 2026", "made-1"), (made.Name, made.Id));
        Assert.Equal(Enc("Фото 2026"), _drive.Made[^1].Name);

        await _client.MoveAsync(
            NodeInfo<string>.File().WithId("will").WithParentId(Root).WithName("will.txt").WithSize(8).WithPath("will.txt"),
            NodeInfo<string>.File().WithId("will").WithParentId("papers").WithName("testament.txt").WithPath("Papers/testament.txt"),
            Ct);
        var (from, to) = _drive.Moved[^1];
        Assert.Equal((Enc("will.txt"), ContentFormat.EncryptedSize(8), Root), (from.Name, from.Size, from.ParentId));
        Assert.Equal((Enc("testament.txt"), "papers"), (to.Name, to.ParentId));

        await _client.DeleteAsync(NodeInfo<string>.File().WithId("will").WithParentId("papers").WithName("testament.txt").WithSize(8).WithPath("Papers/testament.txt"), Ct);
        Assert.Equal((Enc("testament.txt"), ContentFormat.EncryptedSize(8)), (_drive.Deleted[^1].Name, _drive.Deleted[^1].Size));

        // A listing of a folder of ours names it by its ID: not by its plain name, nor by where it is on this computer.
        await ListAsync(NodeInfo<string>.Directory().WithId("papers").WithParentId(Root).WithName("Papers").WithPath("/home/me/Private/Papers"));

        // Nothing went down in plain, in any call: no name, and no path (which is this computer's).
        Assert.DoesNotContain(_drive.NamesSeen, name => name.Contains("will", StringComparison.Ordinal) || name.Contains("Фото", StringComparison.Ordinal) || name.Contains("testament", StringComparison.Ordinal) || name.Contains("Papers", StringComparison.Ordinal));
        Assert.All(_drive.PathsSeen, path => Assert.Equal(string.Empty, path));
        Assert.True(_drive.PathsSeen.Count >= 5);

        // With neither the item's ID nor its parent's, a sync engine's view still encrypts: everything it does is in
        // the folder, and nothing may go down in plain for want of an ID. (Proton's client refuses the call next.)
        await _client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithName("No parent given"), Ct);
        Assert.Equal(Enc("No parent given"), _drive.Made[^1].Name);

        // A file larger than the format holds is refused as a file, in the way the engine expects.
        var extras = new Extras(default);
        var tooLarge = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.CreateFileAsync(NodeInfo<string>.File().WithParentId(Root).WithName("huge.bin").WithSize(long.MaxValue), null, extras, extras, null, Ct));
        Assert.Contains("larger than an encrypted folder can hold", tooLarge.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.CreateRevisionAsync(NodeInfo<string>.File().WithId("will").WithParentId("papers").WithName("testament.txt"), ContentFormat.LargestPlainSize + 1, default, null, extras, extras, null, Ct));

        // A name an encrypted folder cannot hold is refused as a name, before anything is asked of the Drive.
        var calls = _drive.NamesSeen.Count;
        var tooLong = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(Root).WithName(new string('n', 256)), Ct));
        Assert.Equal(FileSystemErrorCode.InvalidName, tooLong.ErrorCode);
        Assert.Equal(calls, _drive.NamesSeen.Count);
    }

    [Fact]
    public async Task An_upload_goes_down_encrypted_with_its_times_and_nothing_else_of_the_file()
    {
        var plain = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("TOP SECRET ", 150_000)));
        var modified = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);
        var extras = new Extras(modified);

        await using var upload = await _client.CreateFileAsync(
            NodeInfo<string>.File().WithParentId(Root).WithName("holiday.jpg").WithSize(plain.Length).WithLastWriteTimeUtc(modified).WithSha1Digest("plain-sha1"),
            "holiday.jpg.tmp",
            extras,
            extras,
            null,
            Ct);
        // The plain content's SHA-1, as the Drive page gives it: held against what is read, and never sent.
        var plainSha1 = System.Security.Cryptography.SHA1.HashData(plain);
        await upload.WriteContentAsync(new MemoryStream(plain), new FileContentChecksum { Sha1 = plainSha1, Sha1Verified = true }, Ct);
        var done = await upload.FinishAsync(new FileContentChecksum { Sha1 = plainSha1 }, Ct);

        // Above: the plain name and size, with the new item's ID.
        Assert.Equal(("holiday.jpg", (long)plain.Length, "made-1", "rev-1"), (done.Name, done.Size, done.Id, done.RevisionId));
        Assert.Equal(done.Name, upload.FileInfo.Name);
        Assert.False(upload.ChecksumVerificationEnabled);

        // Below: the encrypted name and size, the time, and content that opens only with the key.
        var sent = _drive.Uploads[^1];
        Assert.Equal((Enc("holiday.jpg"), ContentFormat.EncryptedSize(plain.Length), modified), (sent.Info.Name, sent.Info.Size, sent.Info.LastWriteTimeUtc));
        Assert.Null(sent.Info.Sha1Digest);
        Assert.Null(sent.TempFileName);
        Assert.Equal(sent.Info.Size, sent.Content.Length);
        Assert.Equal(-1, sent.Content.AsSpan().IndexOf("TOP SECRET"u8));
        Assert.True(Same(plain, await EncryptionFormatTests.DecryptByReadingAsync(sent.Content, _key)));

        // No thumbnail, no photo details, no tags, and no SHA-1 of the plain content: asked of the layer, none is given,
        // and the file's own sources of them were never asked.
        Assert.Null(sent.Thumbnail);
        Assert.Null(sent.Metadata);
        Assert.Empty(sent.Tags);
        Assert.Equal(System.Security.Cryptography.SHA1.HashData(sent.Content), sent.Checksum.Sha1!.Value.ToArray());
        Assert.Equal(modified, sent.LastWriteTimeUtc);
        Assert.Equal(0, extras.Asked);

        // A new version of a file: the same, with the size said as the encrypted one.
        _drive.Add(Root, File("will", Root, Enc("will.txt"), ContentFormat.EncryptedSize(3)).WithRevisionId("r1"));
        await using var revision = await _client.CreateRevisionAsync(
            NodeInfo<string>.File().WithId("will").WithParentId(Root).WithName("will.txt").WithSize(3).WithRevisionId("r1"),
            5,
            modified,
            null,
            extras,
            extras,
            null,
            Ct);
        await revision.WriteContentAsync(new MemoryStream("fresh"u8.ToArray()), FileContentChecksum.Empty, Ct);
        Assert.Equal(("will.txt", 5L), ((await revision.FinishAsync(FileContentChecksum.Empty, Ct)).Name, revision.FileInfo.Size));
        Assert.Equal((Enc("will.txt"), ContentFormat.EncryptedSize(3), ContentFormat.EncryptedSize(5)), (_drive.Uploads[^1].Info.Name, _drive.Uploads[^1].Info.Size, _drive.Uploads[^1].SizeTold));
        Assert.Equal("fresh"u8.ToArray(), await EncryptionFormatTests.DecryptByReadingAsync(_drive.Uploads[^1].Content, _key));
        Assert.Equal(0, extras.Asked);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_uploader_that_reads_again_gets_the_same_bytes_and_a_file_changed_in_between_ends_the_upload()
    {
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + 5000);
        var file = new MemoryStream();
        file.Write(plain);
        file.Position = 0;

        // The uploader reads part, fails, and starts over (as Proton's does for a small upload): the same content twice.
        _drive.ReadTwice = true;
        await using (var upload = await _client.CreateFileAsync(NodeInfo<string>.File().WithParentId(Root).WithName("a.bin").WithSize(plain.Length), null, new Extras(default), new Extras(default), null, Ct))
        {
            await upload.WriteContentAsync(file, FileContentChecksum.Empty, Ct);
        }

        Assert.True(_drive.Uploads[^1].FirstRead.AsSpan().SequenceEqual(_drive.Uploads[^1].Content.AsSpan(0, _drive.Uploads[^1].FirstRead.Length)));
        Assert.True(Same(plain, await EncryptionFormatTests.DecryptByReadingAsync(_drive.Uploads[^1].Content, _key)));

        // The file is written to between the two reads: the second read fails, and the engine is told the file changed.
        file.Position = 0;
        _drive.BetweenReads = () =>
        {
            file.Position = 100;
            file.WriteByte((byte)(plain[100] ^ 0xff));
        };
        await using var changed = await _client.CreateFileAsync(NodeInfo<string>.File().WithParentId(Root).WithName("b.bin").WithSize(plain.Length), null, new Extras(default), new Extras(default), null, Ct);
        var refused = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => changed.WriteContentAsync(file, FileContentChecksum.Empty, Ct));
        Assert.Equal(FileSystemErrorCode.TransferAbortedDueToFileChange, refused.ErrorCode);
        Assert.True(file.CanRead, "the file is the engine's to close");

        // A size not known cannot be turned into an encrypted one: refused before anything goes down.
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.CreateFileAsync(NodeInfo<string>.File().WithParentId(Root).WithName("c.bin"), null, new Extras(default), new Extras(default), null, Ct));
    }

    /// <summary>
    /// Sync-failure review of 6 December, item 95: an upload into an encrypted folder was checked for its size only, so a
    /// file rewritten with as many bytes while it was read went up as a file that never existed. The plain content's
    /// SHA-1, as the Drive page works it out before reading, is held against what is read.
    /// </summary>
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_file_rewritten_with_as_many_bytes_while_it_is_read_for_an_upload_ends_the_upload()
    {
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + 5000);
        var checksum = new FileContentChecksum { Sha1 = System.Security.Cryptography.SHA1.HashData(plain) };

        // As it was when its SHA-1 was worked out: it goes up.
        await using (var upload = await _client.CreateFileAsync(NodeInfo<string>.File().WithParentId(Root).WithName("same.bin").WithSize(plain.Length), null, new Extras(default), new Extras(default), null, Ct))
        {
            await upload.WriteContentAsync(new MemoryStream(plain), checksum, Ct);
            await upload.FinishAsync(checksum, Ct);
        }

        Assert.True(Same(plain, await EncryptionFormatTests.DecryptByReadingAsync(_drive.Uploads[^1].Content, _key)));

        // Rewritten, with as many bytes, after its SHA-1 was worked out: the upload ends, and is never finished. Proton's
        // client (as the stand-in) makes the version inside the write: the read ends before the last segment goes, so it
        // never does (review of 01a6a8d, finding 3: it was checked after, with the version already on the Drive).
        var rewritten = (byte[])plain.Clone();
        rewritten[100] ^= 0xff;
        var uploads = _drive.Uploads.Count;
        await using var changed = await _client.CreateFileAsync(NodeInfo<string>.File().WithParentId(Root).WithName("rewritten.bin").WithSize(plain.Length), null, new Extras(default), new Extras(default), null, Ct);
        var refused = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => changed.WriteContentAsync(new MemoryStream(rewritten), checksum, Ct));
        Assert.Equal(FileSystemErrorCode.TransferAbortedDueToFileChange, refused.ErrorCode);
        Assert.Empty(_drive.Uploads[uploads].Content);

        // Read twice by the uploader, as Proton's does for a small upload: each byte counted once.
        _drive.ReadTwice = true;
        await using (var again = await _client.CreateFileAsync(NodeInfo<string>.File().WithParentId(Root).WithName("twice.bin").WithSize(plain.Length), null, new Extras(default), new Extras(default), null, Ct))
        {
            await again.WriteContentAsync(new MemoryStream(plain), checksum, Ct);
        }

        Assert.True(Same(plain, await EncryptionFormatTests.DecryptByReadingAsync(_drive.Uploads[^1].Content, _key)));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_item_that_gives_the_encrypted_folders_own_ID_is_never_an_item_of_the_folder()
    {
        // An ID is the server's to choose. Everything asked about the folder's own ID is answered as for the folder,
        // whose name is plain and which has no content: so a file listed inside the folder under that ID, with a name
        // the folder's key made (replayed from a real item), would be read and written with no encryption at all.
        var served = "whatever the server likes, never encrypted with the folder's key"u8.ToArray();
        _drive.Add(Root, File("real", Root, Enc("will.txt"), (await EncryptAsync("the will")).Length));
        _drive.Add(Root, Folder("papers", Root, Enc("Papers")));
        _drive.Add(Root, File(Root, Root, Enc("accounts.ods"), served.Length));
        _drive.Add("papers", File("papers", "papers", Enc("itself.txt"), served.Length));
        _drive.Content[Root] = served;

        // Not listed, in the folder or below it: not even as held.
        Assert.Equal(["papers", "real"], (await ListAsync(Root)).Select(i => i.Id).Order());
        Assert.Empty(await ListAsync(NodeInfo<string>.Directory().WithId("papers").WithParentId(Root).WithName("Papers")));

        // Asked for by that ID as a file: refused, where it was read as it is and written in plain.
        var asFile = NodeInfo<string>.File().WithId(Root).WithParentId(Root).WithName("accounts.ods").WithSize(served.Length);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.GetInfoAsync(NodeInfo<string>.Empty().WithId(Root), Ct));
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.OpenFileForReadingAsync(asFile, Ct));
        var extras = new Extras(DateTime.UtcNow);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.CreateRevisionAsync(asFile, 20, DateTime.UtcNow, null, extras, extras, null, Ct));
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.DeleteRevisionAsync(asFile, Ct));
        Assert.Empty(_drive.Uploads);

        // The folder itself, answered as a folder, is still itself: its own name plain.
        _drive.Add("top", Folder(Root, "top", "Private"));
        Assert.Equal("Private", (await _client.GetInfoAsync(NodeInfo<string>.Empty().WithId(Root), Ct)).Name);

        // And what is made in the folder is a new item: an answer that gives the folder's ID, or its parent's, for it is refused.
        foreach (var claimed in new[] { Root, "papers" })
        {
            _drive.AnswersWithId = claimed;
            await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId("papers").WithName("New"), Ct));
            await using var upload = await _client.CreateFileAsync(NodeInfo<string>.File().WithParentId("papers").WithName("new.txt").WithSize(3), null, extras, extras, null, Ct);
            await upload.WriteContentAsync(new MemoryStream("new"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await Assert.ThrowsAsync<FileSystemClientException<string>>(() => upload.FinishAsync(FileContentChecksum.Empty, Ct));
        }
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_download_comes_up_in_plain_and_one_that_does_not_open_fails_before_it_counts_as_arrived()
    {
        var plain = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + 5000);
        var encrypted = await EncryptionFormatTests.EncryptAsync(plain, _key);
        _drive.Add(Root, File("will", Root, Enc("will.bin"), encrypted.Length).WithRevisionId("r1"));
        _drive.Content["will"] = encrypted;
        var asked = NodeInfo<string>.File().WithId("will").WithParentId(Root).WithName("will.bin").WithSize(plain.Length).WithRevisionId("r1");

        // Content that opens with the folder's key and is not what was signed for this version (another version of the
        // file, handed out for this one) does not count as arrived.
        _drive.Sha1["will"] = new byte[20];
        using (var other = await _client.OpenFileForReadingAsync(asked, Ct))
        {
            await Assert.ThrowsAsync<FileSystemClientException>(() => other.CopyContentToAsync(new MemoryStream(), Ct));
        }

        Assert.Empty(_witness.Opened);
        _drive.Sha1["will"] = System.Security.Cryptography.SHA1.HashData(encrypted);

        using (var source = await _client.OpenFileForReadingAsync(asked, Ct))
        {
            // The plain size; no SHA-1 (the Drive's is of the encrypted content); nothing the Drive holds beside the content.
            Assert.Equal(plain.Length, source.Size);
            Assert.Null((await source.GetContentChecksumAsync(Ct)).Sha1);
            Assert.Null(await source.TryGetThumbnailAsync(512, 100_000, Ct));
            Assert.Null(await source.GetMetadataAsync());
            Assert.Empty(await source.GetPhotoTagsAsync(Ct));

            var destination = new MemoryStream();
            await source.CopyContentToAsync(destination, Ct);
            Assert.True(plain.AsSpan().SequenceEqual(destination.ToArray()));
            Assert.True(destination.CanWrite, "the destination is the engine's to close");
        }

        // Told to the witness as content that opened: only that takes back an earlier "its content is not ours".
        Assert.Equal(["will"], _witness.Opened);
        await ListAsync(Root);
        Assert.Equal(["will"], _witness.Opened);
        Assert.Contains("will", _witness.PassedIds);

        // A witness that fails is no reason for a listing, a download or the feed to: they go on as if it had not.
        _witness.Throws = true;
        Assert.Equal("will.bin", Assert.Single(await ListAsync(Root)).Name);
        using (var again = await _client.OpenFileForReadingAsync(asked, Ct))
        {
            await again.CopyContentToAsync(new MemoryStream(), Ct);
        }

        _witness.Throws = false;

        Assert.Equal((Enc("will.bin"), (long)encrypted.Length), (_drive.Asked[^1].Name, _drive.Asked[^1].Size));

        // Changed on the Drive, cut short, or another folder's: "try again later", whatever the downloader made of the
        // failed write, and the witness is told. What was written before the failure is the engine's to throw away.
        var attacks = new Dictionary<string, byte[]>
        {
            ["a bit changed"] = Changed(encrypted, 70_000),
            ["the last segment dropped"] = encrypted[..ContentFormat.SegmentSize],
            ["another folder's content"] = await EncryptionFormatTests.EncryptAsync(plain, FolderKey.New()),
        };
        foreach (var (what, content) in attacks)
        {
            _witness.Foreign.Clear();
            _drive.Content["will"] = content;
            _drive.Add(Root, File("will", Root, Enc("will.bin"), content.Length).WithRevisionId("r1"));
            using var source = await _client.OpenFileForReadingAsync(asked.Copy().WithSize(-1), Ct);
            var refused = await Assert.ThrowsAsync<FileSystemClientException>(() => source.CopyContentToAsync(new MemoryStream(), Ct));
            Assert.True(refused.ErrorCode == FileSystemErrorCode.IntegrityFailure, what);
            Assert.Equal([("will", ForeignReason.Content, true)], _witness.Foreign);
        }

        // A size no encrypted file has is refused when the file is opened, before a byte is fetched.
        _witness.Foreign.Clear();
        _drive.Add(Root, File("will", Root, Enc("will.bin"), 55).WithRevisionId("r1"));
        var tooSmall = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => _client.OpenFileForReadingAsync(asked.Copy().WithSize(-1), Ct));
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, tooSmall.ErrorCode);
        Assert.Equal([("will", ForeignReason.Size, true)], _witness.Foreign);

        static byte[] Changed(byte[] content, int at)
        {
            var changed = (byte[])content.Clone();
            changed[at] ^= 1;

            return changed;
        }
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public void The_feed_passes_on_only_what_decrypts_and_never_a_name_as_the_Drive_has_it()
    {
        var feed = new Feed();
        var gated = new EncryptedEventLogClientFactory(feed, _folder, _witness).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
        var passed = new List<EventLogEntry<string>>();
        var acknowledged = 0;
        gated.LogEntriesReceived += (_, e) =>
        {
            passed.AddRange(e.Entries);
            e.ConsiderEventsProcessed();
        };
        var other = new NameCipher(FolderKey.New());

        feed.Raise(
            () => acknowledged++,
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "will", ParentId = Root, Name = Enc("will.txt"), Size = ContentFormat.EncryptedSize(8), Path = "/x/" + Enc("will.txt"), RevisionId = "r1" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "papers", ParentId = Root, Name = Enc("Papers"), Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Moved) { Id = "deed", ParentId = "somewhere else", Name = Enc("deed.txt"), OldPath = "/old" },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "gone", ParentId = Root },
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = Root, ParentId = "top", Name = "Private, renamed", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "header", ParentId = Root, Name = FolderHeader.FileName, Size = 82 },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "web", ParentId = Root, Name = "added on the web.txt", Size = 200 },
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = "will2", ParentId = Root, Name = "renamed on the web.txt" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "elsewhere", ParentId = "another folder of the Drive", Name = "Report.pdf", Size = 5000 },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "otherKey", ParentId = Root, Name = other.Encrypt("another folder's.txt"), Size = 100 },
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = "small", ParentId = Root, Name = Enc("too small.bin"), Size = 55 },
            new EventLogEntry<string>(EventLogChangeType.Skipped));

        Assert.Equal(["will", "papers", "deed", "gone", Root, null], passed.Select(e => e.Id));
        Assert.Equal(("will.txt", 8L, null, "r1"), (passed[0].Name, passed[0].Size, passed[0].Path, passed[0].RevisionId));
        Assert.Equal("Papers", passed[1].Name);
        Assert.Equal(("deed.txt", "somewhere else", null), (passed[2].Name, passed[2].ParentId, passed[2].OldPath));
        Assert.Equal("Private, renamed", passed[4].Name);
        Assert.Equal(1, acknowledged);

        // Every name that came through is a plain one this folder's key gave: none is as the Drive has it.
        Assert.All(passed.Where(e => e.Name is { Length: > 0 } && e.Id != Root), e => Assert.False(_folder.Names.TryDecrypt(e.Name, out _)));
        Assert.Equal(
            [("web", ForeignReason.Name, false), ("will2", ForeignReason.Name, false), ("elsewhere", ForeignReason.Name, false), ("otherKey", ForeignReason.Name, false), ("small", ForeignReason.Size, false)],
            _witness.Foreign);
        Assert.Equal(["header"], _witness.Headers);
        Assert.Equal(["top"], _witness.RootSeenIn);

        // The shapes Proton's feed has for a removal: the item's ID with its name as the Drive has it. One of ours
        // passes, in plain; one that is not ours is dropped (the engine never had it); the header's is looked into.
        passed.Clear();
        _witness.Headers.Clear();
        feed.Raise(
            () => acknowledged++,
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "will", ParentId = Root, Name = Enc("will.txt") },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "web", ParentId = Root, Name = "added on the web.txt" },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "header", ParentId = Root, Name = FolderHeader.FileName },
            new EventLogEntry<string>(EventLogChangeType.DeletedOrMovedFrom) { Id = "gone" });
        Assert.Equal([("will", "will.txt"), ("gone", null)], passed.Select(e => (e.Id!, e.Name)));
        Assert.Equal(["header"], _witness.Headers);

        // An entry without a name that is no removal would have the engine take the Drive's sizes for the item's: not
        // passed. Nor is one that names the encrypted folder itself as a file.
        passed.Clear();
        feed.Raise(
            () => acknowledged++,
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = "will", ParentId = Root, Size = ContentFormat.EncryptedSize(8) },
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = Root, ParentId = "top", Name = "Private", Size = 5 },
            new EventLogEntry<string>(EventLogChangeType.Error));
        Assert.Equal([null], passed.Select(e => e.Id));
        acknowledged -= 2;

        // A batch with nothing of ours still goes on, empty, so that the feed's place moves past it.
        passed.Clear();
        feed.Raise(() => acknowledged++, new EventLogEntry<string>(EventLogChangeType.Created) { Id = "web2", ParentId = Root, Name = "more.txt" });
        Assert.Empty(passed);
        Assert.Equal(2, acknowledged);
    }

    private static bool Same(byte[] expected, byte[] actual) => expected.AsSpan().SequenceEqual(actual);

    private string Enc(string name) => _folder.Names.Encrypt(name);

    private async Task<byte[]> EncryptAsync(string content) => await EncryptionFormatTests.EncryptAsync(Encoding.UTF8.GetBytes(content), _key);

    private Task<List<NodeInfo<string>>> ListAsync(string folder) => ListAsync(NodeInfo<string>.Directory().WithId(folder));

    private async Task<List<NodeInfo<string>>> ListAsync(NodeInfo<string> folder)
    {
        var listed = new List<NodeInfo<string>>();
        await foreach (var child in _client.EnumerateAsync(folder, Ct))
        {
            listed.Add(child);
        }

        return listed;
    }

    private static NodeInfo<string> File(string id, string parent, string name, long size) =>
        NodeInfo<string>.File().WithId(id).WithParentId(parent).WithName(name).WithSize(size);

    private static NodeInfo<string> Folder(string id, string parent, string name) =>
        NodeInfo<string>.Directory().WithId(id).WithParentId(parent).WithName(name);

    private sealed class Witness : IEncryptionWitness
    {
        public List<(string Id, ForeignReason Reason, bool Sure)> Foreign { get; } = [];

        public List<string> PassedIds { get; } = [];

        public List<string> Headers { get; } = [];

        void IEncryptionWitness.Foreign(string rootId, string id, string? parentId, ForeignReason reason, bool inFolderForSure) => Foreign.Add((id, reason, inFolderForSure));

        public List<string> Opened { get; } = [];

        public bool Throws { get; set; }

        public void Passed(string rootId, string id, bool content)
        {
            if (Throws)
            {
                throw new InvalidOperationException("The witness failed");
            }

            (content ? Opened : PassedIds).Add(id);
        }

        public void Header(string rootId, string headerId, bool listed) => Headers.Add(headerId);

        public List<string?> RootSeenIn { get; } = [];

        public void Root(string rootId, string? parentId) => RootSeenIn.Add(parentId);
    }

    /// <summary>What the file's own sources of extras would give, and how often they were asked.</summary>
    private sealed class Extras(DateTime modified) : IThumbnailProvider, IFileMetadataProvider
    {
        public int Asked { get; private set; }

        public DateTime CreationTimeUtc => modified;

        public DateTime LastWriteTimeUtc => modified;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
        {
            Asked++;

            return Task.FromResult<ReadOnlyMemory<byte>?>(new byte[] { 1, 2, 3 });
        }

        public Task<FileMetadata?> GetMetadataAsync()
        {
            Asked++;

            return Task.FromResult<FileMetadata?>(new FileMetadata());
        }

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken)
        {
            Asked++;

            return Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag> { default });
        }
    }

    internal sealed record Upload(NodeInfo<string> Info, string? TempFileName, long SizeTold)
    {
        public byte[] Content { get; set; } = [];

        public byte[] FirstRead { get; set; } = [];

        public ReadOnlyMemory<byte>? Thumbnail { get; set; }

        public FileMetadata? Metadata { get; set; }

        public IReadOnlySet<PhotoTag> Tags { get; set; } = new HashSet<PhotoTag>();

        public FileContentChecksum Checksum { get; set; } = FileContentChecksum.Empty;

        public DateTime LastWriteTimeUtc { get; set; }
    }

    /// <summary>A stand-in for Proton's client: holds items by folder, checks what it is told against them, keeps what it is sent.</summary>
    internal sealed class Drive() : FileSystemClientDecoratorBase<string>(DispatchProxy.Create<IFileSystemClient<string>, NotScripted>())
    {
        private readonly Dictionary<string, List<NodeInfo<string>>> _children = [];
        private int _made;

        public Dictionary<string, NodeInfo<string>> Info { get; } = [];

        public Dictionary<string, byte[]> Content { get; } = [];

        public Dictionary<string, byte[]> Sha1 { get; } = [];

        public List<NodeInfo<string>> Asked { get; } = [];

        public List<NodeInfo<string>> Made { get; } = [];

        public List<(NodeInfo<string> From, NodeInfo<string> To)> Moved { get; } = [];

        public List<NodeInfo<string>> Deleted { get; } = [];

        public List<Upload> Uploads { get; } = [];

        public List<string> NamesSeen { get; } = [];

        /// <summary>Every path the stand-in was told, in any call: a path is this computer's, and must never be one.</summary>
        public List<string> PathsSeen { get; } = [];

        public bool ReadTwice { get; set; }

        /// <summary>The ID the stand-in gives what is made next, as a server that chooses it; its own count if not set.</summary>
        public string? AnswersWithId { get; set; }

        public Action? BetweenReads { get; set; }

        public void Add(string folder, NodeInfo<string> item)
        {
            if (!_children.TryGetValue(folder, out var children))
            {
                _children[folder] = children = [];
            }

            children.RemoveAll(c => c.Id == item.Id);
            children.Add(item);
            if (item.Id is not null && !item.IsHeld)
            {
                Info[item.Id] = item;
            }
        }

        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            NamesSeen.Add(info.Name);
            PathsSeen.Add(info.Path);
            foreach (var child in _children.GetValueOrDefault(info.Id!) ?? [])
            {
                yield return child.Copy();
            }
        }

        public override Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            Check(info);

            return Task.FromResult(Info[info.Id!].Copy());
        }

        public override Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            NamesSeen.Add(info.Name);
            PathsSeen.Add(info.Path);
            Made.Add(info.Copy());

            return Task.FromResult(info.WithId(AnswersWithId ?? $"made-{++_made}"));
        }

        public override Task<IDestinationRevision<string>> CreateFileAsync(NodeInfo<string> info, string? tempFileName, IThumbnailProvider thumbnailProvider, IFileMetadataProvider fileMetadataProvider, Action<Progress>? progressCallback, CancellationToken cancellationToken)
        {
            NamesSeen.Add(info.Name);
            PathsSeen.Add(info.Path);
            var upload = new Upload(info.Copy(), tempFileName, info.Size);
            Uploads.Add(upload);

            return Task.FromResult<IDestinationRevision<string>>(new Receiving(this, upload, info.Copy().WithId(AnswersWithId ?? $"made-{++_made}"), thumbnailProvider, fileMetadataProvider));
        }

        public override Task<IDestinationRevision<string>> CreateRevisionAsync(NodeInfo<string> info, long size, DateTime lastWriteTime, string? tempFileName, IThumbnailProvider thumbnailProvider, IFileMetadataProvider fileMetadataProvider, Action<Progress>? progressCallback, CancellationToken cancellationToken)
        {
            Check(info);
            var upload = new Upload(info.Copy(), tempFileName, size);
            Uploads.Add(upload);

            return Task.FromResult<IDestinationRevision<string>>(new Receiving(this, upload, info.Copy().WithSize(size), thumbnailProvider, fileMetadataProvider));
        }

        public override Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            Check(info);

            return Task.FromResult<ISourceRevision>(new Sending(Info[info.Id!].Size, Content.GetValueOrDefault(info.Id!) ?? [], Sha1.GetValueOrDefault(info.Id!)));
        }

        public override Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
        {
            Check(info);
            NamesSeen.Add(destinationInfo.Name);
            PathsSeen.Add(destinationInfo.Path);
            Moved.Add((info.Copy(), destinationInfo.Copy()));

            return Task.CompletedTask;
        }

        public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            NamesSeen.Add(info.Name);
            PathsSeen.Add(info.Path);
            Deleted.Add(info.Copy());

            return Task.CompletedTask;
        }

        /// <summary>As Proton's client: a name or size told that is not the item's own is "diverged".</summary>
        private void Check(NodeInfo<string> info)
        {
            NamesSeen.Add(info.Name);
            PathsSeen.Add(info.Path);
            Asked.Add(info.Copy());
            var own = Info[info.Id!];
            if (info.Name.Length > 0 && info.Name != own.Name)
            {
                throw new FileSystemClientException<string>("Node name has diverged", FileSystemErrorCode.MetadataMismatch, info.Id);
            }

            if (!own.Attributes.HasFlag(FileAttributes.Directory) && info.Size >= 0 && info.Size != own.Size)
            {
                throw new FileSystemClientException<string>("File size has diverged", FileSystemErrorCode.MetadataMismatch, info.Id);
            }
        }

        private sealed class Receiving(Drive drive, Upload upload, NodeInfo<string> info, IThumbnailProvider thumbnails, IFileMetadataProvider metadata) : IDestinationRevision<string>
        {
            public NodeInfo<string> FileInfo { get; private set; } = info;

            public NodeInfo<string> BackupInfo { get; set; } = NodeInfo<string>.Empty();

            public bool ImmediateHydrationRequired => true;

            public bool ChecksumVerificationEnabled => true;

            public bool CanGetContentStream => false;

            public Stream GetContentStream() => throw new NotSupportedException();

            public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
            {
                // As Proton's uploader: asks for the extras, is told the size beforehand, and may read from the start again.
                upload.Thumbnail = await thumbnails.TryGetThumbnailAsync(512, 100_000, cancellationToken);
                upload.Metadata = await metadata.GetMetadataAsync();
                upload.Tags = await metadata.GetPhotoTagsAsync(cancellationToken);
                upload.LastWriteTimeUtc = metadata.LastWriteTimeUtc;
                upload.Checksum = expectedChecksum;
                Assert.Equal(upload.SizeTold, source.Length);

                if (drive.ReadTwice || drive.BetweenReads is not null)
                {
                    var first = new byte[Math.Min(200_000, (int)source.Length)];
                    await source.ReadExactlyAsync(first, cancellationToken);
                    upload.FirstRead = first;
                    drive.BetweenReads?.Invoke();
                    source.Seek(0, SeekOrigin.Begin);
                }

                var all = new MemoryStream();
                try
                {
                    await source.CopyToAsync(all, cancellationToken);
                }
                catch (IOException ex)
                {
                    // As the SDK does with what the stream it reads from throws: wrapped in an error of its own.
                    throw new InvalidOperationException("The upload failed", ex);
                }

                upload.Content = all.ToArray();
                if (expectedChecksum.Sha1 is { } sha1 && !sha1.Span.SequenceEqual(System.Security.Cryptography.SHA1.HashData(upload.Content)))
                {
                    throw new InvalidDataException("The uploaded bytes differ from the expected SHA-1");
                }
                FileInfo = FileInfo.Copy().WithRevisionId("rev-1");
            }

            public Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken) => Task.FromResult(FileInfo);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class Sending(long size, byte[] content, byte[]? sha1) : ISourceRevision
        {
            public long Size => size;

            public bool CanGetContentStream => false;

            public CancellationToken AbortionToken => CancellationToken.None;

            public DateTime CreationTimeUtc => default;

            public DateTime LastWriteTimeUtc => default;

            public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken) =>
                Task.FromResult(sha1 is null ? FileContentChecksum.Empty : new FileContentChecksum { Sha1 = sha1, Sha1Verified = true });

            public Stream GetContentStream() => throw new NotSupportedException();

            public Task CheckReadabilityAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public async Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
            {
                // As Proton's downloader: block by block, and what the stream it writes to throws comes out wrapped.
                try
                {
                    for (var offset = 0; offset < content.Length; offset += 4 * 1024 * 1024)
                    {
                        await destination.WriteAsync(content.AsMemory(offset, Math.Min(4 * 1024 * 1024, content.Length - offset)), cancellationToken);
                    }
                }
                catch (IOException ex)
                {
                    throw new InvalidOperationException("The download failed", ex);
                }
            }

            public bool TryGetFileHasChanged(out bool hasChanged)
            {
                hasChanged = false;

                return false;
            }

            public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
                Task.FromResult<ReadOnlyMemory<byte>?>(new byte[] { 9, 9, 9 });

            public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(new FileMetadata());

            public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag> { default });

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Factory(IFileSystemClient<string> client) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => client;
    }

    private sealed class Feed : IRemoteEventLogClientFactory, IEventLogClient<string>
    {
        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public void Enable()
        {
        }

        public void Disable()
        {
        }

        public Task GetEventsAsync() => Task.CompletedTask;

        public void Raise(Action acknowledged, params EventLogEntry<string>[] entries) =>
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(entries, acknowledged));
    }

    /// <summary>Anything the tests do not script is not expected to be asked.</summary>
    internal class NotScripted : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);
    }
}
