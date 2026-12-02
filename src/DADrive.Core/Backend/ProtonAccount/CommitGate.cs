// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Keeps a stop from landing between an upload reaching the Drive and the sync engine recording that it did.
/// </summary>
/// <remarks>
/// <para>
/// An upload's last request makes the new file, or the new version, the one on the Drive. If the engine is stopped
/// after Proton has taken that request and before the engine has its answer, the engine does not know the upload is
/// done: at its next start it finds a file on each side that it knows nothing of, takes them for two files, and keeps
/// both (the one here renamed "… (# Name clash …)", or "… (# Edit conflict …)" for a new version). Nothing is lost, but
/// a file is there twice.
/// </para>
/// <para>
/// So before an engine is stopped (quitting, pausing, removing a sync folder, signing out), <see cref="QuietAsync"/>
/// holds back every such request that has not been sent yet (it is then never sent: its upload is one that did not
/// finish, which the engine takes up again), waits a short time for those on their way to be answered, and a moment
/// more for the engine to record the answer. A stop that waits for nothing never ends, so the wait is short and fixed:
/// an answer that takes longer is given up on, as it was before.
/// </para>
/// <para>
/// This cannot help when the service is killed or the computer loses power at that moment: the file is then there
/// twice at the next start, as described.
/// </para>
/// </remarks>
internal sealed partial class CommitGate
{
    /// <summary>How long a stop waits for last requests on their way to be answered.</summary>
    internal static readonly TimeSpan WaitAtMost = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long after the last answer the engine is given to record it: it does so within milliseconds.</summary>
    internal static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);

    private readonly Lock _lock = new();
    private int _onTheirWay;
    private int _holders;
    private long _lastAnswered;
    private TaskCompletionSource _letThrough = Completed();
    private TaskCompletionSource _noneOnTheirWay = Completed();

    /// <summary>
    /// Whether the request is an upload's last: the one that makes a new file's or a new version's content current
    /// (Proton's SDK and its older client have one each).
    /// </summary>
    public static bool IsLastOfAnUpload(HttpRequestMessage request) =>
        request.Method == HttpMethod.Put && request.RequestUri is { } address && CommitPath().IsMatch(address.AbsolutePath);

    /// <summary>Sends an upload's last request, unless such requests are held back just now: then it waits, and is sent when they are let through again or not at all.</summary>
    public async Task<HttpResponseMessage> PassAsync(Func<Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task letThrough;
            lock (_lock)
            {
                if (_holders == 0)
                {
                    if (_onTheirWay++ == 0)
                    {
                        _noneOnTheirWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }

                    break;
                }

                letThrough = _letThrough.Task;
            }

            // Held: its caller is about to be stopped, and gives up here; or it is let through again.
            await letThrough.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await send().ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _lastAnswered = Stopwatch.GetTimestamp();
                if (--_onTheirWay == 0)
                {
                    _noneOnTheirWay.TrySetResult();
                }
            }
        }
    }

    /// <summary>
    /// Holds back every last request not yet sent, and waits (within fixed limits) until none is on its way and the
    /// last answer has had its moment. Disposing what it returns lets requests through again.
    /// </summary>
    public async Task<IDisposable> QuietAsync()
    {
        Task noneOnTheirWay;
        lock (_lock)
        {
            if (_holders++ == 0)
            {
                _letThrough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            noneOnTheirWay = _noneOnTheirWay.Task;
        }

        try
        {
            await noneOnTheirWay.WaitAsync(WaitAtMost).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Given up on: the stop goes ahead, as it did before there was any waiting.
        }

        long lastAnswered;
        lock (_lock)
        {
            lastAnswered = _lastAnswered;
        }

        if (lastAnswered != 0 && Stopwatch.GetElapsedTime(lastAnswered) is var since && since < Settle)
        {
            await Task.Delay(Settle - since).ConfigureAwait(false);
        }

        return new Holder(this);
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();

        return source;
    }

    [GeneratedRegex(@"^/drive/(v2/volumes|shares)/[^/]+/files/[^/]+/revisions/[^/]+$", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPath();

    private void LetThrough()
    {
        lock (_lock)
        {
            if (--_holders == 0)
            {
                _letThrough.TrySetResult();
            }
        }
    }

    private sealed class Holder(CommitGate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.LetThrough();
            }
        }
    }
}

/// <summary>Passes each upload's last request through the <see cref="CommitGate"/>; everything else goes straight on.</summary>
internal sealed class CommitGateHandler(CommitGate gate) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        CommitGate.IsLastOfAnUpload(request)
            ? gate.PassAsync(() => base.SendAsync(request, cancellationToken), cancellationToken)
            : base.SendAsync(request, cancellationToken);
}
