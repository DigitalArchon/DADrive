# Plan: catch silent corruption, here and on the Drive

Written 2026-11-30. This is a plan for work, not a description of what DA Drive does.

## Goal

Most sync folders will be on ext4, which keeps no checksums of file contents: a file can rot on disk (a bad
sector, a failing drive, a bad cable or memory) without its size or modification time changing. DA Drive then sees
no change, the corrupted copy stays, and the next edit of that file uploads it over the good version on the Drive.
btrfs would report it on read; ext4 does not.

DA Drive should notice when a synced file's content has changed without the file being changed, say so, and let
the user restore the good copy from the Drive. It should never pass corruption on, in either direction.

## What already exists

- **Downloads are checked.** Every block is hashed and compared with the uploader's signed manifest, and the sync
  engine also compares the whole file's SHA-1 with the digest in the version's signed extended attributes. A
  mismatch is refused (hostile-server plan, Phase A).
- **Uploads are checked, in part.** Proton's SDK compares the SHA-1 of what it read with the SHA-1 the engine
  computed. Before sending a block, it decrypts only the first bytes and compares at most 16 of them with the
  plaintext (`Nodes/Upload/Verification/BlockVerifierBase.cs:20-46`): that proves the right key was used, not that
  the whole block is intact. (Corrected 2026-11-30; Proton's JavaScript SDK decrypts each block in full,
  `internal/upload/cryptoService.ts:203-231`.)
- **Nothing checks a local file once it is synced.** The engine notices changes by file-system events and by size
  and modification time, never by content.

## Design

### 1. A record of each synced file's content

When a file is uploaded or downloaded, DA Drive records, for that local file (by its file ID, not its name):
its size, modification time, SHA-256 and SHA-1, and the Drive item and version it matches. The SHA-1 is the one
Proton signs into the version's extended attributes, so the record also ties the local file to the Drive's copy.

- Computed while the content passes through DA Drive's Linux file layer (the bytes actually uploaded or written),
  not by reading the file again afterwards.
- Kept in the vault-encrypted store (`DADrive.Secrets`), like the sign-in: no names, but content hashes can still
  say "this is that known file", so they are not left in plain files.
- Always on: it is a safety feature, and it records no names or history. Deletable from Settings, like the change
  journal.

### 2. A background check ("scrub")

A low-priority pass reads each synced file again and compares it with its record:

- **Size and modification time unchanged, content different: silent corruption.** The file is reported; nothing is
  uploaded.
- Size or time changed: an ordinary edit, left to the engine.
- No record yet (files synced before this feature): the first pass records it. Corruption that happened before then
  cannot be told from an edit, except by comparing with the Drive (below).

Pacing and control:

- Spread out: by default every file is checked once every 30 days, reading at most a set rate (a setting), and
  paused while the computer is on battery or busy syncing.
- Never on the UI thread and never holding anything up: it runs in the service, reads with the same limits as
  every other disk access, and Stop or Quit ends it at once.
- Sync folders are on local ext4 or btrfs only (DA Drive refuses others), so no network share is involved.
- Progress is shown in the app: when the last full pass finished, how far the current one is, what it found.

### 3. When corruption is found

Nothing happens on its own; the user is asked, in the same place as held removals:

- **Restore from the Drive** (the default): download the Drive's copy, verified as every download is, put the
  corrupted file in the desktop Trash rather than deleting it, and record the restored one.
- **Keep this version**: for the rare case where the change was deliberate but kept the old time (some tools
  restore modification times). It is then uploaded as a new version, as any edit would be.
- Until the user answers, the file is held: a later edit of it is not uploaded over the Drive's good copy without
  asking.

### 4. The Drive's copies (decided against)

**Not to be built** (the owner, 2026-12-08): each file is checked when it is synced or
downloaded, which is what matters. The design below is kept as it was written.

The Drive's copies are checked whenever they are downloaded. A periodic check of them all would mean downloading
everything (about 2 TB here), so it is **off by default**: a setting turns on a slow pass, capped at so many GB a
day, that downloads and verifies files the local scrub has not touched in a while. It respects Proton's rate
limits and stops at the first sign of throttling.

## Tests

- A synced file whose bytes are changed on disk with its modification time put back is reported, with nothing
  uploaded; restoring brings back the Drive's content, and the corrupted file is in the Trash.
- An ordinary edit (time changed) is not reported.
- "Keep this version" uploads the local content.
- A held file's later edit is not uploaded without asking.
- The scrub stops within seconds when asked, and resumes where it left off.
- The record holds no file names; it is unreadable without the vault key.
- Run on ext4 and btrfs (on btrfs a rotted block is reported by the file system as a read error; that must be
  reported as corruption too, not as a crash or a skipped file).

## Status (2026-11-30)

- **Done:** the content record (1), the background check (2) and Restore, Keep and the hold (3), with tests for
  each through the whole service on the stand-in Drive, including that a damaged file is not uploaded, that
  Restore keeps the same file (so there is nothing to sync) and that a held edit waits for the choice.
- **Found while building it:** Proton's sync engine does not upload a file whose content changed but whose size
  and time did not. So rot is not spread on its own; the danger was the next edit, which the hold now covers.
- **Still to do:** a Settings section (the reading rate, how often, deleting the record), showing in the app when
  the last full check finished and how far the current one is, and the optional check of the Drive's copies (4).
- **Added 2026-11-30, done 2026-12-01:** check each encrypted block in full before it is uploaded: decrypt it and
  compare a hash of the result with a hash of the plaintext block (SDK patch 0002). Measured on one core: 2.3 s per GiB
  to check, against 5.3 s per GiB to encrypt; a block that differs goes through the SDK's own retry, encrypted again.
  Proton's JavaScript SDK has a whole-Drive diagnostic that can download files and compare them with their signed
  SHA-1 and size (`diagnostic/sdkDiagnosticBase.ts:115-330`); its content mode is a model for (4).

## Order

After Phase 1 of the hostile-server plan, before its Phase H: rot on an ext4 disk is a far likelier way to lose a
file than a malicious server, and this work stands on its own.
