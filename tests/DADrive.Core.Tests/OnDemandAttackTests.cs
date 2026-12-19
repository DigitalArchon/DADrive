// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DADrive.Core.Backend;
using DADrive.Core.OnDemand;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem.OnDemand;

namespace DADrive.Core.Tests;

/// <summary>
/// The download attacks of the hostile-server suites (<see cref="HostileServerContentTests"/>, <see cref="HostileServerKeyTests"/>,
/// <see cref="HostileServerVersionTests"/>, <see cref="SignedContentTests"/>), each made by opening the file where a folder
/// with files on demand is shown. A fetch is a download by Proton's engine, checked as one; what matters here is what the
/// program that opened the file was given: each time an error and none of the file. Nothing of it is left in the store
/// (the folder DA Drive keeps behind the mount), the file is still on the Drive only, and the user is told that it did not
/// open (for most, that it did not pass DA Drive's checks). Then the server answers honestly again, and the same program
/// opening the file again is given the genuine one: the open failed for the attack, and the attack did not spoil the file
/// for later. Through the whole service and the real mount, with a program of its own (cat) as the reader: skipped where
/// FUSE cannot be mounted by a user.
/// </summary>
public abstract class OnDemandAttackTestsBase : HostileServerTestsBase
{
    private protected static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    private protected const string NeedsMount = "Needs /dev/fuse, fusermount3 and the built mount program";

    /// <summary>What the user is told of a file that did not open because it did not pass the checks.</summary>
    private protected const string NotPassed = "it did not pass DA Drive's checks, and nothing of it was given to the program.";

    /// <summary>The service, and a Drive folder it made, which it has not read anything of since.</summary>
    private protected async Task<(DADriveService Service, string Remote)> ServiceWithFolderAsync()
    {
        var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);

        return (service, remote);
    }

    /// <summary>
    /// The Drive folder shown with files on demand, once it is mounted and the engine knows each file named (a program
    /// may open them from then on): where it is shown, and its store.
    /// </summary>
    private protected Task<(string Place, string Store)> ShowAsync(DADriveService service, string remote, params string[] names)
        => ShowWithRulesAsync(service, remote, null, names);

    private protected async Task<(string Place, string Store)> ShowWithRulesAsync(DADriveService service, string remote, string? rules, params string[] names)
    {
        var place = Drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(place, remote, "Sync", Ct, exclusions: rules);
        await Drive.WaitUntilAsync(
            () => service.GetState().Folders.Single(f => f.Id == added.Id).OnDemand?.Mount == MountState.Mounted && names.All(n => File.Exists(Path.Combine(place, n))),
            "the folder mounted, with the Drive's files");
        await Drive.WaitUntilAsync(
            async () => (await service.ItemStatesAsync(place, Ct)).Items is var items && names.All(items.ContainsKey),
            "the files known to the engine");

        return (place, Drive.Paths.OnDemandStoreOf(added.Id));
    }

    /// <summary>What a program reading a file through the mount was given: how it ended, what it read, and what it said.</summary>
    private protected sealed record Reading(int ExitCode, byte[] Output, string Error);

    /// <summary>Starts a program of its own (cat) reading a file, as any program would.</summary>
    private protected static Process StartReading(string path, bool writable = false)
    {
        // A writable descriptor still exercises full hydration. A read-only open checks
        // the manifest before asking for any blocks and never writes to the store.
        var start = new ProcessStartInfo(writable ? "bash" : "cat") { RedirectStandardOutput = true, RedirectStandardError = true };
        if (writable)
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("exec cat 0<> \"$1\"");
            start.ArgumentList.Add("read");
        }
        start.ArgumentList.Add(path);

        return DADrive.Sync.Linux.Tests.Programs.Start(start);
    }

    /// <summary>Waits for a program reading a file to end (within a limit, past which it is ended): what it was given.</summary>
    private protected static async Task<Reading> EndedAsync(Process reading)
    {
        using (reading)
        {
            using var output = new MemoryStream();
            var copied = reading.StandardOutput.BaseStream.CopyToAsync(output, Ct);
            var said = reading.StandardError.ReadToEndAsync(Ct);
            try
            {
                await reading.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct);
            }
            catch (TimeoutException)
            {
                reading.Kill();
                throw;
            }

            await copied;

            return new Reading(reading.ExitCode, output.ToArray(), await said);
        }
    }

    private protected static Task<Reading> ReadAsync(string path) => EndedAsync(StartReading(path));

    /// <summary>
    /// Whether a program is waiting in its open of a file through the mount: in the openat system call (257 on x86-64),
    /// asleep in FUSE's wait for the mount's answer.
    /// </summary>
    /// <summary>
    /// Whether the program is asleep in an open (openat), waiting on the mount. Not by the kernel function it waits in
    /// (<c>wchan</c>): it was <c>request_wait_answer</c> on Fedora's kernel, and not on CachyOS's, built with another
    /// compiler, where the test then waited for something that had long happened.
    /// </summary>
    private protected static bool IsOpening(Process program)
    {
        try
        {
            return File.ReadAllText($"/proc/{program.Id}/syscall").StartsWith("257 ", StringComparison.Ordinal)
                && File.ReadLines($"/proc/{program.Id}/status").Any(line => line.StartsWith("State:", StringComparison.Ordinal) && (line.Contains("(sleeping)", StringComparison.Ordinal) || line.Contains("(disk sleep)", StringComparison.Ordinal)));
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// The program opening the file is told of an error and given none of it; the file is still on the Drive only, and
    /// nothing of what came is left in the store; the user is told why it did not open.
    /// </summary>
    private protected async Task AssertRefusedAsync(DADriveService service, string place, string store, string name, long driveSize)
    {
        var began = Stopwatch.GetTimestamp();
        var read = await ReadAsync(Path.Combine(place, name));
        var took = Stopwatch.GetElapsedTime(began);
        AssertGivenNothing(read);
        Assert.True(read.Error.EndsWith(": Input/output error\n", StringComparison.Ordinal), $"after {took.TotalSeconds:F1} s the program said: {read.Error}\n{Problems()}");

        AssertOnTheDriveOnly(store, name, driveSize);
        Assert.Equal("away", (await service.ItemStatesAsync(place, Ct)).Items[name].Availability);
        // Said to the user once DA Drive has looked at whether the file is held, which may be just after the program's error.
        await Drive.WaitUntilAsync(() => service.GetState().OpenFailures?.Any(f => f.Path == Path.Combine(place, name) && f.Why == NotPassed) == true, $"the user told {name} did not pass the checks");
    }

    /// <summary>The program was told of an error, and read nothing.</summary>
    private protected static void AssertGivenNothing(Reading read)
    {
        Assert.True(read.ExitCode != 0, "the program was given the file");
        Assert.True(read.Output.Length == 0, $"the program read {read.Output.Length} bytes");
    }

    /// <summary>The service's last warnings and errors, for a failure's message.</summary>
    private protected string Problems() =>
        string.Join('\n', Drive.Log.Lines.Where(l => l.Contains(" Warning ", StringComparison.Ordinal) || l.Contains(" Error ", StringComparison.Ordinal) || l.Contains("ydration", StringComparison.Ordinal)).TakeLast(30));

    /// <summary>
    /// The file is a placeholder in the store, empty, with the Drive's size in its state; and no other file in the store
    /// holds anything, but those named (fetched before).
    /// </summary>
    private protected static void AssertOnTheDriveOnly(string store, string name, long driveSize, params string[] fetched)
    {
        var file = Path.Combine(store, name);
        Assert.Equal(0, new FileInfo(file).Length);
        Assert.Equal(driveSize, StateOf(file).DriveSize);
        Assert.All(
            Directory.EnumerateFiles(store, "*", SearchOption.AllDirectories).Where(f => !fetched.Contains(Path.GetRelativePath(store, f))),
            f => Assert.True(new FileInfo(f).Length == 0, $"{Path.GetRelativePath(store, f)} holds {new FileInfo(f).Length} bytes"));
    }

    /// <summary>Opened as DA Drive opens it: File.OpenHandle takes a shared flock, which fails while freeing space holds the file's exclusive one.</summary>
    private protected static OnDemandState StateOf(string storeFile)
    {
        using var file = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, storeFile, DADrive.Sync.Linux.Interop.Libc.O_RDONLY | DADrive.Sync.Linux.Interop.Libc.O_NONBLOCK, "open");
        Assert.True(OnDemandState.TryRead(file.Value, out var state));

        return state;
    }

    /// <summary>The server answers honestly again: the program opening the file again is given the genuine one.</summary>
    private protected static async Task AssertReadWholeAsync(string place, string name, byte[] content)
    {
        var read = await ReadAsync(Path.Combine(place, name));
        Assert.True(read.ExitCode == 0, $"the genuine file did not open: {read.Error}");
        Assert.True(content.AsSpan().SequenceEqual(read.Output), $"{read.Output.Length} bytes read, not the {content.Length} of the genuine file");
    }

    /// <summary>Every block a version lists, as it lists them (to put back what was changed).</summary>
    private protected static FakeDrive.Block[] BlocksOf(FakeDrive.Revision revision) =>
        [.. revision.Blocks.Values.Select(b => new FakeDrive.Block { Index = b.Index, BlobId = b.BlobId, EncSignature = b.EncSignature })];

    private protected static void PutBack(FakeDrive.Revision revision, FakeDrive.Block[] blocks)
    {
        revision.Blocks.Clear();
        foreach (var block in blocks)
        {
            revision.Blocks[block.Index] = block;
        }
    }
}

/// <summary>A file's blocks: reordered, cut off, unsigned, signed by the server, or a thumbnail passed off as one.</summary>
public sealed class OnDemandBlockAttackTests : OnDemandAttackTestsBase
{
    private const int BlockSize = 4 * 1024 * 1024;

    [Fact]
    [Trait("Attack", "C1")]
    public async Task Blocks_put_in_another_order_give_the_program_an_error_and_leave_the_file_on_the_Drive_only()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        var (fileId, content) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);
        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");

        // The signed details (with the SHA-1) and the signed list of the blocks' hashes are as they were: both say the
        // order is wrong.
        var revision = Server.Find(fileId)!.Active!;
        SwapFirstTwoBlocks(revision);
        await AssertRefusedAsync(service, place, store, "Ledger.bin", content.Length);

        SwapFirstTwoBlocks(revision);
        await AssertReadWholeAsync(place, "Ledger.bin", content);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task Blocks_put_in_another_order_with_the_signed_details_taken_away_are_refused_by_the_signed_list_of_blocks_alone()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;

        // From another of the user's devices, and changed before DA Drive here ever reads it: one that has seen its signed
        // details holds it for their being gone, before any download (see HostileServerVersionTests).
        await using var device = await Drive.SignInAsync();
        var (fileId, content) = await UploadAsync(device, remote, "Ledger.bin", blocks: 3);
        var revision = Server.Find(fileId)!.Active!;
        var details = revision.XAttr;
        SwapFirstTwoBlocksAndDropAttributes(revision);

        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");
        var shownSize = new FileInfo(Path.Combine(place, "Ledger.bin")).Length;
        await AssertRefusedAsync(service, place, store, "Ledger.bin", shownSize);

        SwapFirstTwoBlocks(revision);
        revision.XAttr = details;
        await AssertReadWholeAsync(place, "Ledger.bin", content);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task A_cut_off_last_block_gives_the_program_an_error_and_leaves_the_file_on_the_Drive_only()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        var (fileId, content) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);
        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");

        var revision = Server.Find(fileId)!.Active!;
        var blocks = BlocksOf(revision);
        revision.Blocks.Remove(3);
        await AssertRefusedAsync(service, place, store, "Ledger.bin", content.Length);

        PutBack(revision, blocks);
        await AssertReadWholeAsync(place, "Ledger.bin", content);
    }

    [Fact]
    [Trait("Attack", "C2")]
    public async Task A_file_without_its_manifest_signature_gives_the_program_an_error_and_stays_on_the_Drive_only()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        var (fileId, content) = await UploadAsync(service, remote, "Ledger.bin", blocks: 2);
        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");

        var revision = Server.Find(fileId)!.Active!;
        var signature = revision.ManifestSignature;
        revision.ManifestSignature = null;
        await AssertRefusedAsync(service, place, store, "Ledger.bin", content.Length);

        revision.ManifestSignature = signature;
        await AssertReadWholeAsync(place, "Ledger.bin", content);
    }

    [Fact]
    [Trait("Attack", "C3")]
    public async Task Blocks_signed_anew_by_a_key_the_server_listed_for_your_address_give_the_program_an_error()
    {
        Assert.SkipUnless(CanMount, NeedsMount);

        // A key of the server's listed for the address, which the user never had (see HostileServerKeyTests).
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        Drive.Proton.ExtraAddressKeys.Add(new JsonObject
        {
            ["ID"] = "server-key",
            ["Version"] = 3,
            ["Primary"] = 0,
            ["Active"] = 1,
            ["Flags"] = 3,
            ["PrivateKey"] = ServerCrypto.Locked(serverKey, "unknown to the user"),
        });
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        var (fileId, content) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);
        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");

        var revision = Server.Find(fileId)!.Active!;
        var signature = revision.ManifestSignature;
        SwapFirstTwoBlocks(revision);
        revision.ManifestSignature = ServerCrypto.SignDetached(serverKey, ServerCrypto.Manifest(Server, revision));
        await AssertRefusedAsync(service, place, store, "Ledger.bin", content.Length);

        SwapFirstTwoBlocks(revision);
        revision.ManifestSignature = signature;
        await AssertReadWholeAsync(place, "Ledger.bin", content);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task A_thumbnail_listed_as_the_files_first_block_gives_the_program_an_error()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;

        // Uploaded with a thumbnail, as Proton's own apps upload pictures: through Proton's SDK (see SignedContentTests).
        await using var device = await Drive.SignInAsync();
        var content = RandomNumberGenerator.GetBytes((5 * 1024 * 1024) + 7);
        var extras = new SignedContentTests.Extras(RandomNumberGenerator.GetBytes(3000));
        var client = device.FileSystemClients.CreateClient(new Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientParameters(device.VolumeId, device.ShareId));
        var info = Proton.Drive.Sdk.Sync.Shared.FileSystem.NodeInfo<string>.File().WithParentId(remote).WithName("photo.jpg").WithSize(content.Length).WithLastWriteTimeUtc(extras.LastWriteTimeUtc);
        await using (var upload = await client.CreateFileAsync(info, null, extras, extras, null, Ct))
        {
            await upload.WriteContentAsync(new MemoryStream(content), Proton.Drive.Sdk.Sync.Shared.FileSystem.FileContentChecksum.Empty, Ct);
            await upload.FinishAsync(Proton.Drive.Sdk.Sync.Shared.FileSystem.FileContentChecksum.Empty, Ct);
        }

        var (place, store) = await ShowAsync(service, remote, "photo.jpg");

        // The manifest checks out as before; the content is not as signed.
        Server.ThumbnailsAsBlocks = true;
        try
        {
            await AssertRefusedAsync(service, place, store, "photo.jpg", content.Length);
        }
        finally
        {
            Server.ThumbnailsAsBlocks = false;
        }

        await AssertReadWholeAsync(place, "photo.jpg", content);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task While_a_tampered_file_is_being_fetched_no_program_is_given_any_of_it()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        var (fileId, content) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);
        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");
        var revision = Server.Find(fileId)!.Active!;
        SwapFirstTwoBlocks(revision);

        // The last block is held back by the server: the first two (in the wrong order) have come by then.
        var last = "/storage/blobs/" + revision.Blocks[3].BlobId;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Drive.Proton.HoldAnswer = request =>
        {
            if (request.RequestUri!.AbsolutePath != last)
            {
                return null;
            }

            asked.TrySetResult();

            return release.Task;
        };

        Process first;
        Process second;
        try
        {
            first = StartReading(Path.Combine(place, "Ledger.bin"), writable: true);
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

            // A second program opening the file meanwhile waits for the same fetch. Neither has been given anything,
            // and the file in the store is still one on the Drive only, whatever has been written into it so far.
            second = StartReading(Path.Combine(place, "Ledger.bin"), writable: true);
            await Drive.WaitUntilAsync(() => IsOpening(second), "the second program in its open of the file");
            Assert.True(IsOpening(first), "the first program is no longer in its open of the file");

            // The two blocks that came are in the store's file by now, in the server's order; the file still says that
            // its content is on the Drive only, and the mount shows it as such.
            var held = Path.Combine(store, "Ledger.bin");
            await Drive.WaitUntilAsync(() => new FileInfo(held).Length == 2 * BlockSize, () => $"the first two blocks written into the store ({new FileInfo(held).Length} bytes)");
            Assert.Equal(content.Length, StateOf(held).DriveSize);
            Assert.Equal(content.Length, new FileInfo(Path.Combine(place, "Ledger.bin")).Length);
            Assert.True(IsOpening(first) && IsOpening(second), "a program's open ended while the file was being fetched");
        }
        finally
        {
            Drive.Proton.HoldAnswer = null;
            release.TrySetResult();
        }

        foreach (var reading in (Reading[])[await EndedAsync(first), await EndedAsync(second)])
        {
            AssertGivenNothing(reading);
        }

        AssertOnTheDriveOnly(store, "Ledger.bin", content.Length);
        SwapFirstTwoBlocks(revision);
        await AssertReadWholeAsync(place, "Ledger.bin", content);
    }
}

/// <summary>Blocks that do not decrypt.</summary>
public sealed class OnDemandUndecryptableBlockTests : OnDemandAttackTestsBase
{
    /// <summary>
    /// A block that does not decrypt: one byte of its stored ciphertext changed (the server lists the hash of what it now
    /// holds), or a block of another of the user's files, genuine and signed, put in the file's place. Each is a failed
    /// check, said at once (engine patch 36). Proton's download took such a block for a dropped line (its SDK pauses the
    /// download, and Proton's sync client resumed it a minute later, five times): the program waited that minute with
    /// nothing arriving, and was told the fetch timed out, and the user that nothing had arrived.
    /// </summary>
    [Fact]
    [Trait("Attack", "C1")]
    public async Task A_block_altered_on_the_server_or_taken_from_another_file_is_refused_at_once_as_a_failed_check()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        var (alteredId, altered) = await UploadAsync(service, remote, "Altered.bin", blocks: 3);
        var (mixedId, mixed) = await UploadAsync(service, remote, "Mixed.bin", blocks: 3);
        var (otherId, other) = await UploadAsync(service, remote, "Other.bin", blocks: 2);
        var (place, store) = await ShowAsync(service, remote, "Altered.bin", "Mixed.bin", "Other.bin");

        var blob = Server.Find(alteredId)!.Active!.Blocks[2].BlobId;
        var stored = Server.Blob(blob);
        var changed = stored.ToArray();
        changed[changed.Length / 2] ^= 0x01;
        Server.ReplaceBlob(blob, changed);

        var revision = Server.Find(mixedId)!.Active!;
        var blocks = BlocksOf(revision);
        revision.Blocks[2].BlobId = Server.Find(otherId)!.Active!.Blocks[1].BlobId;

        // Refused as any other failed check is, and well inside the minute Proton's download waited before.
        foreach (var (name, size) in new (string, long)[] { ("Altered.bin", altered.Length), ("Mixed.bin", mixed.Length) })
        {
            var began = Stopwatch.GetTimestamp();
            await AssertRefusedAsync(service, place, store, name, size);
            Assert.True(Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(30), $"{name} was refused only after {Stopwatch.GetElapsedTime(began).TotalSeconds:F0} s");
        }

        Server.ReplaceBlob(blob, stored);
        PutBack(revision, blocks);
        await AssertReadWholeAsync(place, "Altered.bin", altered);
        await AssertReadWholeAsync(place, "Mixed.bin", mixed);
        await AssertReadWholeAsync(place, "Other.bin", other);
    }
}

/// <summary>
/// Versions: an earlier one's content answered for the current one, a tampered new one of a file on the Drive only or of
/// one fetched, an earlier one put back; and what the mount shows of a file (its signed size and time), or does not show
/// (a file the server planted).
/// </summary>
public sealed class OnDemandVersionAttackTests : OnDemandAttackTestsBase
{
    [Theory]
    [InlineData("its signed details are gone, and its version is older than one seen before for it or cannot be told from one", "signed details")]
    [InlineData("its name is older than one seen before for it", "name on the Drive")]
    [InlineData("could not be verified", "signature")]
    public void The_notice_does_not_offer_to_accept_an_item_that_is_not_a_restored_version(string reason, string explanation)
    {
        var why = DADriveService.HeldOpenWhy(reason);
        Assert.Contains(explanation, why, StringComparison.Ordinal);
        Assert.DoesNotContain("I put it back", why, StringComparison.Ordinal);
        Assert.DoesNotContain("use it anyway", why, StringComparison.Ordinal);
    }

    private const string LastYear = "the ledger as it was a year ago";
    private const string ThisYear = "the ledger as it is now, with this year's entries";

    /// <summary>A file of two versions, last year's ledger and this year's, uploaded from another of the user's devices.</summary>
    private async Task<FakeDrive.Node> LedgerAsync(IDriveBackend device, string remote)
    {
        var sources = Directory.CreateDirectory(Drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "Ledger.txt"), LastYear);
        await device.Browser.UploadAsync(Path.Combine(sources, "Ledger.txt"), remote, null, Ct);
        var fileId = (await device.Browser.ListAsync(remote, Ct)).Single(i => i.Name == "Ledger.txt").Id;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "Ledger v2.txt"), ThisYear);
        await device.Browser.UploadNewVersionAsync(fileId, Path.Combine(sources, "Ledger v2.txt"), null, Ct);
        var file = Server.Find(fileId)!;
        Assert.Equal(2, file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft));

        return file;
    }

    /// <summary>
    /// The earlier version's blocks and the signature over them, both genuine, answered for the current version, whose
    /// own signed details (its size and SHA-1) are as they were: only those say it is not this version. The earlier
    /// version is shorter.
    /// </summary>
    [Fact]
    [Trait("Attack", "D4")]
    public async Task An_earlier_versions_content_answered_for_the_current_one_gives_the_program_an_error()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        await using var device = await Drive.SignInAsync();
        var file = await LedgerAsync(device, remote);
        var (place, store) = await ShowAsync(service, remote, "Ledger.txt");

        var (earlier, current) = (file.Revisions.First(r => r.State == FakeDrive.RevisionState.Obsolete), file.Active!);
        var (blocks, signature, size) = (BlocksOf(current), current.ManifestSignature, current.EncryptedSize);
        PutBack(current, BlocksOf(earlier));
        current.ManifestSignature = earlier.ManifestSignature;
        current.EncryptedSize = earlier.EncryptedSize;
        await AssertRefusedAsync(service, place, store, "Ledger.txt", Encoding.UTF8.GetByteCount(ThisYear));

        PutBack(current, blocks);
        current.ManifestSignature = signature;
        current.EncryptedSize = size;
        await AssertReadWholeAsync(place, "Ledger.txt", Encoding.UTF8.GetBytes(ThisYear));
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task A_tampered_new_version_of_a_file_on_the_Drive_only_gives_the_program_an_error()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        await using var device = await Drive.SignInAsync();
        var (fileId, _) = await UploadAsync(device, remote, "Ledger.bin", blocks: 1);
        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");

        // A new version from the other device, three blocks long, which the server then answers with two of its blocks
        // in each other's place. The placeholder takes its signed size: the engine has taken the new version.
        var (source, content) = await SourceAsync("Ledger v2.bin", blocks: 3);
        await device.Browser.UploadNewVersionAsync(fileId, source, null, Ct);
        var revision = Server.Find(fileId)!.Active!;
        SwapFirstTwoBlocks(revision);
        await Drive.WaitUntilAsync(() => StateOf(Path.Combine(store, "Ledger.bin")).DriveSize == content.Length, "the placeholder at the new version's size");

        await AssertRefusedAsync(service, place, store, "Ledger.bin", content.Length);

        SwapFirstTwoBlocks(revision);
        await AssertReadWholeAsync(place, "Ledger.bin", content);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task A_tampered_new_version_of_a_fetched_file_leaves_the_one_here_as_it_was()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        await using var device = await Drive.SignInAsync();
        var (fileId, original) = await UploadAsync(device, remote, "Ledger.bin", blocks: 1);
        var (place, store) = await ShowAsync(service, remote, "Ledger.bin");
        await AssertReadWholeAsync(place, "Ledger.bin", original);

        // A file whose content is here gets a newer version as any download: refused, it leaves the one here as it was.
        var (source, _) = await SourceAsync("Ledger v2.bin", blocks: 3);
        await device.Browser.UploadNewVersionAsync(fileId, source, null, Ct);
        SwapFirstTwoBlocks(Server.Find(fileId)!.Active!);
        await Drive.WaitUntilAsync(
            () => service.GetState().Activity.Any(a => a.Name == "Ledger.bin" && a.Direction == TransferDirection.Download && a.Status == ActivityStatus.Failed),
            "the new version refused");

        await AssertReadWholeAsync(place, "Ledger.bin", original);
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(store, "Ledger.bin"), Ct));
        Assert.Null(StateOf(Path.Combine(store, "Ledger.bin")).DriveSize);
        Assert.Equal("here", (await service.ItemStatesAsync(place, Ct)).Items["Ledger.bin"].Availability);
        Assert.Equal(["Ledger.bin"], Directory.EnumerateFiles(store, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(store, f)));
    }

    /// <summary>
    /// An earlier version made current again, its details genuinely signed by the user, hours ago: held, as in a folder
    /// synced in full (see HostileServerTests, D4). The file keeps the newer version's size and stays on the Drive only;
    /// a program opening it is given an error, neither the earlier version nor anything else (the file is no longer
    /// read from the Drive while it is held). Once the user says they restored it themselves (as on the web), it opens as
    /// the earlier version.
    /// </summary>
    [Fact]
    [Trait("Attack", "D4")]
    public async Task An_earlier_version_put_back_as_the_current_one_is_held_and_the_program_is_given_none_of_it()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        await using var device = await Drive.SignInAsync();
        var file = await LedgerAsync(device, remote);
        var (place, store) = await ShowAsync(service, remote, "Ledger.txt");

        var earlier = file.Revisions.First(r => r.State == FakeDrive.RevisionState.Obsolete);
        using var addressKey = Drive.Proton.UnlockedAddressKey();
        var lastYear = Encoding.UTF8.GetBytes(LastYear);
        var details = "{\"Common\":{\"Size\":" + lastYear.Length + ",\"Digests\":{\"SHA1\":\"" + Convert.ToHexStringLower(SHA1.HashData(lastYear)) + "\"}}}";
        Server.ReplayAsNewRevision(file, replay =>
        {
            PutBack(replay, BlocksOf(earlier));
            replay.ManifestSignature = earlier.ManifestSignature;
            replay.EncryptedSize = earlier.EncryptedSize;
            replay.XAttr = ServerCrypto.EncryptToLocked(file.NodeKey, Encoding.UTF8.GetBytes(details), addressKey, DateTimeOffset.UtcNow.AddHours(-3));
        });

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == file.Id) == true, "the earlier version held");
        Assert.Equal("rolled-back", service.GetState().HeldDriveItems!.Single(i => i.Id == file.Id).Reason);
        Assert.Equal(Encoding.UTF8.GetByteCount(ThisYear), new FileInfo(Path.Combine(place, "Ledger.txt")).Length);
        Assert.Equal(Encoding.UTF8.GetByteCount(ThisYear), StateOf(Path.Combine(store, "Ledger.txt")).DriveSize);
        var read = await ReadAsync(Path.Combine(place, "Ledger.txt"));
        AssertGivenNothing(read);
        AssertOnTheDriveOnly(store, "Ledger.txt", Encoding.UTF8.GetByteCount(ThisYear));
        // The user is told it is held, and why: it was "could not be downloaded".
        await Drive.WaitUntilAsync(() => service.GetState().OpenFailures?.Any(f => f.Path == Path.Combine(place, "Ledger.txt")) == true, "the user told it did not open");
        Assert.StartsWith("it is held: an earlier version of it was put back as the current one", service.GetState().OpenFailures!.First(f => f.Path == Path.Combine(place, "Ledger.txt")).Why, StringComparison.Ordinal);

        service.AcceptHeldDriveItem(file.Id);
        await Drive.WaitUntilAsync(() => StateOf(Path.Combine(store, "Ledger.txt")).DriveSize == lastYear.Length, "the placeholder at the earlier version's size");
        await AssertReadWholeAsync(place, "Ledger.txt", lastYear);

        await service.SignOutAsync(Ct);
        Assert.Null(service.GetState().OpenFailures);
    }

    [Fact]
    [Trait("Attack", "E2")]
    public async Task The_mount_shows_the_signed_size_and_time_whatever_the_server_says()
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        await using var device = await Drive.SignInAsync();
        var (fileId, content) = await UploadAsync(device, remote, "Report.pdf", blocks: 1);
        var signed = (await device.Browser.ListAsync(remote, Ct)).Single(i => i.Id == fileId);
        Assert.Equal(content.Length, signed.Size);

        // The size and time the server keeps beside a file are its own, unsigned.
        var file = Server.Find(fileId)!;
        file.ModifyTime = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
        file.Active!.EncryptedSize = 12;
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);

        var (place, _) = await ShowAsync(service, remote, "Report.pdf");
        var shown = new FileInfo(Path.Combine(place, "Report.pdf"));
        Assert.Equal((content.Length, signed.ModifiedUtc), (shown.Length, (DateTime?)shown.LastWriteTimeUtc));
        await AssertReadWholeAsync(place, "Report.pdf", content);
    }

    /// <summary>
    /// B1: a file "signed by you" with a key of the server's. B2: one "uploaded anonymously", signed with a key that is not
    /// its folder's. Held, as in a folder synced in full: never shown where the folder is, so no program can open it; a
    /// file made the same way but signed with the user's own key is shown, and opens.
    /// </summary>
    [Theory]
    [InlineData(FakeProton.Email)]
    [InlineData(null)]
    [Trait("Attack", "B1")]
    [Trait("Attack", "B2")]
    public async Task A_file_the_server_planted_is_held_and_never_shown_where_the_folder_is(string? signatureEmail)
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (service, remote) = await ServiceWithFolderAsync();
        await using var _ = service;
        var (place, store) = await ShowAsync(service, remote);

        using var serverKey = ServerCrypto.NewKey(signatureEmail ?? "anonymous@proton.invalid");
        var planted = ServerCrypto.PlantFile(Server, remote, "Invoice.pdf", RandomNumberGenerator.GetBytes(3000), serverKey, signatureEmail);
        using var addressKey = Drive.Proton.UnlockedAddressKey();
        var genuine = RandomNumberGenerator.GetBytes(3000);
        ServerCrypto.PlantFile(Server, remote, "Genuine.pdf", genuine, addressKey, FakeProton.Email);

        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(place, "Genuine.pdf")) && service.GetState().HeldDriveItems?.Count > 0, "both files seen");
        Assert.Equal(planted.Id, Assert.Single(service.GetState().HeldDriveItems!).Id);
        Assert.Equal(["Genuine.pdf"], Directory.EnumerateFileSystemEntries(place).Select(Path.GetFileName));
        Assert.False(File.Exists(Path.Combine(store, "Invoice.pdf")));
        var read = await ReadAsync(Path.Combine(place, "Invoice.pdf"));
        AssertGivenNothing(read);
        Assert.EndsWith(": No such file or directory\n", read.Error, StringComparison.Ordinal);
        await AssertReadWholeAsync(place, "Genuine.pdf", genuine);
    }
}
