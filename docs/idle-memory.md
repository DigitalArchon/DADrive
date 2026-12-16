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
