// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Whether Proton answers at all, from what becomes of the requests that are made anyway (none is made to find out).
/// A computer that loses its connection while syncing went on saying "syncing" for as long as it was cut off (seen
/// on a real account): Proton's engine tries again by itself and says nothing. This is what lets DA Drive say that
/// Proton cannot be reached, and that it can again.
/// </summary>
/// <remarks>
/// "Not reached" is requests that got no answer at all (no connection, no name found, timed out), not an answer that
/// refuses: a refusal is an answer. Said only once two requests in a row have gone unanswered over
/// <see cref="SaidAfter"/>, so that a moment's hiccup is not; taken back by the first answer.
/// </remarks>
internal sealed class ReachWatch(TimeProvider? clock = null)
{
    /// <summary>How long requests have to have gone unanswered before it is said.</summary>
    public static readonly TimeSpan SaidAfter = TimeSpan.FromSeconds(20);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private int _unanswered;
    private long _firstUnansweredAt;
    private bool _unreachable;

    /// <summary>Raised when <see cref="Unreachable"/> changes; on the thread of the request that showed it.</summary>
    public event EventHandler? Changed;

    public bool Unreachable
    {
        get
        {
            lock (_lock)
            {
                return _unreachable;
            }
        }
    }

    /// <summary>A request was answered, whatever the answer says.</summary>
    public void Answered()
    {
        bool changed;
        lock (_lock)
        {
            _unanswered = 0;
            changed = _unreachable;
            _unreachable = false;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>A request got no answer: it could not be sent, or nothing came back in time.</summary>
    public void Unanswered()
    {
        bool changed;
        lock (_lock)
        {
            if (_unanswered++ == 0)
            {
                _firstUnansweredAt = _clock.GetTimestamp();
            }

            changed = !_unreachable && _unanswered >= 2 && _clock.GetElapsedTime(_firstUnansweredAt) >= SaidAfter;
            _unreachable |= changed;
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>Tells a <see cref="ReachWatch"/> what becomes of every request.</summary>
internal sealed class ReachHandler(ReachWatch watch) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            watch.Answered();

            return response;
        }
        catch (HttpRequestException)
        {
            watch.Unanswered();

            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timed out, not stopped by whoever asked.
            watch.Unanswered();

            throw;
        }
    }
}
