// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    private static ProtonDriveBrowser MediaBrowser(IDriveBrowser browser) =>
        browser as ProtonDriveBrowser ?? throw new ServiceException("Video playback needs a Proton Drive account.");

    internal Task<byte[]?> PreviewAsync(string id, CancellationToken token) =>
        Browse(browser => browser is ProtonDriveBrowser drive ? drive.PreviewAsync(id, token) : Task.FromResult<byte[]?>(null), token);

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
