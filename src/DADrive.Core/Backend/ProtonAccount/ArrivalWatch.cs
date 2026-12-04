// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Net;

namespace DADrive.Core.Backend;

/// <summary>
/// When content last arrived from the Drive for one piece of work: the body of an answer that is not one of the API's
/// own (a block of a file, that is), as it is read, for the requests made under <see cref="Watching"/>. It is what
/// tells a slow line from a silent Drive. A wait for a file's content that goes by the clock alone cannot: Proton
/// hands a file out by whole blocks of up to 4 MiB, so on a slow line nothing of a file is to be seen for minutes
/// while its block arrives byte by byte.
/// </summary>
/// <remarks>
/// One watch for a piece of work, not one for the account: content arriving for anything else (another folder's
/// engine downloading for hours) kept a request of this work that was stuck on a dead connection waited for without
/// end. Counted over the work's own requests, the wait ends once they have all come or stopped.
/// </remarks>
internal sealed class ArrivalWatch
{
    private static readonly AsyncLocal<ArrivalWatch?> CurrentWatch = new();

    private long _last = Stopwatch.GetTimestamp();

    /// <summary>How long ago content last arrived (since this was made, if none has).</summary>
    public TimeSpan Since => Stopwatch.GetElapsedTime(Volatile.Read(ref _last));

    /// <summary>The watch that requests made from here, in this flow of work, note their content in; none outside such work.</summary>
    internal static ArrivalWatch? Current => CurrentWatch.Value;

    public void Note() => Volatile.Write(ref _last, Stopwatch.GetTimestamp());

    /// <summary>Has the requests made from here on, in this flow of work, note their content in this watch, until disposed.</summary>
    public Scope Watching()
    {
        var before = CurrentWatch.Value;
        CurrentWatch.Value = this;

        return new Scope(before);
    }

    public readonly struct Scope(ArrivalWatch? before) : IDisposable
    {
        public void Dispose() => CurrentWatch.Value = before;
    }
}

/// <summary>Notes each piece of content as it is read from an answer, in the watch of the work that asked for it (see <see cref="ArrivalWatch"/>).</summary>
internal sealed class ArrivalHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Taken before the request goes: the flow of work it was made in.
        var watch = ArrivalWatch.Current;
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // The API's own answers are JSON, short, and say nothing of whether file content is coming.
        if (watch is not null && response.IsSuccessStatusCode && response.Content is { } content && content.Headers.ContentType?.MediaType is not "application/json")
        {
            response.Content = new Watched(content, watch);
        }

        return response;
    }

    /// <summary>The same content, noting each read. Its headers are the original's.</summary>
    private sealed class Watched : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly ArrivalWatch _watch;

        public Watched(HttpContent inner, ArrivalWatch watch)
        {
            _inner = inner;
            _watch = watch;
            foreach (var header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var source = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    _watch.Note();
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            new WatchedStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), _watch);

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;

            return _inner.Headers.ContentLength.HasValue;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class WatchedStream(Stream inner, ArrivalWatch watch) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Noted(inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Noted(inner.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Noted(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Noted(await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private int Noted(int read)
        {
            if (read > 0)
            {
                watch.Note();
            }

            return read;
        }
    }
}
