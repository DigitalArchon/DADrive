// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Core.OnDemand;

namespace DADrive.Core.Tests;

/// <summary>
/// What the service says to the mount program, against a reader that can be made to take nothing: what is held stays
/// within its limits, answers go before changes, and a reader that takes nothing is told of rather than waited for.
/// </summary>
public sealed class MountLineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Range_bytes_stay_between_their_header_and_the_next_message()
    {
        using var output = new MemoryStream();
        var line = new MountLine(output, () => { });
        byte[] binary = [0, 10, 255, 13, 123, 125];
        line.Answer(4, 0, videoSize: 8L * 1024 * 1024 * 1024);
        line.Answer(5, 0, data: binary);
        line.Answer(6, 5);
        await line.Written.WaitAsync(Ct);

        byte[] expected = [.. "{\"id\":4,\"video\":8589934592}\n{\"id\":5,\"bytes\":6}\n"u8, .. binary, .. "{\"id\":6,\"errno\":5}\n"u8];
        Assert.Equal(expected, output.ToArray());
    }

    [Fact]
    public async Task Answers_and_word_that_a_fetch_goes_on_are_written_before_changes_and_that_word_once_for_each_fetch()
    {
        var reader = new Reader(held: true);
        var line = new MountLine(reader, () => { });

        // The first write is under way, and not taken: what follows is held.
        line.Changed(1, "first", 2, false);
        await reader.Began.WaitAsync(Ct);
        line.Changed(1, "a", 3, false);
        line.Changed(1, "b", 4, true);
        for (var i = 0; i < 5; i++)
        {
            line.Progress(7);
        }

        line.Progress(9);
        line.Answer(9, 0);
        line.Answer(8, 13);
        reader.Release();
        await line.Written.WaitAsync(Ct);

        Assert.Equal(
            [
                """{"changed":{"parent":1,"name":"first","inode":2,"gone":false}}""",
                """{"id":9,"done":true}""",
                """{"id":8,"errno":13}""",
                """{"id":7,"progress":true}""",
                """{"changed":{"parent":1,"name":"a","inode":3,"gone":false}}""",
                """{"changed":{"parent":1,"name":"b","inode":4,"gone":true}}""",
            ],
            reader.Lines());
    }

    /// <summary>
    /// What is still to be said to the mount, how long the oldest of it has waited, and how long the write under way has
    /// taken, as the service's mountsInfo reports them (the performance review of 12 December asked for them to be kept
    /// track of): none of it once all is written.
    /// </summary>
    [Fact]
    public async Task What_is_still_to_be_said_and_how_long_it_has_waited_is_reported()
    {
        var reader = new Reader(held: true);
        var line = new MountLine(reader, () => { });
        var idle = line.Report();
        Assert.Equal((0, 0, null, null, 0), (idle.Queued, idle.QueuedChangeBytes, idle.Oldest, idle.Writing, idle.Refreshes));

        line.Changed(1, "first", 2, false);
        await reader.Began.WaitAsync(Ct);
        line.Changed(1, "waiting", 3, false);
        line.Answer(9, 0);
        line.Progress(7);
        var waiting = line.Report();
        Assert.Equal(3, waiting.Queued);
        Assert.Equal("waiting".Length + 96, waiting.QueuedChangeBytes);
        Assert.NotNull(waiting.Oldest);
        Assert.NotNull(waiting.Writing);

        // The time goes on while the helper takes nothing.
        var since = waiting.Writing!.Value;
        while (!(line.Report().Writing > since))
        {
            await Task.Delay(1, Ct);
        }

        reader.Release();
        await line.Written.WaitAsync(Ct);
        var done = line.Report();
        Assert.Equal((0, 0, null, null), (done.Queued, done.QueuedChangeBytes, done.Oldest, done.Writing));
    }

    [Fact]
    public async Task The_same_change_again_is_held_once_and_a_name_gone_then_there_again_keeps_its_order()
    {
        var reader = new Reader(held: true);
        var line = new MountLine(reader, () => { });
        line.Changed(1, "first", 2, false);
        await reader.Began.WaitAsync(Ct);

        for (var i = 0; i < 3; i++)
        {
            line.Changed(1, "a", 5, false);
        }

        line.Changed(1, "a", 5, true);
        line.Changed(1, "a", 6, false);
        line.Changed(1, "a", 6, false);
        line.Changed(2, "a", 6, false);
        reader.Release();
        await line.Written.WaitAsync(Ct);

        Assert.Equal(
            [
                """{"changed":{"parent":1,"name":"first","inode":2,"gone":false}}""",
                """{"changed":{"parent":1,"name":"a","inode":5,"gone":false}}""",
                """{"changed":{"parent":1,"name":"a","inode":5,"gone":true}}""",
                """{"changed":{"parent":1,"name":"a","inode":6,"gone":false}}""",
                """{"changed":{"parent":2,"name":"a","inode":6,"gone":false}}""",
            ],
            reader.Lines());

        // Written, it is no longer what was last said of the name: the same again is said again.
        line.Changed(1, "a", 6, false);
        await line.Written.WaitAsync(Ct);
        Assert.Equal(6, reader.Lines().Length);
    }

    [Theory]
    [InlineData(10, MountLine.MostChangeBytes)]
    [InlineData(MountLine.MostChanges, 10 * 100)]
    public async Task Changes_past_what_is_held_are_dropped_for_one_word_that_everything_may_have_changed(int mostChanges, int mostBytes)
    {
        var reader = new Reader(held: true);
        var line = new MountLine(reader, () => { }, mostChanges: mostChanges, mostChangeBytes: mostBytes);
        line.Changed(1, "first", 2, false);
        await reader.Began.WaitAsync(Ct);

        // Ten are held (each a name of four bytes and what a line takes beside it: a hundred bytes); the eleventh is one
        // too many, and it and everything after it is said by the one word, as an answer is not.
        for (var i = 0; i < 5_000; i++)
        {
            line.Changed(1, $"n{i % 1000:D3}", (ulong)(10 + i), false);
        }

        line.Answer(4, 0);
        Assert.Equal(1, line.Refreshes);
        reader.Release();
        await line.Written.WaitAsync(Ct);

        Assert.Equal(
            [
                """{"changed":{"parent":1,"name":"first","inode":2,"gone":false}}""",
                """{"id":4,"done":true}""",
                """{"refresh":true}""",
            ],
            reader.Lines());

        // Once that word is written, a change is said as itself again.
        line.Changed(1, "later", 3, false);
        await line.Written.WaitAsync(Ct);
        Assert.Equal("""{"changed":{"parent":1,"name":"later","inode":3,"gone":false}}""", reader.Lines()[^1]);
        Assert.Equal(1, line.Refreshes);
    }

    [Fact]
    public async Task A_reader_that_takes_nothing_within_the_limit_is_told_of_once_and_nothing_more_is_held_for_it()
    {
        var reader = new Reader(held: true);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var times = 0;
        var line = new MountLine(reader, () =>
        {
            Interlocked.Increment(ref times);
            stalled.TrySetResult();
        }, noProgressLimit: TimeSpan.FromMilliseconds(200));

        line.Answer(1, 0);
        await stalled.Task.WaitAsync(Ct);

        // The limit ran from the write's beginning; what is said after is not held for a reader that is gone.
        line.Answer(2, 0);
        line.Changed(1, "a", 2, false);
        line.Quit();
        await line.Written.WaitAsync(Ct);
        reader.Release();
        await reader.Idle.WaitAsync(Ct);

        Assert.Equal(1, times);
        Assert.Equal(["""{"id":1,"done":true}"""], reader.Lines());
    }

    [Fact]
    public async Task Nothing_is_written_after_the_word_to_end_and_a_reader_that_is_gone_is_not_called_stalled()
    {
        var reader = new Reader(held: true);
        var line = new MountLine(reader, () => Assert.Fail("Not stalled: the helper was told to end, or is gone"));
        line.Changed(1, "first", 2, false);
        await reader.Began.WaitAsync(Ct);
        line.Changed(1, "a", 3, false);
        line.Answer(5, 4);
        line.Quit();
        reader.Release();
        await line.Written.WaitAsync(Ct);
        line.Changed(1, "b", 4, false);
        line.Answer(6, 0);
        await line.Written.WaitAsync(Ct);

        Assert.Equal(
            [
                """{"changed":{"parent":1,"name":"first","inode":2,"gone":false}}""",
                """{"id":5,"errno":4}""",
                """{"quit":true}""",
            ],
            reader.Lines());

        var gone = new Reader(held: false) { Broken = true };
        var other = new MountLine(gone, () => Assert.Fail("Not stalled: the helper is gone"));
        other.Answer(1, 0);
        await other.Written.WaitAsync(Ct);
        other.Answer(2, 0);
        await other.Written.WaitAsync(Ct);
        Assert.Empty(gone.Lines());
    }

    /// <summary>The helper's end of the line: takes what is written once let, as a pipe that is full does not.</summary>
    private sealed class Reader(bool held) : Stream
    {
        private readonly MemoryStream _taken = new();
        private readonly TaskCompletionSource _began = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _last = Task.CompletedTask;

        public bool Broken { get; init; }

        /// <summary>A write has begun.</summary>
        public Task Began => _began.Task;

        /// <summary>The last write begun has ended.</summary>
        public Task Idle => _last;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Release() => _released.TrySetResult();

        public string[] Lines()
        {
            lock (_taken)
            {
                return Encoding.UTF8.GetString(_taken.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _last = TakeAsync(buffer);

            return new ValueTask(_last);
        }

        private async Task TakeAsync(ReadOnlyMemory<byte> buffer)
        {
            _began.TrySetResult();
            if (Broken)
            {
                throw new IOException("Broken pipe");
            }

            if (held)
            {
                await _released.Task.ConfigureAwait(false);
            }

            lock (_taken)
            {
                _taken.Write(buffer.Span);
            }
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
