// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Net;

namespace DADrive.Core.Backend.ProtonAccount;

internal sealed class TransferRates
{
    internal readonly Pace Upload = new();
    internal readonly Pace Download = new();

    internal void Set(int upload, int download)
    {
        Upload.KiB = upload;
        Download.KiB = download;
    }

    // One clock per direction and account, shared by every concurrent storage connection.
    // Charge elapsed time at each turn, so small reads and timer rounding do not limit fast links.
    internal sealed class Pace
    {
        private readonly SemaphoreSlim _turn = new(1, 1);
        private double _next;
        public volatile int KiB;
        public int Slice(int wanted) => KiB is > 0 and var rate ? Math.Min(wanted, Math.Min(65536, rate * 64)) : wanted;

        public async ValueTask ChargeAsync(int bytes, CancellationToken token)
        {
            if (KiB <= 0 || bytes <= 0) return;
            if (!await _turn.WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false)) throw new TimeoutException();
            try
            {
                var rate = KiB;
                if (rate <= 0) return;
                var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                _next = Math.Max(_next, now - 0.005) + bytes / (rate * 1024d);
                while (_next - now >= 0.001 && KiB == rate)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(0.1, _next - now)), token).ConfigureAwait(false);
                    now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                }
                if (KiB != rate) _next = 0;
            }
            catch { _next = 0; throw; }
            finally { _turn.Release(); }
        }
    }
}

/// <summary>Pace storage payloads inside the SDK retry chain. Authentication, listings, events
/// and commit responses must remain responsive even during a very slow transfer.</summary>
internal sealed class TransferRateHandler(TransferRates rates) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var storage = request.Headers.Contains("pm-storage-token");
        var original = request.Content;
        var uploading = original is not null && (storage || original is MultipartFormDataContent);
        if (uploading && rates.Upload.KiB > 0) request.Content = new PacedContent(original!, rates.Upload, true);
        try
        {
            var response = await base.SendAsync(request, token).ConfigureAwait(false);
            if (storage && request.Method == HttpMethod.Get && response.IsSuccessStatusCode && rates.Download.KiB > 0)
                response.Content = new PacedContent(response.Content, rates.Download, false);
            return response;
        }
        finally { if (uploading) request.Content = original; }
    }

    private sealed class PacedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly TransferRates.Pace _pace;
        private readonly bool _upload;

        public PacedContent(HttpContent inner, TransferRates.Pace pace, bool upload)
        {
            _inner = inner;
            _pace = pace;
            _upload = upload;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? -1;
            return length >= 0;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) =>
            _inner.CopyToAsync(new PacedStream(stream, _pace, false), context, token);

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken token) =>
            new PacedStream(await _inner.ReadAsStreamAsync(token).ConfigureAwait(false), _pace, true);

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_upload) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class PacedStream(Stream inner, TransferRates.Pace pace, bool owns) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var count = await inner.ReadAsync(buffer[..pace.Slice(buffer.Length)], token).ConfigureAwait(false);
            await pace.ChargeAsync(count, token).ConfigureAwait(false);
            return count;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            while (buffer.Length > 0)
            {
                var count = pace.Slice(buffer.Length);
                await pace.ChargeAsync(count, token).ConfigureAwait(false);
                await inner.WriteAsync(buffer[..count], token).ConfigureAwait(false);
                buffer = buffer[count..];
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && owns) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
