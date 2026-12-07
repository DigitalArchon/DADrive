// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime;
using System.Runtime.InteropServices;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>Where the service's memory is: the process's private memory, and the .NET heap's parts.</summary>
public static partial class MemoryUse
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

    /// <summary>Has the C library hand the memory it holds free, in every arena, back to the system. Never throws.</summary>
    public static void TrimNative()
    {
        try
        {
            _ = MallocTrim(0);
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

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int MallocTrim(nuint pad);
}
