// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>Where the service's memory is: the process's private memory, and the .NET heap's parts.</summary>
public static class MemoryUse
{
    /// <summary>
    /// The service's memory now; with <paramref name="compact"/>, after compacting the whole .NET heap, large objects too;
    /// with <paramref name="trim"/>, after the C library has handed what it holds free back to the system. With what it
    /// was before, when either was asked for.
    /// </summary>
    public static MemoryReport Report(bool compact, bool trim = false)
    {
        var before = Now();
        if (compact)
        {
            // Proton's SDK keeps every transfer buffer it was given back, with no limit (sdk-0008): those go first, so
            // that the compaction can take them. Measured on the lab VM: 70 MB of the large-object heap after an upload.
            Proton.Drive.Sdk.ProtonDriveClient.ReleaseFreeTransferBuffers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        if (trim)
        {
            TrimNative();
        }

        return compact || trim ? Now() with { BeforeCompacting = before } : before;
    }

    /// <summary>
    /// The timers waiting in the process, for finding what wakes it while idle: each one's period (0 for one-shot) and
    /// what it calls, as far as can be told (for a Task.Delay, the async method awaiting it). Read from the runtime's own
    /// timer queues by reflection: a diagnostic, which says nothing if the runtime's insides differ.
    /// </summary>
    public static IReadOnlyList<string> Timers()
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var found = new List<string>();
        try
        {
            var queueType = typeof(Timer).Assembly.GetType("System.Threading.TimerQueue");
            var timerType = typeof(Timer).Assembly.GetType("System.Threading.TimerQueueTimer");
            if (queueType?.GetProperty("Instances", Any)?.GetValue(null) is not Array queues || timerType is null)
            {
                return ["(the runtime's timer queues could not be read)"];
            }

            object? Field(object o, string name) => o.GetType().GetField(name, Any)?.GetValue(o);
            foreach (var queue in queues)
            {
                if (queue is null)
                {
                    continue;
                }

                lock (queue)
                {
                    foreach (var list in new[] { "_shortTimers", "_longTimers" })
                    {
                        for (var t = Field(queue, list); t is not null; t = Field(t, "_next"))
                        {
                            var period = Field(t, "_period") is uint p && p != uint.MaxValue ? p : 0u;
                            found.Add($"{period,8} ms  {Describe(Field(t, "_timerCallback") as Delegate, Field(t, "_state"))}");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            found.Add($"(reading the timers failed: {ex.GetType().Name})");
        }

        return [.. found.GroupBy(s => s).OrderByDescending(g => g.Count()).Select(g => $"{g.Count(),4} x {g.Key}")];

        static string Describe(Delegate? callback, object? state)
        {
            var what = callback is null ? "?" : $"{callback.Method.DeclaringType?.Name}.{callback.Method.Name}";

            // A Task.Delay (or a CancelAfter): what waits on it says more than the runtime's own callback.
            if (state is Task task)
            {
                var continuation = typeof(Task).GetField("m_continuationObject", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(task);
                return $"{what} -> {Name(continuation)}";
            }

            if (state is CancellationTokenSource)
            {
                return $"{what} (a CancelAfter)";
            }

            // A System.Timers.Timer (Proton's engine uses them): the handlers it runs.
            if (state is System.Timers.Timer timer)
            {
                var handlers = typeof(System.Timers.Timer).GetField("_onIntervalElapsed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(timer) as Delegate;
                return $"System.Timers.Timer -> {string.Join(", ", handlers?.GetInvocationList().Select(h => Name(h)) ?? ["?"])}";
            }

            return state is null ? what : $"{what} [{Name(state)}]";
        }

        static string Name(object? o) => o switch
        {
            null => "nothing waiting",
            Delegate { Target: { } target } d when target.GetType().Name.StartsWith("AsyncStateMachineBox", StringComparison.Ordinal) => Name(target),
            Delegate d => $"{d.Method.DeclaringType?.FullName}.{d.Method.Name}",
            _ when o.GetType().IsGenericType && o.GetType().Name.StartsWith("AsyncStateMachineBox", StringComparison.Ordinal) =>
                string.Join(",", o.GetType().GetGenericArguments().Skip(1).Select(a => a.FullName ?? a.Name)),
            _ => o.GetType().FullName ?? o.GetType().Name,
        };
    }

    /// <summary>Has the C library hand the memory it holds free, in every arena, back to the system. Never throws.</summary>
    public static void TrimNative()
    {
        try
        {
            _ = DADrive.Sync.Linux.Interop.Libc.MallocTrim(0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not glibc (musl has no malloc_trim): nothing to hand back this way.
        }
    }

    private static MemoryReport Now()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);

        // Generations 0, 1, 2, then the large-object heap and the pinned-object heap.
        var large = info.GenerationInfo.Length > 3 ? info.GenerationInfo[3] : default;

        return new MemoryReport(
            PrivateBytes(),
            info.HeapSizeBytes,
            info.FragmentedBytes,
            info.TotalCommittedBytes,
            large.SizeAfterBytes,
            large.FragmentationAfterBytes,
            GC.GetTotalAllocatedBytes(),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2));
    }

    /// <summary>The process's private (anonymous) resident memory, as /proc says: what a system monitor shows as its memory.</summary>
    private static long PrivateBytes()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("RssAnon:", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(8).Trim().TrimEnd("kB").Trim(), out var kib))
                {
                    return kib * 1024;
                }
            }
        }
        catch (IOException)
        {
        }

        return 0;
    }
}
