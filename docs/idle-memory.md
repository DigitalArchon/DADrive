# Idle memory and CPU review, 16 December 2026

Compared the 46 commits from `v1.2.0-beta.1` (`9126dc6`) through `b9cdb1a` with the changes on `drive-review-fixes`. The review covered the desktop, daemon, IPC, Linux sync client, FUSE helper and SDK patches. It looked for work that continues after a feature is closed, long-lived references, allocations on repeated paths and costs that grow with a folder or library.

## Measuring the background processes

Use the self-contained Linux release executables from the same build. For an extracted AppImage, `lib` below is the `usr/lib/dadrive` directory. Run from the repository root.

```sh
/usr/bin/python3 tests/tools/measure-idle.py "$lib/daemon/dadrive-daemon" \
    --tray "$lib/app/dadrive" --files 1024 --seconds 90 --max-private-mib 90
```

Omit `--tray` to test the daemon alone. The optional tray run uses dbus-daemon, dbus-python and PyGObject. The script starts a private bus with a simulated panel and no service activation. Both variants use a temporary home, the test Drive, a private socket and the AppImage's allocator setting. They require no account or desktop access.

The probe signs in to the test Drive, adds a folder of small files, waits for sync, then observes two consecutive windows. The first gives the service time to settle. The second is the idle measurement. The script samples Linux `/proc` once a second during both. It exits unsuccessfully if the combined sampled private memory reaches the chosen limit during the idle window. The threshold is a regression check for this workload.

- `RssAnon` in KiB is the private resident metric DA Drive reports. The table sums it across the daemon and tray.
- `VmRSS` in KiB also includes file-backed mappings. Shared pages can be counted in both processes. Check each process separately.
- CPU seconds are user plus kernel time over the full interval. Thread counts include sleeping runtime threads. The synthetic panel and the probe are excluded.
- The probe reports managed bytes allocated during the interval as another indicator of activity. These are cumulative allocations, including the diagnostic requests.

## Results

The baseline is the checksum-verified release AppImage's extracted binaries. The comparison uses locally published self-contained Release binaries with the same .NET runtime. Values below are for the background tray and daemon after syncing 1,024 small files, with 90 seconds to settle followed by 90 seconds of sampling.

| Build | Daemon private at end | Tray private at end | Combined at end | Combined peak | CPU seconds | Threads at end | Daemon / tray RSS at end |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1.2.0-beta.1 | 25.24 MiB | 23.31 MiB | 48.55 MiB | 63.25 MiB | 0.39 | 26 | 125.36 / 67.93 MiB |
| Review branch | 19.60 MiB | 22.52 MiB | 42.12 MiB | 67.89 MiB | 0.30 | 27 | 119.81 / 73.02 MiB |

The combined peak was 4.64 MiB higher and the ending value was 6.43 MiB lower than the release. Both stayed under 90 MiB by this metric. The daemon alone exceeded 90 MiB by total RSS in both builds. A preliminary comparison before the last IPC and directory-walk changes reached 82.8 MiB combined during idle, so the margin can vary.

These are single runs. Timing of collection and the thread pool can change between runs. In a separate daemon-only comparison with 128 files the release used 15.7 MiB private at the end of the idle window. The merged code before the performance fixes used 18.5 MiB. Both used 0.24 CPU seconds in 90 seconds and finished with 14 threads. Removing the periodic cache check brought the idle timer count in that probe back from 17 to the release's 16.

## What changed

| Area | Finding and change |
| --- | --- |
| Folder, trash and photo listings | The daemon could retain eight finished listings of up to 100,000 rows each until another listing started. The app now releases each completed listing. The existing maintenance pass also expires abandoned listings. The service keeps the separate trash eligibility checks. |
| Hidden pages | Leaving Drive or Photos releases rows, selection and filtered results and cancels outstanding listing or filter work. Returning reloads the same location and keeps photo filters and layout. Operations that still depend on the listing keep it. Detached thumbnail controls skip requests. |
| Media and IPC | Ordinary messages use the reader's fixed buffer. Large frames use temporary storage. Responses are detached from their envelope without a deep clone. The player releases its four-block cache when its decoder stops asking for a minute. |
| Streamed mounts | A handle starts its worker on the first read and retires it after five quiet seconds. At the first maintenance pass after a minute of inactivity, the daemon can release up to three 4 MiB blocks per handle. A pending fetch finishes first. Resuming keeps the signed revision and checksum state. Recent reads defer blocking heap compaction. |
| Download budget | The existing maintenance pass checks for changes at five-minute intervals when enabled. New stores, downloads, unpinning, budget changes and unfinished trims request a pass. Automatic checks skip excluded trees. Directory names are processed as read. Manual inventories still include excluded trees. |
| Frequent updates | Unchanged transfer snapshots skip sorting and rebuilding rows. Timeline dates are formatted once per heading. Group review creates a members list only on a second match. Retired folder rules can be collected. The trash waiting-period check uses a set for large batches. |

## Other findings and limits

- Rate limiting runs on active transfers. The slideshow timer runs only during playback. Private album progress polling is confined to a save. The failure recheck is scheduled when there are failures to revisit. No permanent worker was added for these features.
- Visible timelines and duplicate review still scale with the number of loaded items. Recovery planning and verification can also use significant memory during an operation. The mounted reader needs the signed block manifest for the lifetime of an open handle, including while paused. The browser keeps at most two player sessions. A lost client can leave those manifests until replacement or account teardown.
- Computer routing metadata grows with the number of distinct computer items visited during an account session. Evicting a mapping without a verified way to recover it could route a later request to the wrong share. This remains a scaling risk. A very large library or computer tree warrants a separate long-running test.
- The probe excludes the open graphical window, active media decoder, live Proton account, large real photo catalogue and active FUSE mounts. Their memory needs are workload dependent. Separate tests exercise real FUSE reads, paused handles and headless media playback against local fixtures.

## Follow-up, 16 December: the tray, runtime threads and the window's start

Measured with a copy of `tests/tools/measure-idle.py` that also records thread names (60 seconds to settle, then 60 of
sampling, 1,024 files, the test Drive), on Release builds of this branch published as `build/build-appimage.sh`
publishes them. "Diagnostics off" is `DOTNET_EnableDiagnostics=0`, which AppRun now sets. Two or three runs of each:

| Build | Daemon private at end | Tray private at end | Combined at end | Combined peak | Threads at end |
| --- | ---: | ---: | ---: | ---: | ---: |
| Review branch (`f9146e1`) | 18.5–20.9 MiB | 22.5–24.2 MiB | 41.9–43.4 MiB | 67.4–84.5 MiB | 27–28 |
| With the changes below | 20.4–21.0 MiB | 7.8–8.2 MiB | 28.6–28.7 MiB | 53.9–54.0 MiB | 20–22 |
| The same, app compiled ahead of time | 21.6–23.6 MiB | 8.0–8.8 MiB | 30.4–31.6 MiB | 65.2–70.7 MiB | 20–22 |

CPU stayed at about 0.2 seconds a minute for both processes. The time a sync took (10–32 seconds) varied as much
between runs of one build as between builds.

- **The tray gives its memory back when status messages stop** (`QuietMemory`). Each message from the service is
  parsed and drawn into the icon and menu; nothing collected the garbage of that once they stopped, and the tray kept
  22–24 MiB after a sync. Half a minute after the last message, if at least 4 MiB were allocated since the last time,
  it now makes one compacting collection and gives the C library's free memory back (`malloc_trim`): 8 MiB.
- **No .NET diagnostics threads.** The runtime's debugger, its pipe and its event tracing are three threads in each
  process, with a socket in `/tmp` through which any program of the user's could trace the service (dumps are refused
  already: the programs are not dumpable). AppRun sets `DOTNET_EnableDiagnostics=0` (since 21 December 2026 whatever was set before); the
  runtime reads it only from the environment (`runtimeconfig.json` knobs had no effect), and the app takes it back out
  for programs it opens files and pages with.
- **Wake-ups while idle are mostly the test Drive's own.** Counted from each thread's context switches, the idle
  service on the test backend wakes about 32 times a second (0.13 CPU seconds in 40). A dump's timer list
  (`dotnet-dump analyze`, `timerinfo`, on a scratch build left dumpable) has one short timer: the test Drive's change
  feed, every 300 ms. With that one set to 30 s in a scratch build, the service wakes about 8 times a second (0.04 CPU
  seconds in 40). Proton's own client asks the server for changes every 90 seconds, so a real idle service is near
  the second figure. What is left is Proton's engine looking every 2 seconds for work, DA Drive's 3-second progress
  check, the test Drive's 5-second save and the runtime's own threads (its thread-pool gate wakes twice a second while
  the pool has had work). Measurements of wake-ups on the test backend should take its feed into account.
- **Tried and not kept:** a smaller first GC generation (more collections for 2 MiB less), non-concurrent GC (no
  change), and tiered PGO off (1–4 MiB less in the daemon in some runs only, at a cost to throughput).

### Responsiveness

- **The window starts in about half the time with the app compiled ahead of time (ReadyToRun).** From a tray click
  (the D-Bus `Activate` a panel sends) to the window shown on a virtual display: 0.674–0.692 seconds as the app is
  now, 0.345–0.364 compiled ahead of time, five runs each. A fresh start of the window: 0.74–0.89 against 0.37–0.43.
  Compiling only the app gives all of it (0.41–0.43); the daemon starts once, at login, so it is left as it is. The
  cost is disk: the app's folder grows from 103 to 117 MB, 36.6 to 42.3 MB compressed as the AppImage compresses it.
  Private memory is about the same (the compiled code is mapped from the file, so shared and clean). Two builds from
  nothing gave the same 224 files, byte for byte. The compiler pack (`microsoft.netcore.app.crossgen2.linux-x64`) is
  pinned by hash in `build/toolchain.lock`, fetched with the runtime packs and checked after the build as they are.
  `build/check-appimage.sh --quick` built the AppImage twice from clean with it: the same file, byte for byte; in the
  image, `Avalonia.Base.dll` is 6.5 MB where it is 2.1 MB uncompiled, and the image is 5.4 MB larger than 1.2.0-beta.1's.
- **A Drive folder's items are given to the page as they come.** A request for a page with nothing in it yet waits
  for items, the end of the reading or a second, whichever is first; the app asks again after 20 ms where it waited
  300. A folder appeared up to 0.3 seconds after the service had it, and was marked complete up to that much later
  again.
