// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>
/// A fresh process decodes video. Its input is a seekable stream of verified blocks, with no file on disk,
/// local HTTP listener, bearer URL, account keys or remote filename. Only the app talks to the service.
/// </summary>
internal static class VideoPlayer
{
    internal const string Command = "--video-player";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(65);

    internal static async Task PlayAsync(IServiceClient service, string id, CancellationToken token)
    {
        var first = await service.CallAsync<VideoBlock>(Methods.VideoOpen, new RemoteIdRequest(id), Limit, token)
            ?? throw new ServiceException("No video was returned.");
        var session = first.Session;
        try
        {
            var playing = RunAsync(first, (offset, ct) => service.CallAsync<VideoBlock>(
                Methods.VideoRead, new VideoRead(session, offset), Limit, ct), token);
            first = null; // Only the playback cache should retain the opening block.
            await playing;
        }
        finally
        {
            try { await service.CallAsync(Methods.VideoClose, session, TimeSpan.FromSeconds(1)); }
            catch (Exception) { /* A closed session is forgotten with its account. */ }
        }
    }

    private static ServiceException MissingPlayer() =>
        new("Playback needs libmpv.so.2 on this computer. You can still download the video.");

    internal static async Task RunAsync(VideoBlock first, Func<long, CancellationToken, Task<VideoBlock?>> read, CancellationToken token, bool headless = false)
    {
        var host = Environment.ProcessPath!;
        var start = Path.GetFileName(host) == "dotnet"
            ? new ProcessStartInfo(host, [typeof(VideoPlayer).Assembly.Location, Command])
            : new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "dadrive"), [Command]);
        start.UseShellExecute = false;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.ArgumentList.Add(first.Format);
        start.ArgumentList.Add(first.Size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (headless) start.ArgumentList.Add("--headless");
        token.ThrowIfCancellationRequested();
        using var player = Process.Start(start) ?? throw MissingPlayer();
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(token);
        player.Exited += (_, _) => { try { ended.Cancel(); } catch (ObjectDisposedException) { } };
        player.EnableRaisingEvents = true;
        // A paused or stalled decoder may have stopped reading the pipe. End it independently of the I/O.
        using var stop = ended.Token.Register(EndPlayer);
        void EndPlayer()
        {
            try { if (!player.HasExited) player.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        try
        {
            var input = player.StandardInput.BaseStream;
            var output = player.StandardOutput.BaseStream;
            var request = new byte[8];
            var header = new byte[12];
            var cache = new LinkedList<VideoBlock>();
            cache.AddFirst(first);
            first = first with { Bytes = [] };
            while (!player.HasExited)
            {
                ended.CancelAfter(TimeSpan.FromHours(2));
                // Keep the one pipe read alive across a pause. The decoder may resume at any offset.
                var pending = output.ReadAsync(request, ended.Token).AsTask();
                int got;
                try { got = await pending.WaitAsync(TimeSpan.FromMinutes(1), ended.Token); }
                catch (TimeoutException) when (!pending.IsFaulted)
                {
                    cache.Clear();
                    got = await pending;
                }
                if (got == 0)
                {
                    await player.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token);
                    break;
                }
                ended.CancelAfter(Limit + TimeSpan.FromSeconds(5));
                await output.ReadExactlyAsync(request.AsMemory(got), ended.Token);
                var offset = BinaryPrimitives.ReadInt64LittleEndian(request);
                var block = cache.FirstOrDefault(b => offset >= b.Offset && offset - b.Offset < b.Bytes.Length)
                    ?? await read(offset, ended.Token).WaitAsync(ended.Token);
                if (block is null || block.Session != first.Session || block.Size != first.Size ||
                    block.Offset < 0 || block.Offset > offset || offset - block.Offset >= block.Bytes.Length ||
                    block.Bytes.Length > 4194304 || block.Offset > first.Size - block.Bytes.Length)
                    throw new ServiceException("The video block did not match the request. Playback stopped.");

                cache.Remove(block);
                cache.AddFirst(block);
                if (cache.Count > 4) cache.RemoveLast();
                BinaryPrimitives.WriteInt64LittleEndian(header, block.Offset);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), block.Bytes.Length);
                await input.WriteAsync(header, ended.Token);
                await input.WriteAsync(block.Bytes, ended.Token);
                block = null;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && player.HasExited) { }
        catch (IOException) when (token.IsCancellationRequested || player.HasExited) { }
        finally
        {
            EndPlayer();
        }

        token.ThrowIfCancellationRequested();
        await player.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token);
        if (player.ExitCode == 2) throw MissingPlayer();
        if (player.ExitCode != 0) throw new ServiceException("The player could not finish this video. Try downloading it.");
    }
}
