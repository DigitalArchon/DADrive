// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime;
using System.Runtime.InteropServices;

namespace DADrive.App.Services;

/// <summary>
/// Gives memory back once the background app has had nothing to do for a while, as the sync service does: each status
/// message from the service leaves what it was read into in the .NET heap until a collection takes it, and nothing
/// collects in a process that allocates nothing more. After a sync of 1,024 files the tray held 24 MiB of its own, more
/// than the service (measured 16 December 2026), and kept it.
/// </summary>
/// <remarks>
/// Nothing runs while nothing happens: the one timer is set again at each <see cref="Touch"/>, and fires once the
/// process has been quiet for <see cref="QuietFor"/>. It collects only when enough was allocated since the last time,
/// so a status message now and then does not bring a full collection each.
/// </remarks>
internal sealed partial class QuietMemory : IDisposable
{
    /// <summary>How long nothing must have happened.</summary>
    internal static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(30);

    /// <summary>How much must have been allocated since the last time: below this there is little to give back.</summary>
    internal const long AfterAllocating = 4L << 20;

    private readonly ITimer _timer;
    private readonly TimeSpan _quietFor;
    private readonly long _afterAllocating;
    private long _allocatedAtTrim;
    private int _looked;
    private int _trimmed;

    /// <param name="quietFor">For tests: <see cref="QuietFor"/> otherwise.</param>
    /// <param name="afterAllocating">For tests: <see cref="AfterAllocating"/> otherwise.</param>
    /// <param name="time">For tests, a clock they move on themselves: the system's otherwise.</param>
    public QuietMemory(TimeSpan? quietFor = null, long? afterAllocating = null, TimeProvider? time = null)
    {
        _quietFor = quietFor ?? QuietFor;
        _afterAllocating = afterAllocating ?? AfterAllocating;
        _allocatedAtTrim = GC.GetTotalAllocatedBytes();
        _timer = (time ?? TimeProvider.System).CreateTimer(_ => Look(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>How many times the quiet came, and how many of those gave memory back (for tests).</summary>
    internal int Looked => Volatile.Read(ref _looked);

    internal int Trimmed => Volatile.Read(ref _trimmed);

    /// <summary>Something happened: the quiet is counted from now.</summary>
    public void Touch()
    {
        try
        {
            _timer.Change(_quietFor, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Ended.
        }
    }

    private void Look()
    {
        if (GC.GetTotalAllocatedBytes() - Interlocked.Read(ref _allocatedAtTrim) >= _afterAllocating)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            TrimNative();
            Interlocked.Exchange(ref _allocatedAtTrim, GC.GetTotalAllocatedBytes());
            Interlocked.Increment(ref _trimmed);
        }

        Interlocked.Increment(ref _looked);
    }

    /// <summary>Has the C library hand back what it holds free, in every arena. Never throws.</summary>
    private static void TrimNative()
    {
        try
        {
            _ = MallocTrim(0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not glibc: nothing to hand back this way.
        }
    }

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int MallocTrim(nuint pad);

    public void Dispose() => _timer.Dispose();
}
