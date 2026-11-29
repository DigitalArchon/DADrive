# Stowage

An unofficial Linux desktop client for Proton Drive.

> **This is a third-party application not officially supported by Proton.**
> It is not made, endorsed or supported by Proton AG. "Proton" and "Proton Drive"
> are trademarks of Proton AG.

**Status: early development. Nothing here is usable yet, and nothing here should be
pointed at an account that holds data you care about.**

What exists so far:

- Proton's crypto library, Drive SDK and sync engine build on Linux from pinned sources.
- The Linux file layer (file IDs, change watching, file operations, Trash), tested on
  ext4 and btrfs.
- Proton's sync engine runs end to end on that file layer against an in-memory stand-in
  for a Drive account: two-way sync, conflicts, and the cases where a sync client can
  lose data.
- A gate in front of removals from the Drive: nothing is removed while a local sync
  folder is missing or replaced, and a folder that is merely found missing is held until
  you confirm.

Not there yet: sign-in, the connection to Proton's servers (nothing has been run against
them), keyring storage, the user interface, packaging.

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

## Building and testing

Needs git, bash, cargo and the .NET SDK version named in `global.json`, unpacked into
`./.dotnet`.

```
build/fetch-upstream.sh    # fetch Proton's sources at the pinned commits into ./upstream
build/build-upstream.sh    # build the crypto library, the SDK and the engine
./.dotnet/dotnet test --project tests/Stowage.Sync.Linux.Tests/Stowage.Sync.Linux.Tests.csproj   # the file layer
./.dotnet/dotnet test --project tests/Stowage.Sync.EngineTests/Stowage.Sync.EngineTests.csproj   # the engine on top of it
tests/run-on-host.sh <ssh-host>    # both suites on another machine, e.g. one with btrfs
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
