// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DADrive.Core.OnDemand;

/// <summary>
/// What the service says to dadrive-mount (see the helper's <c>link.rs</c>), written by one writer from what is still to
/// be said. What is held is bounded whatever the helper does:
/// <list type="bullet">
/// <item>An answer to a fetch is always taken (there is one for each request the helper made), and word that a fetch
/// goes on is held once for each fetch. Both are written before any change: a program waiting to open a file does not
/// wait behind a burst of changes.</item>
/// <item>A change in the store is held up to <see cref="MostChanges"/> of them and <see cref="MostChangeBytes"/> in all.
/// One that says again what the last one still held for that name says is not held twice. Past the limit, every change
/// held is dropped for one word that everything may have changed (<c>refresh</c>), which the helper answers by having
/// the kernel ask anew about everything it knows.</item>
/// </list>
/// A write the helper takes none of within the limit means it no longer reads: nothing more is written (part of a line
/// may be in the pipe), and the owner is told, which ends the helper. The limit runs from the moment a write begins,
/// and every message waits behind at most the one write in front of it.
/// </summary>
internal sealed class MountLine
{
    /// <summary>The most changes held to be written.</summary>
    public const int MostChanges = 4096;

    /// <summary>The most bytes of changes held to be written.</summary>
    public const int MostChangeBytes = 1024 * 1024;

    /// <summary>How long the helper may take nothing of a write before it is taken as no longer reading.</summary>
    public static readonly TimeSpan NoProgressLimit = TimeSpan.FromSeconds(10);

    /// <summary>About the most written at once: under what a pipe holds, so a helper that reads at all lets a write end.</summary>
    private const int MostWrite = 32 * 1024;

    /// <summary>What a change's line takes beside its name.</summary>
    private const int ChangeOverhead = 96;

    private readonly Stream _output;
    private readonly Action _stalled;
    private readonly TimeSpan _limit;
    private readonly int _mostChanges;
    private readonly int _mostChangeBytes;
    private readonly Lock _gate = new();
    private readonly Queue<(long Id, int Errno, long Queued, long VideoSize, ReadOnlyMemory<byte> Data)> _answers = new();
    private ReadOnlyMemory<byte> _payload;
    private readonly Queue<long> _progress = new();
    private readonly HashSet<long> _progressOf = [];
    private readonly Queue<Change> _changes = new();
    private readonly Dictionary<(ulong Parent, string Name), Change> _lastOf = [];
    private readonly ArrayBufferWriter<byte> _buffer = new(4096);
    private Task _writer = Task.CompletedTask;
    private long _sequence;
    private int _changeBytes;
    private bool _refresh;
    private bool _quit;
    private bool _closed;
    private bool _writing;

    /// <summary>When the write under way began (<see cref="Stopwatch.GetTimestamp"/>), 0 when none is.</summary>
    private long _writeBegan;

    /// <param name="output">The helper's standard input.</param>
    /// <param name="stalled">Told once, when the helper took nothing of a write within the limit.</param>
    public MountLine(Stream output, Action stalled, TimeSpan? noProgressLimit = null, int mostChanges = MostChanges, int mostChangeBytes = MostChangeBytes)
    {
        _output = output;
        _stalled = stalled;
        _limit = noProgressLimit ?? NoProgressLimit;
        _mostChanges = mostChanges;
        _mostChangeBytes = mostChangeBytes;
    }

    private readonly record struct Change(ulong Parent, string Name, ulong Inode, bool Gone, int Bytes, long Sequence, long Queued);

    /// <summary>How many times the changes held were dropped for one word that everything may have changed.</summary>
    public int Refreshes { get; private set; }

    /// <summary>
    /// What is still to be said to the helper, for finding out how a mount holds up (the service's <c>mountsInfo</c>):
    /// how many messages, the bytes of the changes among them, how long the oldest answer or change has waited, and how
    /// long the write under way has taken.
    /// </summary>
    public MountLineReport Report()
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            long? oldest = null;
            if (_answers.TryPeek(out var answer))
            {
                oldest = answer.Queued;
            }

            if (_changes.TryPeek(out var change) && (oldest is null || change.Queued < oldest))
            {
                oldest = change.Queued;
            }

            var began = Volatile.Read(ref _writeBegan);

            return new MountLineReport(
                _answers.Count + _progressOf.Count + _changes.Count,
                _changeBytes,
                oldest is { } since ? Stopwatch.GetElapsedTime(since, now) : null,
                began != 0 ? Stopwatch.GetElapsedTime(began, now) : null,
                Refreshes);
        }
    }

    /// <summary>Completes when everything given so far is written, or the line has closed.</summary>
    public Task Written
    {
        get
        {
            lock (_gate)
            {
                return _writer;
            }
        }
    }

    /// <summary>The answer to a fetch: done (0), or the error the program is told.</summary>
    public void Answer(long id, int errno, long videoSize = 0, ReadOnlyMemory<byte> data = default)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            // Word that it goes on, still to be written, says nothing any more.
            _progressOf.Remove(id);
            _answers.Enqueue((id, errno, Stopwatch.GetTimestamp(), videoSize, data));
            Start();
        }
    }

    /// <summary>A fetch goes on. Held once for each fetch, however often it is said before it is written.</summary>
    public void Progress(long id)
    {
        lock (_gate)
        {
            if (_closed || !_progressOf.Add(id))
            {
                return;
            }

            _progress.Enqueue(id);
            Start();
        }
    }

    /// <summary>Unmount and end. Nothing is written after it.</summary>
    public void Quit()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _quit = true;
            Start();
        }
    }

    /// <summary>DA Drive changed the store behind the mount.</summary>
    public void Changed(ulong parent, string name, ulong inode, bool gone)
    {
        lock (_gate)
        {
            // While the word that everything may have changed is still to be written, it says this too.
            if (_closed || _refresh)
            {
                return;
            }

            // The same again, with nothing else of that name said since: the helper looks at the item when it reads the
            // line, so the one line says both. Anything else is kept, in its order (a name gone, then there again).
            var key = (parent, name);
            if (_lastOf.TryGetValue(key, out var last) && last.Inode == inode && last.Gone == gone)
            {
                return;
            }

            var bytes = Encoding.UTF8.GetByteCount(name) + ChangeOverhead;
            if (_changes.Count >= _mostChanges || _changeBytes + bytes > _mostChangeBytes)
            {
                _changes.Clear();
                _lastOf.Clear();
                _changeBytes = 0;
                _refresh = true;
                Refreshes++;
                Start();

                return;
            }

            var change = new Change(parent, name, inode, gone, bytes, ++_sequence, Stopwatch.GetTimestamp());
            _changes.Enqueue(change);
            _lastOf[key] = change;
            _changeBytes += bytes;
            Start();
        }
    }

    private void Start()
    {
        if (!_writing)
        {
            _writing = true;
            _writer = Task.Run(WriteAsync);
        }
    }

    private async Task WriteAsync()
    {
        while (true)
        {
            lock (_gate)
            {
                _buffer.ResetWrittenCount();
                Fill();
                if (_buffer.WrittenCount == 0)
                {
                    _writing = false;

                    return;
                }
            }

            Volatile.Write(ref _writeBegan, Stopwatch.GetTimestamp());
            var write = WriteBufferAsync();
            try
            {
                await write.WaitAsync(_limit).ConfigureAwait(false);
                Volatile.Write(ref _writeBegan, 0);
            }
            catch (TimeoutException)
            {
                // The write itself may never return (a write into a full pipe is not one that can be called off): it is
                // let go of, and whatever it ends with is not looked at.
                _ = write.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                Close();
                _stalled();

                return;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or NotSupportedException)
            {
                // The helper is gone: whoever watches it sees it end.
                Close();

                return;
            }
        }
    }

    private async Task WriteBufferAsync()
    {
        // Never on the caller's thread, even where the stream writes at once.
        await Task.Yield();
        await _output.WriteAsync(_buffer.WrittenMemory).ConfigureAwait(false);
        if (!_payload.IsEmpty)
        {
            await _output.WriteAsync(_payload).ConfigureAwait(false);
            _payload = default;
        }
        await _output.FlushAsync().ConfigureAwait(false);
    }

    private void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _writing = false;
            Volatile.Write(ref _writeBegan, 0);
            Forget();
        }
    }

    private void Forget()
    {
        _answers.Clear();
        _progress.Clear();
        _progressOf.Clear();
        _changes.Clear();
        _lastOf.Clear();
        _changeBytes = 0;
        _refresh = false;
        _quit = false;
    }

    /// <summary>Puts what is to be said next into the buffer: every answer and word of progress, then changes up to about <see cref="MostWrite"/>.</summary>
    private void Fill()
    {
        using var json = new Utf8JsonWriter(_buffer);
        while (_answers.TryDequeue(out var answer))
        {
            json.WriteStartObject();
            json.WriteNumber("id"u8, answer.Id);
            if (!answer.Data.IsEmpty)
            {
                // Binary follows the newline immediately. This writer finishes it before taking another header.
                json.WriteNumber("bytes"u8, answer.Data.Length);
                End(json);
                _payload = answer.Data;
                return;
            }
            if (answer.VideoSize > 0)
            {
                json.WriteNumber("video"u8, answer.VideoSize);
            }
            else if (answer.Errno == 0)
            {
                json.WriteBoolean("done"u8, true);
            }
            else
            {
                json.WriteNumber("errno"u8, answer.Errno);
            }

            End(json);
        }

        while (_progress.TryDequeue(out var id))
        {
            if (!_progressOf.Remove(id))
            {
                continue;
            }

            json.WriteStartObject();
            json.WriteNumber("id"u8, id);
            json.WriteBoolean("progress"u8, true);
            End(json);
        }

        if (_quit)
        {
            json.WriteStartObject();
            json.WriteBoolean("quit"u8, true);
            End(json);
            _closed = true;
            Forget();

            return;
        }

        if (_refresh)
        {
            _refresh = false;
            json.WriteStartObject();
            json.WriteBoolean("refresh"u8, true);
            End(json);
        }

        while (_buffer.WrittenCount < MostWrite && _changes.TryDequeue(out var change))
        {
            _changeBytes -= change.Bytes;
            var key = (change.Parent, change.Name);
            if (_lastOf.TryGetValue(key, out var last) && last.Sequence == change.Sequence)
            {
                _lastOf.Remove(key);
            }

            json.WriteStartObject();
            json.WriteStartObject("changed"u8);
            json.WriteNumber("parent"u8, change.Parent);
            json.WriteString("name"u8, change.Name);
            json.WriteNumber("inode"u8, change.Inode);
            json.WriteBoolean("gone"u8, change.Gone);
            json.WriteEndObject();
            End(json);
        }
    }

    private void End(Utf8JsonWriter json)
    {
        json.WriteEndObject();
        json.Flush();
        _buffer.Write("\n"u8);
        json.Reset();
    }
}

/// <summary>What is still to be said to a mount's helper (see <see cref="MountLine.Report"/>).</summary>
/// <param name="Queued">Answers, words that a fetch goes on, and changes still to be written.</param>
/// <param name="QueuedChangeBytes">The bytes of the changes among them (the rest are a few dozen bytes each).</param>
/// <param name="Oldest">How long the oldest answer or change still to be written has waited; null if none is.</param>
/// <param name="Writing">How long the write under way has taken; null if none is (the helper took all said to it).</param>
/// <param name="Refreshes">How many times the changes held were dropped for one word that everything may have changed.</param>
internal readonly record struct MountLineReport(int Queued, int QueuedChangeBytes, TimeSpan? Oldest, TimeSpan? Writing, int Refreshes);
