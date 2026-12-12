// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Adapter.OnDemandHydration;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A file opened in the moment between its arrival in the store and the engine writing down that it made it: the
/// engine refuses to fetch a file it does not know yet. The order is forced here (an engine that refuses a set number
/// of times), as load alone made it on the lab's machines.
/// </summary>
public sealed class OnDemandNotReadyTests
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    [Fact]
    public async Task A_file_the_engine_does_not_know_yet_is_asked_for_again_until_it_does()
    {
        using var folder = new TestFolder();
        var store = new OnDemandStore(folder.Path, NullLogger.Instance);
        var inode = Placeholder(folder.Combine("a.txt"), "the Drive's content");
        var engine = new Engine("the Drive's content", refusals: 3);
        store.Connect(engine);

        await store.FetchAsync("a.txt", inode, null, TestContext.Current.CancellationToken);

        Assert.Equal(4, engine.Asked);
        Assert.Equal("the Drive's content", File.ReadAllText(folder.Combine("a.txt")));
        Assert.False(State(folder.Combine("a.txt")).IsPlaceholder);
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(folder.Combine("a.txt")));
    }

    [Fact]
    public async Task A_file_the_engine_never_comes_to_know_fails_as_one_to_try_again_and_stays_on_the_Drive_only()
    {
        using var folder = new TestFolder();
        var store = new OnDemandStore(folder.Path, NullLogger.Instance, notReadyLimit: TimeSpan.FromMilliseconds(400));
        var inode = Placeholder(folder.Combine("a.txt"), "the Drive's content");
        var engine = new Engine("the Drive's content", refusals: int.MaxValue);
        store.Connect(engine);

        var failure = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => store.FetchAsync("a.txt", inode, null, TestContext.Current.CancellationToken));

        Assert.Equal(FileSystemErrorCode.SharingViolation, failure.ErrorCode);
        Assert.True(engine.Asked >= 2, "asked again before the limit");
        Assert.True(State(folder.Combine("a.txt")).IsPlaceholder);
        Assert.Equal(0, new FileInfo(folder.Combine("a.txt")).Length);

        // And one the engine fails for any other reason is not asked for twice.
        var broken = new Engine("the Drive's content", refusals: 0) { Fails = new FileSystemClientException<long>("Gone", FileSystemErrorCode.ObjectNotFound, 0) };
        store.Connect(broken);
        failure = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => store.FetchAsync("a.txt", inode, null, TestContext.Current.CancellationToken));
        Assert.Equal(FileSystemErrorCode.ObjectNotFound, failure.ErrorCode);
        Assert.Equal(1, broken.Asked);
    }

    [Fact]
    public async Task A_program_that_gives_up_ends_the_waiting_for_the_engine_to_know_the_file()
    {
        using var folder = new TestFolder();
        var store = new OnDemandStore(folder.Path, NullLogger.Instance);
        var inode = Placeholder(folder.Combine("a.txt"), "the Drive's content");
        var engine = new Engine("the Drive's content", refusals: int.MaxValue);
        store.Connect(engine);
        using var givenUp = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var fetch = store.FetchAsync("a.txt", inode, null, givenUp.Token);
        await engine.AskedOnce.WaitAsync(TestContext.Current.CancellationToken);
        givenUp.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        Assert.True(State(folder.Combine("a.txt")).IsPlaceholder);
    }

    /// <summary>An empty file whose state says its content is on the Drive only; its inode number.</summary>
    private static ulong Placeholder(string path, string content)
    {
        File.WriteAllBytes(path, []);
        using var file = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_NOFOLLOW, "open");
        new OnDemandState().Placeholder(Encoding.UTF8.GetByteCount(content), SomeTime).Write(file, 0);

        return LinuxFs.StatRaw(file).Inode;
    }

    private static OnDemandState State(string path)
    {
        using var file = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_NOFOLLOW, "open");
        Assert.True(OnDemandState.TryRead(file.Value, out var state));

        return state;
    }

    /// <summary>In the engine's place: refuses a file as one it does not know a number of times, then writes its content.</summary>
    private sealed class Engine(string content, int refusals) : IFileHydrationDemandHandler<long>
    {
        private readonly TaskCompletionSource _askedOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public Task AskedOnce => _askedOnce.Task;

        public Exception? Fails { get; init; }

        public async Task HandleAsync(IFileHydrationDemand<long> hydrationDemand, CancellationToken cancellationToken)
        {
            var asked = Interlocked.Increment(ref _asked);
            _askedOnce.TrySetResult();
            if (Fails is not null)
            {
                throw Fails;
            }

            if (asked <= refusals)
            {
                // As Proton's engine says it (HydrationDemandHandler.OpenFileForReadingAsync).
                throw new HydrationException("File with Adapter Tree node Id=4 is not mapped", new FileSystemClientException(string.Empty, FileSystemErrorCode.ObjectNotFound));
            }

            var stream = hydrationDemand.GetHydrationStream(FileContentChecksum.Empty);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(content), cancellationToken);
        }
    }
}
