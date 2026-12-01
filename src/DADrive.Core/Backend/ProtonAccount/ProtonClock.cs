// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The time OpenPGP signs and checks signatures at: Proton's servers' time, as their answers give it, but never more than
/// <see cref="Allowance"/> away from this computer's clock.
/// </summary>
/// <remarks>
/// <para>
/// Proton's code takes the servers' time as it comes, for the whole process. A server could then date every signature
/// the user makes as it liked, forwards or backwards, and later make a rolled-back name or version look newer than the
/// one it replaces. Using this computer's clock alone would not do either: Proton's own apps check signatures against
/// the servers' time and allow no difference at all, so a computer whose clock runs a little fast would make signatures
/// they refuse for a while.
/// </para>
/// <para>
/// So the servers' time is used, as Proton's apps expect, within the allowance: a server can move it by that much at
/// most. A greater difference is reported (<see cref="Skew"/>): either this computer's clock is wrong, and should be set
/// right, or the server is lying about the time.
/// </para>
/// </remarks>
internal sealed class ProtonClock(TimeProvider? local = null) : TimeProvider
{
    /// <summary>The most the servers' time may differ from this computer's.</summary>
    public static readonly TimeSpan Allowance = TimeSpan.FromMinutes(10);

    /// <summary>The one clock of the process: OpenPGP's time is process-wide in Proton's code.</summary>
    public static ProtonClock Shared { get; } = new();

    private readonly TimeProvider _local = local ?? System;
    private long _offsetTicks;
    private int _known;

    /// <summary>How far the servers' time was from this computer's at their latest answer; null before any answer.</summary>
    public TimeSpan? Skew => Volatile.Read(ref _known) == 0 ? null : TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    /// <summary>Whether the difference is more than the allowance, so that the time used is not the servers'.</summary>
    public bool IsSkewed => Skew is { } skew && skew.Duration() > Allowance;

    /// <summary>Raised when <see cref="IsSkewed"/> changes.</summary>
    public event EventHandler? SkewChanged;

    public override DateTimeOffset GetUtcNow()
    {
        var now = _local.GetUtcNow();
        if (Skew is not { } skew)
        {
            return now;
        }

        return now + TimeSpan.FromTicks(Math.Clamp(skew.Ticks, -Allowance.Ticks, Allowance.Ticks));
    }

    /// <summary>The time a server's answer gave.</summary>
    public void Observe(DateTimeOffset serverTime)
    {
        var was = IsSkewed;
        Interlocked.Exchange(ref _offsetTicks, (serverTime - _local.GetUtcNow()).Ticks);
        Volatile.Write(ref _known, 1);
        if (IsSkewed != was)
        {
            SkewChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>Tells the <see cref="ProtonClock"/> the time each answer from Proton gives.</summary>
internal sealed class ProtonClockHandler(ProtonClock clock) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Headers.Date is { } date)
        {
            clock.Observe(date);
        }

        return response;
    }
}
