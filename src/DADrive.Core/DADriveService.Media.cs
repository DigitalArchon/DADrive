// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    private static ProtonDriveBrowser MediaBrowser(IDriveBrowser browser) =>
        browser as ProtonDriveBrowser ?? throw new ServiceException("Video playback needs a Proton Drive account.");

    private SealedCache? MediaCache(string purpose) => _settings.SealedCache && _vault is { } vault && _backend is { } session
        ? new SealedCache(vault, session.AccountId, purpose, 128, () => _settings.SealedCache && _backend == session) : null;

    internal Task<byte[]?> PreviewAsync(string id, CancellationToken token) => ImageAsync(id, true, token);

    private Task<byte[]?> ImageAsync(string id, bool preview, CancellationToken token) => Browse(async browser =>
    {
        var drive = browser as ProtonDriveBrowser;
        var cache = drive is not null && id.StartsWith(PhotosIds.PhotoPrefix, StringComparison.Ordinal) ? MediaCache("images") : null;
        string? key = null;
        if (cache is not null)
        {
            var uid = await drive!.Photos.PhotoUidAsync(id, token).ConfigureAwait(false);
            if (await drive.Photos.VideoRevisionAsync(uid, token).ConfigureAwait(false) is { } revision)
            {
                key = $"{preview}/{revision}";
                if (cache.Read(key, 1048576) is { } kept) return kept;
            }
        }
        var result = preview ? drive is null ? null : await drive.PreviewAsync(id, token).ConfigureAwait(false)
            : await browser.ThumbnailAsync(id, token).ConfigureAwait(false);
        if (key is not null && result is { Length: > 0 and <= 1048576 } && browser == Browser())
        {
            var uid = await drive!.Photos.PhotoUidAsync(id, token).ConfigureAwait(false);
            if (key == $"{preview}/{await drive.Photos.VideoRevisionAsync(uid, token).ConfigureAwait(false)}") cache!.Write(key, result);
        }
        return result;
    }, token);

    internal Task<string> ReadExifAsync(string id, CancellationToken token) => Browse(async browser =>
    {
        var reader = await MediaBrowser(browser).OriginalAsync(id, token).ConfigureAwait(false);
        try
        {
            var key = id + "/" + reader.Fingerprint;
            var cache = MediaCache("exif");
            if (cache?.Read(key, 4096) is { } hit) return Encoding.UTF8.GetString(hit);
            reader.OpenFile(null, id);
            var first = await reader.ReadAsync(0, token).ConfigureAwait(false);
            var details = PhotoCaptureTime.Describe(first.Bytes);
            cache?.Write(key, Encoding.UTF8.GetBytes(details));
            return details;
        }
        finally { reader.Close(); }
    }, token);

    internal Task<bool> ComparePhotosAsync(string[] ids, CancellationToken token) => Browse(async browser =>
    {
        if (ids.Length is < 2 or > 20 || ids.Distinct().Count() != ids.Length ||
            ids.Any(id => !id.StartsWith(PhotosIds.PhotoPrefix, StringComparison.Ordinal)))
            throw new ServiceException("Choose 2 to 20 photos to verify.");
        byte[]? first = null;
        foreach (var id in ids)
        {
            var reader = await MediaBrowser(browser).OriginalAsync(id, token).ConfigureAwait(false);
            try
            {
                var size = reader.OpenFile(null, id).Size;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (long offset = 0; offset < size;)
                {
                    var block = await reader.ReadAsync(offset, token).ConfigureAwait(false);
                    hash.AppendData(block.Bytes);
                    offset += block.Bytes.Length;
                }
                var digest = hash.GetHashAndReset();
                if (first is not null && !digest.AsSpan().SequenceEqual(first)) return false;
                first = digest;
            }
            finally { reader.Close(); }
        }
        return true;
    }, token);

    internal Task<VideoBlock> OpenVideoAsync(string id, CancellationToken token) =>
        VideoAsync((drive, ct) => drive.OpenVideoAsync(id, ct), token);

    internal Task<VideoBlock> ReadVideoAsync(VideoRead read, CancellationToken token) =>
        VideoAsync((drive, ct) => drive.ReadVideoAsync(read, ct), token);

    private async Task<VideoBlock> VideoAsync(Func<ProtonDriveBrowser, CancellationToken, Task<VideoBlock>> read, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping.Token);
        limit.CancelAfter(BrowserCallLimit);
        try
        {
            var browser = Browser();
            var block = await Browse(b => read(MediaBrowser(b), limit.Token), limit.Token).ConfigureAwait(false);
            if (browser != Browser()) throw new ServiceException("The account changed during playback.");
            return block;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ServiceException("The video did not arrive in time.");
        }
    }

    internal void CloseVideo(Guid session) => MediaBrowser(Browser()).CloseVideo(session);
}
