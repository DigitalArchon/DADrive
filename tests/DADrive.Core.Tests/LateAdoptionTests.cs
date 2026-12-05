// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using System.Security.Cryptography;
using DADrive.Core.Sync;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;

namespace DADrive.Core.Tests;

/// <summary>
/// The layer that takes a file found here for the Drive's file of its name in its place, on its own, with the engine's
/// timing out of it: what a folder's listing and the watcher's side pass on.
/// </summary>
public sealed class LateAdoptionTests : IDisposable
{
    private readonly TestFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    /// <summary>
    /// Live (2026-12-05): the engine read a folder just made while a copy was writing into it, and a file judged half
    /// written went on without the Drive file's content version; the time the copy gave it a moment later made it a
    /// changed file, kept twice. A file whose status changed a moment ago is judged once it has been left alone, and
    /// listed then, never left out (left out in the place of a synced file, the engine took that one for removed).
    /// </summary>
    [Fact]
    public async Task A_file_being_written_when_its_folder_is_listed_is_judged_once_it_is_left_alone()
    {
        var content = RandomNumberGenerator.GetBytes(40_000);
        var path = _folder.Combine("a.txt");
        await File.WriteAllBytesAsync(path, content.AsMemory(0, 20_000), Ct);
        var (late, listing, _) = Setup(("a.txt", content, "r1", "rev1"));
        using var _late = late;

        // The copy goes on while the folder is read, and gives the file its time a moment after its content.
        var copying = Task.Run(
            async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
                await File.WriteAllBytesAsync(path, content, Ct);
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-5));
            },
            Ct);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var entry = Assert.Single(await ListAsync(listing));
        await copying;

        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) >= LateAdoption.SettleFor, "listed before the file was left alone");
        Assert.Equal(("a.txt", Adoption.VersionOf("r1", "rev1"), (long)content.Length), (entry.Name, entry.ContentVersionHint, entry.Size));
        Assert.Equal(File.GetLastWriteTimeUtc(path), entry.LastWriteTimeUtc);
    }

    [Fact]
    public async Task A_file_left_alone_since_it_was_made_is_taken_for_the_Drives_in_the_listing_itself_and_one_that_differs_is_not()
    {
        var same = RandomNumberGenerator.GetBytes(30_000);
        var other = RandomNumberGenerator.GetBytes(30_000);
        await File.WriteAllBytesAsync(_folder.Combine("same.bin"), same, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("other.bin"), other, Ct);
        await Task.Delay(LateAdoption.SettleFor + TimeSpan.FromMilliseconds(300), Ct);
        var (late, listing, told) = Setup(("same.bin", same, "r1", "rev1"), ("other.bin", RandomNumberGenerator.GetBytes(30_000), "r2", "rev2"));
        using var _ = late;

        var listed = (await ListAsync(listing)).ToDictionary(e => e.Name);
        Assert.Equal(Adoption.VersionOf("r1", "rev1"), listed["same.bin"].ContentVersionHint);
        Assert.Equal(0, listed["other.bin"].ContentVersionHint);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        Assert.Empty(told);
    }

    /// <summary>
    /// Live (2026-12-05): a copy made a folder and a file in it at once; the watcher found the file in the new folder and
    /// told of it only as changed, as it was written on, and the engine took it in from that as a file of its own, kept
    /// twice. A file never seen before is judged when first told of as changed too; one seen before goes on at once.
    /// </summary>
    [Fact]
    public async Task A_file_never_seen_before_first_told_of_as_changed_is_judged_as_a_new_file_is()
    {
        var content = RandomNumberGenerator.GetBytes(30_000);
        await File.WriteAllBytesAsync(_folder.Combine("found.bin"), content, Ct);
        await File.WriteAllBytesAsync(_folder.Combine("known.bin"), content, Ct);
        var known = Stat("known.bin").Id;
        var watcher = new Watcher();
        var (late, _, told) = Setup(watcher, id => id == known, ("found.bin", content, "r1", "rev1"), ("known.bin", content, "r2", "rev2"));
        using var _ = late;

        watcher.Tell(Changed("found.bin"), Changed("known.bin"));
        await WaitAsync(() => told.Count == 2, "both passed on");

        // The one seen before at once, as it is; the other once left alone, as the Drive's.
        Assert.Equal(("known.bin", 0L), (told[0].Name, told[0].ContentVersionHint));
        Assert.Equal(("found.bin", Adoption.VersionOf("r1", "rev1")), (told[1].Name, told[1].ContentVersionHint));
    }

    private EventLogEntry<long> Changed(string name)
    {
        var stat = Stat(name);

        return new EventLogEntry<long>(EventLogChangeType.Changed)
        {
            Id = stat.Id,
            ParentId = 1,
            Name = name,
            Path = name,
            Size = stat.Size,
            LastWriteTimeUtc = stat.LastWriteTimeUtc,
            Attributes = FileAttributes.Normal,
        };
    }

    private NodeStat Stat(string name)
    {
        using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, _folder.Combine(name));

        return LinuxFs.Describe(fd);
    }

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30), $"Timed out waiting for: {what}");
            await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        }
    }

    private (LateAdoption Late, IFileSystemClient<long> Listing, List<EventLogEntry<long>> Told) Setup(params (string Name, byte[] Content, string Id, string Revision)[] onDrive) =>
        Setup(new Watcher(), null, onDrive);

    private (LateAdoption Late, IFileSystemClient<long> Listing, List<EventLogEntry<long>> Told) Setup(Watcher watcher, Func<long, bool>? seenBefore, params (string Name, byte[] Content, string Id, string Revision)[] onDrive)
    {
        var drive = new Scripted<string>
        {
            Children = [.. onDrive.Select(f => NodeInfo<string>.File().WithId(f.Id).WithParentId("root").WithName(f.Name)
                .WithRevisionId(f.Revision).WithSize(f.Content.Length).WithSha1Digest(Convert.ToHexString(SHA1.HashData(f.Content))))],
        };
        var late = new LateAdoption(() => drive, "root", _folder.Path, (_, _, _) => false, null, NullLogger.Instance, seenBefore: seenBefore);
        var here = new Scripted<long>
        {
            Children = [.. Directory.GetFiles(_folder.Path).Select(p =>
            {
                using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, p);
                var stat = LinuxFs.Describe(fd);

                return NodeInfo<long>.File().WithId(stat.Id).WithParentId(1).WithName(Path.GetFileName(p)).WithSize(stat.Size).WithLastWriteTimeUtc(stat.LastWriteTimeUtc);
            })],
        };

        var told = new List<EventLogEntry<long>>();
        var events = late.OverHere(watcher).Create();
        events.LogEntriesReceived += (_, args) =>
        {
            lock (told)
            {
                told.AddRange(args.Entries);
            }
        };
        events.Enable(new Root(1, _folder.Path));

        return (late, late.OverHere(new Files(here)).CreateClassicClient(), told);
    }

    private async Task<List<NodeInfo<long>>> ListAsync(IFileSystemClient<long> client)
    {
        var listed = new List<NodeInfo<long>>();
        await foreach (var entry in client.EnumerateAsync(NodeInfo<long>.Directory().WithId(1).WithPath(_folder.Path), Ct))
        {
            listed.Add(entry);
        }

        return listed;
    }

    private sealed record Root(long Id, string Path) : IRootDirectory<long>;

    /// <summary>A watcher that tells of what the test says, and of nothing itself.</summary>
    private sealed class Watcher : ILocalEventLogClientFactory, IRootableEventLogClient<long>
    {
        public event EventHandler<EventLogEntriesReceivedEventArgs<long>>? LogEntriesReceived;

        public void Tell(params EventLogEntry<long>[] entries) => LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<long>(entries, null));

        public IRootableEventLogClient<long> Create() => this;

        public void Enable(IRootDirectory<long> rootDirectory)
        {
        }

        public void Disable()
        {
        }
    }

    private sealed class Files(IFileSystemClient<long> client) : ILocalFileSystemClientFactory
    {
        public IFileSystemClient<long> CreateClassicClient() => client;

        public IFileSystemClient<long> CreateOnDemandHydrationClient() => client;

        public IPhotoFileSystemClient<long> CreatePhotoClient() => throw new NotSupportedException();
    }

    /// <summary>One folder's listing as the test sets it.</summary>
    private sealed class Scripted<TId>() : FileSystemClientDecoratorBase<TId>(DispatchProxy.Create<IFileSystemClient<TId>, NotScripted>())
        where TId : IEquatable<TId>
    {
        public List<NodeInfo<TId>> Children { get; init; } = [];

        public override async IAsyncEnumerable<NodeInfo<TId>> EnumerateAsync(NodeInfo<TId> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (var child in Children)
            {
                yield return child.Copy();
            }
        }
    }

    private class NotScripted : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);
    }
}
