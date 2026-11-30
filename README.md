# DA Drive

An unofficial Linux desktop client for Proton Drive.

> **This is a third-party application not officially supported by Proton.**
> It is not made, endorsed or supported by Proton AG. "Proton" and "Proton Drive"
> are trademarks of Proton AG.

## Why the name doesn't say "Proton Drive"

The obvious name would have said what this is, something like "Proton Drive for Linux
(unofficial)". **Proton does not allow that.** Its rules for third-party Drive apps say:

> Your application must not use Proton logos, trademarks, or design elements. It must be
> clearly distinguishable as an unofficial, third-party product.

([Proton Drive SDK: Product and legal requirements](https://github.com/ProtonDriveApps/sdk#product-and-legal-requirements))

An app that breaks these rules can be limited or blocked from Proton's servers. So this app
has a name of its own, DA Drive, and says what it is in its description instead.

**Status: early development. Nothing here is usable yet, and nothing here should be
pointed at an account that holds data you care about.**

What exists so far:

- Proton's crypto library, Drive SDK and sync engine build on Linux from pinned sources.
- The Linux file layer (file IDs, change watching, file operations, Trash), tested on
  ext4 and btrfs.
- Proton's sync engine running end to end on that file layer, tested against an in-memory
  stand-in for a Drive account: two-way sync, conflicts, and the cases where a sync client
  can lose data.
- A gate in front of removals: nothing is removed from the Drive while a local sync
  folder is missing or replaced; a folder that is merely found missing is held until
  you confirm; and in either direction, once more than 100 files would go within ten
  minutes, the rest is held until you say go ahead.
- The sign-in kept in the desktop keyring (GNOME Keyring, KDE Wallet), encrypted on disk,
  with no plaintext fallback.
- An optional change journal (off unless you turn it on): an encrypted record of which
  version of each item was where, from moment to moment, kept for 90 days. It is the
  groundwork for putting the whole Drive back as it was at an earlier time, which is not
  built yet.
- A background sync service and a desktop app (Avalonia) that talks to it: sign-in, sync
  folders, a Drive browser, held removals, settings.
- A log that names no files and not the account (Proton's components write `<private>`
  instead), and leaves out the text of errors that name a file. For tracking down a
  problem, a detailed log can be turned on in Settings; it has everything, goes to a file
  of its own, and is deleted when it is turned off.
- The connection to Proton, on the same API code Proton's Windows app uses (sessions and
  token refresh, retries, TLS pinning, the Drive's change feed), with the parts that report
  to Proton left out. Signing in happens in the browser, on Proton's own page; DA Drive never
  sees the password. Certificates must pass the ordinary checks *and* carry one of Proton's
  pinned keys. Tested on two different Proton accounts: sign-in, the Drive browser,
  two-way sync, restarts, conflicts and a few hundred files worked, and files DA Drive
  uploaded opened in Proton's web app and the other way round. Those were short runs, not
  a track record.

Not there yet: thumbnails, starting at login, long runs on real accounts.

To try the app on the stand-in Drive (nothing leaves the computer):

```
build/publish-dev.sh /tmp/dadrive
DADRIVE_BACKEND=test /tmp/dadrive/app/dadrive
```

## What it is meant to be

- Two-way sync between folders on your computer and Proton Drive, with real files
  on disk. There is no virtual drive.
- A window to browse your Drive and rename, move, delete, upload and download
  without syncing everything.
- Built for Linux Mint and CachyOS first, on ext4 and btrfs.

## How it is built

The sync engine is the one from Proton's own
[Windows app](https://github.com/ProtonDriveApps/windows-drive) (GPLv3), on top of
Proton's [Drive SDK](https://github.com/ProtonDriveApps/sdk) (MIT). This project
adds the Linux parts: the file layer, change watching, keyring storage, sign-in
and the user interface.

Proton's sources are used at pinned commits with a few small patches, kept in
`build/patches`. Each one says what it changes and why; the one that changes behaviour
removes the Windows client's fallback of deleting a local file permanently when moving
it to the Recycle Bin fails.

DA Drive tells Proton what it is, as Proton asks of third-party apps: its requests carry
`x-pm-appversion: external-drive-dadrive@<version>-alpha`. It sends no telemetry, error
reports or reports of failed pin checks, and asks for no feature flags; besides the work
itself, the only regular request is the Drive's change feed, at the pace Proton's own app
uses: every 90 seconds or so, one request for all the sync folders on the Drive, as in
Proton's app.

## Building and testing

Needs git, bash, cargo and the .NET SDK version named in `global.json`, unpacked into
`./.dotnet`. The build sends nothing anywhere: set `DOTNET_CLI_TELEMETRY_OPTOUT=1` for the
.NET tools (the scripts do); Avalonia's build telemetry is kept out of the build itself.

```
build/fetch-upstream.sh    # fetch Proton's sources at the pinned commits into ./upstream
build/build-upstream.sh    # build the crypto library, the SDK and the engine
./.dotnet/dotnet test --project tests/DADrive.Sync.Linux.Tests/DADrive.Sync.Linux.Tests.csproj   # the file layer
./.dotnet/dotnet test --project tests/DADrive.Sync.EngineTests/DADrive.Sync.EngineTests.csproj   # the engine on top of it
./.dotnet/dotnet test --project tests/DADrive.Secrets.Tests/DADrive.Secrets.Tests.csproj   # the secrets store
./.dotnet/dotnet test --project tests/DADrive.Core.Tests/DADrive.Core.Tests.csproj   # the sync service and its program
./.dotnet/dotnet test --project tests/DADrive.App.Tests/DADrive.App.Tests.csproj   # the app's screens (drawn headless)
tests/run-keyring-tests.sh [<ssh-host>]   # the keyring, on a private throwaway keyring
tests/run-on-host.sh <ssh-host>    # all suites on another machine, e.g. one with btrfs
```

### The AppImage

```
build/build-appimage.sh [--clean] [--image-only] [<output folder>]
build/check-appimage.sh [--image-only]    # builds twice from clean and compares the SHA-256
```

The build is reproducible: the same commit gives the same file, byte for byte. Every tool
is pinned (the .NET SDK, NuGet packages by lock file, Proton's sources by commit,
mksquashfs by version, the AppImage runtime by version and SHA-256 in
`build/appimage/runtime.lock`), file times come from the commit, and the build folder
leaves no trace in the output. Inside the AppImage, the background service is started
through the AppImage itself (`DADrive-….AppImage --daemon`), so it keeps running after
the window is closed.

The tests work on real files and must run on ext4 or btrfs. Set `DADRIVE_TEST_DIR` to
choose where.

## Rules this project holds itself to

- Deletes are always recoverable: the desktop Trash locally, Proton's trash remotely.
- Many removals at once are held until you confirm them, in both directions.
- A missing local folder is never taken as a delete without asking you.
- When two versions conflict, both are kept.
- The app talks only to Proton. No analytics, no crash reports.
- Secrets live in the system keyring, never in a plaintext file.

## License

GPL-3.0-or-later. See [LICENSE](LICENSE).
