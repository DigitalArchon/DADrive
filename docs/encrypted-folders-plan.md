# Plan: encrypted folders

Written 2026-12-01, for review before any of it is built. Status: **proposed**.

## Goal

A second layer of encryption, on top of Proton Drive's own, for chosen sync folders that hold
especially sensitive files. Inside such a folder, Proton's servers store only names and
content encrypted with a key Proton never sees, even if it has the user's password and Proton
keys. On the user's computers running DA Drive the folder behaves like any other sync folder:
plain files on disk, no extra drive to mount, nothing to unlock after setup. The aim is to make
something like Cryptomator unnecessary for these folders.

Proton's own apps can still see the folder, but only as encrypted names and files they cannot
open. A future DA Drive for Android could read it (the formats below are chosen for that); it is
not part of this plan.

### What it protects, and what it does not

| Proton (or whoever controls its servers) | Plain sync folder | Encrypted folder |
|---|---|---|
| Reads file content | Only with your password | **Never** (needs the DA Drive code) |
| Reads file and folder names | Only with your password | **Never** |
| Learns file types | Yes (stored unencrypted) | No: every file is generic data |
| Sees how many items, how they nest, rough sizes, when they change | Yes | **Yes, still** |
| Sees modification times | Yes | Yes, in the first version (see decision D2) |
| Sees the encrypted folder's own name | Yes | Yes: it sits in a plain folder |
| Swaps, rolls back or removes files unnoticed | Caught by [change records](change-records.md) | The same; also cannot forge content |

It does not protect against a compromised computer that holds the code, and files on the
computer's own disk stay plain (that is what full-disk encryption is for).

## The key: the DA Drive code, generated only

Decided in discussion (2026-12-01): only a code DA Drive generates, never a passphrase the user
chooses. A generated code has nothing to guess, whatever the server holds; it is meant to be
kept in a password manager and pasted on the user's other computers.

- **One code per user, for both features.** The code change records already use (160 random
  bits, eight groups of four in Crockford base 32) becomes "your DA Drive code". Each feature
  takes its own key from it through HKDF-SHA-256 with a different `info` string, so neither key
  says anything about the other. (Decision D1.)
- **A random key per encrypted folder** (32 bytes). It encrypts that folder's names and content
  and never changes. It is stored on the Drive in the folder's **header file**, locked
  (AES-256-GCM) under the key the code gives for folder keys. A computer with the code reads the
  header and so can open every encrypted folder; one without it cannot open any.
- Seafile's encrypted libraries have the same two levels (a random library key locked under the
  user's secret); the difference is that their secret is a password, which the server can test
  guesses against, and which the web interface sends to the server.

## Formats

Standard constructions only, chosen so that a phone app can use an existing, audited library
(Google's Tink exists for Android and Java) instead of a re-implementation.

### Keys from the code and the folder key

```
code (20 bytes)
  └─ HKDF-SHA-256(salt "DA Drive", info "folder keys v1") ─► 32-byte key-wrapping key
folder key (32 random bytes, one per encrypted folder)
  ├─ HKDF-SHA-256(salt folder ID, info "content v1") ─► 32-byte Tink streaming key
  └─ HKDF-SHA-256(salt folder ID, info "names v1")   ─► 64-byte AES-SIV key
```

The code's change-records key keeps its own derivation as it is.

### The header file

At the top of each encrypted Drive folder, named `.dadrive-encrypted`; never synced to the
computer as a file (the layer below hides it).

```
"DADRE" | format version (1) | folder ID (16 random bytes) | nonce (12) | AES-256-GCM(folder key) | tag (16)
```

The associated data is everything before the nonce, so the folder ID and version cannot be
changed without the unlock failing. A wrong code fails the unlock, and DA Drive says the code does
not open this folder. Nothing that would let anyone check a code without trying it is stored.

### File content: Tink's streaming AEAD

Tink's AES-GCM-HKDF streaming encryption, with the parameters of its `AES256_GCM_HKDF_1MB`
template:
- Each upload of a file starts with a header of a fresh random 32-byte salt and a 7-byte nonce prefix.
- The content is split into 1 MiB segments, each sealed with AES-256-GCM under a key derived (HKDF) from the streaming key and that salt.
- Each segment's nonce holds its number and a last-segment flag.

So a segment cannot be changed, moved, dropped, repeated or cut off, and a file cannot be shortened, without decryption failing. The associated data is `"DA Drive content v1" | folder ID`, so a file cannot be moved into another encrypted folder unnoticed.

Every new version is encrypted afresh, with a new salt and prefix. The overhead is the header and 16 bytes per MiB, so the plain size follows exactly from the encrypted size, and no padding is used in the first version.

Prior art: Cryptomator also seals content in AES-GCM chunks; Tink's format is chosen because a
phone app can read it with Tink itself.

### Names: AES-SIV

Each name is encrypted with AES-SIV (RFC 5297; Tink's deterministic AEAD), with associated
data `"DA Drive name v1" | folder ID`, and written as unpadded base64url of the 16-byte
synthetic IV followed by the ciphertext.

- **Deterministic** on purpose: the same name in the same encrypted folder always encrypts the
  same way, so Proton's duplicate-name check and the sync engine's conflict handling work as
  they do in a plain folder. The cost is that equal names in two of its subfolders look equal to
  Proton. (Decision D4.)
- **Not bound to the parent folder**, so a move made on the web inside the encrypted folder
  still decrypts. (Cryptomator binds names to their folder instead, at the cost of extra files
  per folder.)
- **Length**: Proton allows 255 characters per name, which leaves 175 bytes (UTF-8) for the
  plain name. Longer names are not synced in an encrypted folder; the folder's card lists them, as
  it lists names that are not valid text today. Linux allows 255 bytes. (Decision D7.)
- Every encrypted name is base64url, so it never has an extension: Proton files everything
  under a generic type, and no name can start with a dot and be taken for the header file.

.NET has AES, AES-GCM and HKDF but not AES-SIV: it is written here from AES (CMAC and CTR, as
RFC 5297 defines them) and must match the RFC's test vectors and Tink's.

## How it fits into DA Drive

### Where the layer sits

One more layer between Proton's client and the sync engine, for the engines of encrypted sync
folders only, below everything DA Drive already has:

```
sync engine
  └─ removal gate ─ change records (gate, recording) ─ change journal ─ ENCRYPTION ─ Proton's client
```

So the engine, the removal gate, change records and the change journal see plain names and
content. Change records then hash plain content and compare plain names, as for any folder,
and the journal can later restore by name. The local side (the Linux file layer) does not
change at all.

### What the layer does

- **Listing and item details:** child names decrypted; sizes turned from encrypted to plain;
  the header file left out. An item whose name does not decrypt (made on the web or by the server)
  is held through the existing held-item mechanism: not synced, never taken as removed, and listed
  for the user as "made outside DA Drive, not encrypted".
- **Change feed:** names decrypted and sizes turned, as for listings; entries that do not
  decrypt are dropped and the item held.
- **Upload:** name encrypted; the engine's plain stream is encrypted on the way.
  - The encrypted size is worked out up front.
  - The stream lets Proton's uploader seek back, which it does to check each block: any part re-read gives exactly the same bytes, because the segments are encrypted independently with that upload's salt and prefix.
  - The SHA-1 the engine passes for Proton to check is the plain content's, so it is not passed on. The authenticated encryption checks the whole of it instead.
- **Download:** decrypted as it is written; a segment that fails, or a missing last segment, fails
  the download before the engine names the file (the engine's temporary file is discarded, and
  it treats the failure as "try again later"). The Drive's SHA-1 is of the encrypted content, so
  the engine is given none, and the Linux file layer then skips that check (it does when there
  is none).
- **Make folder, rename, move:** names encrypted.
- **Remove:** unchanged.

### Boundaries

- **An encrypted folder is a sync folder of its own.** It cannot be inside another sync
  folder, nor hold one (DA Drive already refuses sync folders that overlap on the Drive).
- **A plain sync folder that holds an encrypted Drive folder** (one another computer made)
  does not sync it as files: a folder holding a header file is left out of the plain folder's sync,
  and the app suggests adding it as an encrypted sync folder of its own.
- **The Drive page** shows and downloads the insides of an encrypted folder decrypted, when this
  computer has the code (so a held item can be looked at before it is accepted). Moving an item
  into or out of an encrypted folder there is refused: it would leave a plain item inside, or an
  encrypted one outside. Uploading into an encrypted folder from the Drive page comes later
  (decision D5).
- **Change records' starting point** and **Check my Drive** read through the same layer.

### Setting one up

- **New:** Folders, **Add**, then "a new encrypted Drive folder" with a name.
  - DA Drive makes the Drive folder, its key and its header, then syncs the local folder into it.
  - The app says that the folder's own name is visible to Proton, and that everything inside it is not.
  - The local folder may already hold files: they go up encrypted.
- **On another computer:** Folders, **Add**, and pick that Drive folder. DA Drive finds the
  header and opens it with the code. With no code on this computer yet, it asks for it first.
- **No converting in place.** Encrypting a plain Drive folder where it is would leave its plain
  versions in Proton's version history and trash. To protect files already on the Drive:
  1. Make a new encrypted folder.
  2. Move the files into it on the computer.
  3. Then delete the old Drive folder and empty Proton's trash.

  Even then, Proton's own backups are out of anyone's reach. The manual says this plainly.
- Folder keys are kept in the vault, so a computer syncs without reading the header each time.

### The code, reorganised

The code stops belonging to change records alone. The Account page gets a "DA Drive code" card:
- **Create**, to make the code and show it once with a copy button.
- **Paste**, to enter it on another computer.
- **Show**, to see it again.

Change records become an on/off switch that uses the code. Turning change records off no longer forgets the code while an encrypted folder needs it.

The code already kept for change records becomes the DA Drive code, with no change to existing records.

### Recovery

From the first version, DA Drive ships a small command (`dadrive decrypt`): given the code and a
folder downloaded from Proton's web app, it writes out the plain files. The format is also written up in full in this
repository, with a short Python script that decrypts it using Tink. That script is independent
of DA Drive's code, so it also checks it. A user's files must never be readable by DA Drive alone.

**Losing the code and every computer that had it loses the files in encrypted folders.** Proton
cannot help. The app says so when the code is made, and suggests a password manager.

### Not changing the code

Changing the code would only re-lock folder keys, while the old header stays in Proton's version
history, readable with the old code. Real rotation means a new encrypted folder and moving the
files into it. Not in the first version; the manual describes the manual way.

## What stays the same, and what Proton's apps see

- Proton's own encryption and signatures apply underneath as for every file; DA Drive's checks
  on them (held items, trusted keys, change records) apply as before.
- Proton's web and phone apps show the folder, a `.dadrive-encrypted` file, and items with names
  like `kA3x0…`, which download as data no one can open without the code.
  - Deleting there is a deletion: held if change records are on.
  - Renaming there makes a name that no longer decrypts: held.
  - Uploading there makes a plain item, which is never synced. The app lists it so the user can move it out or remove it.
- Proton's version history keeps working: each version is a whole encrypted file.
- Thumbnails: DA Drive uploads none today. When thumbnails are built, encrypted folders must never get any: a rule for later, and a test.

## Phases

Each phase is its own branch from `main`, merged fast-forward after every suite passes on both
lab machines and the AppImage builds identically twice.

| Phase | What | Size |
|---|---|---|
| E0 | The DA Drive code as its own card and lifecycle; change records use it | S |
| E1 | Formats: header, Tink streaming AEAD, AES-SIV; test vectors from Tink and RFC 5297; the Python reference script | M |
| E2 | `dadrive decrypt` | S |
| E3 | The layer: listings, details, feed, upload, download, names, sizes, held foreign items, long names, the boundary for plain folders, change records and journal through it | L |
| E4 | Service and app: new encrypted folder, adding one on another computer, keys in the vault, Drive page reading and downloading, the texts | M |
| E5 | Tests across the whole, documentation (manual, README), and a lab run at scale | M |

About one and a half times the size of change records. E1 and E2 come first so that nothing is
ever uploaded in a format DA Drive cannot also undo with a separate tool.

## Tests

- **Formats:**
  - Tink's own output decrypts here, and output from here decrypts in Tink: vectors made once with Tink and committed.
  - AES-SIV matches RFC 5297's vectors.
  - Any byte changed, any segment moved, dropped, repeated or cut off, or the last-segment flag forged, fails.
  - A wrong code fails the header.
- **The layer:**
  - Sizes at every segment edge (0, 1, a segment less one, a segment, a segment plus one, many).
  - Re-reading any region while uploading gives the same bytes.
  - Names at 175 and 176 bytes.
  - Names in every script.
- **End to end, on the stand-in Proton:**
  - **Encryption:** two computers sync an encrypted folder, and no request either sends holds a plain name or any plain content. This is checked the way the native sign-in test checks that the password is never sent.
  - **Two computers:** renames, moves and conflicts between them.
  - **Large files:** several segments and several of Proton's blocks.
  - **Made outside DA Drive:** an item made on the web is held.
  - **Bad headers:** a missing or swapped header is refused.
  - **Wrong code:** refused.
  - **Plain parent:** a plain sync folder holding an encrypted Drive folder leaves it out.
  - **Change records:** they work across encrypted folders.
  - **Recovery:** `dadrive decrypt` recovers a folder downloaded as the web app gives it.
- **Lab:**
  - Both machines.
  - Encryption throughput on a folder of several GB, against a plain one.

## Decisions for review

- **D1. One code for change records and encrypted folders.** Recommended: yes, with separate
  keys derived from it. The alternative, a code per folder, means more codes to keep. A
  folder-only code, for sharing one folder without the whole code, can be added later.
- **D2. Modification times.** The first version leaves them visible to Proton. Hiding them needs the real time stored inside the encrypted content. The sync engine, though, sets a downloaded file's time from what the Drive lists before the content arrives. So hiding times means a change in how the local layer finishes a download. Recommended: later, as its own step.
- **D3. Segment size.** 1 MiB (Tink's `AES256_GCM_HKDF_1MB`). A smaller size costs more overhead and speed for no gain here.
- **D4. Names not bound to their folder.** Recommended, as above: moves made on the web keep working. The cost is that Proton can see when two subfolders hold a file of the same name.
- **D5. Uploading into an encrypted folder from the Drive page.** Recommended: later. The first version reads and downloads there, and uploads only through the sync folder.
- **D6. Which folders.** Decide before the first upload: your four folders coming from Seafile
  are the ideal case, since an encrypted folder must start empty on the Drive.
- **D7. Names longer than 175 bytes.** Recommended: not synced in the first version (listed). A "long names" file per folder, as some other tools use, can come later.
