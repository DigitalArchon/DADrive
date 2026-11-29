# Stowage

An unofficial Linux desktop client for Proton Drive.

> **This is a third-party application not officially supported by Proton.**
> It is not made, endorsed or supported by Proton AG. "Proton" and "Proton Drive"
> are trademarks of Proton AG.

**Status: feasibility work. Nothing here is usable yet, and nothing here should be
pointed at an account that holds data you care about.**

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

## Rules this project holds itself to

- Deletes are always recoverable: the desktop Trash locally, Proton's trash remotely.
- A missing local folder is never taken as a delete without asking you.
- When two versions conflict, both are kept.
- The app talks only to Proton. No analytics, no crash reports.
- Secrets live in the system keyring, never in a plaintext file.

## License

GPL-3.0-or-later. See [LICENSE](LICENSE).
