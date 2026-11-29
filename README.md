# Stowage

An unofficial Linux desktop client for Proton Drive.

> **This is a third-party application not officially supported by Proton.**
> It is not made, endorsed or supported by Proton AG. "Proton" and "Proton Drive"
> are trademarks of Proton AG.

**Status: early development. Nothing here is usable yet, and nothing here should be
pointed at an account that holds data you care about.**

What exists so far: Proton's crypto library, Drive SDK and sync engine build on Linux
from pinned sources, and the Linux file layer (file IDs, change watching, file
operations, Trash) is written and tested on ext4 and btrfs. It is not yet connected
to the engine, and nothing has been run against Proton's servers.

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

## Building and testing

Needs git, bash, cargo and the .NET SDK version named in `global.json`, unpacked into
`./.dotnet`.

```
build/fetch-upstream.sh    # fetch Proton's sources at the pinned commits into ./upstream
build/build-upstream.sh    # build the crypto library, the SDK and the engine
./.dotnet/dotnet test --project tests/Stowage.Sync.Linux.Tests/Stowage.Sync.Linux.Tests.csproj
tests/run-on-host.sh <ssh-host>    # the same tests on another machine, e.g. one with btrfs
```

The tests work on real files and must run on ext4 or btrfs. Set `STOWAGE_TEST_DIR` to
choose where.

## Rules this project holds itself to

- Deletes are always recoverable: the desktop Trash locally, Proton's trash remotely.
- A missing local folder is never taken as a delete without asking you.
- When two versions conflict, both are kept.
- The app talks only to Proton. No analytics, no crash reports.
- Secrets live in the system keyring, never in a plaintext file.

## License

GPL-3.0-or-later. See [LICENSE](LICENSE).
