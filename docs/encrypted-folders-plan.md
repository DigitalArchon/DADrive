# Plan: encrypted folders

Written 2026-12-01, for review before any of it is built. Status: **proposed**, revised the
same day after review (what changed is listed at the end).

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
| Sees how many items, how they nest, when they change | Yes | **Yes, still** |
| Sees each file's size | Yes | **Yes, to the byte** (the plain size follows from the encrypted one) |
| Sees how long each name is | Only with your password | **Yes, to the byte** |
| Sees which items in the folder have the same name | Only with your password | **Yes** (decision D4) |
| Sees modification times | Yes | Yes, in the first version (see decision D2) |
| Sees the encrypted folder's own name | Yes | Yes: it sits in a plain folder |
| Puts in a file or folder of its own making | Held, unless it has your password; then only [change records](change-records.md) hold it | **Cannot**: only what was made with the folder's key opens. Anything else is held |
| Changes a file's content | The same | **Cannot**: any change fails to open |
| Swaps two files in the folder, rolls one back, puts a copy elsewhere in the folder, or removes one | Caught by change records | **Caught by change records only**: the encryption ties content to the folder, not to the file or its place |

Sizes, name lengths and the shape of the tree together can give away a known set of files (a
published archive, a music album) without a single name or byte being read. The manual says so.

It does not protect against a compromised computer that holds the code, and files on the
computer's own disk stay plain (that is what full-disk encryption is for). Proton's own apps
cannot open, preview or share anything in an encrypted folder.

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

### The header must never be the only copy

The folder key is random, so the code alone opens nothing: it takes the code **and** the
folder's header. A header removed from the Drive (on the web, by the server, by a bug), with no
computer left that holds the key, would lose the folder for good, code or no code. So:

- Each computer keeps the header itself (its 82 bytes, as written) in the vault beside the key.
- A computer that finds the header missing from the Drive, or changed, puts its own copy back,
  and says so. The header's removal is never taken as a change to sync.
- The "DA Drive code" card can show, with the code, a **recovery sheet**: each encrypted
  folder's name and its header as text, to keep with the code in the password manager. The
  sheet is useless without the code. `dadrive decrypt` takes a header from the sheet when the
  download has none.
- Signing out clears the vault, as now. The app says, before it does, that encrypted folders
  then need the code again, and their headers on the Drive.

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
not open this folder. (The header does let a guess at the code be tested, as anything locked
with it would; with 160 random bits there is nothing to guess.)

### File content: Tink's streaming AEAD

Tink's AES-GCM-HKDF streaming encryption, with the parameters of its `AES256_GCM_HKDF_1MB`
template:
- Each upload of a file starts with a 40-byte header: one byte giving its length, a fresh random
  32-byte salt, and a 7-byte nonce prefix.
- The **encrypted** content is in segments of 1 MiB (1,048,576 bytes), each sealed with
  AES-256-GCM under a key derived (HKDF) from the streaming key and that salt. A segment's last
  16 bytes are its tag, so it holds 1,048,560 plain bytes; the first, which the header is part
  of, holds 1,048,520. Four segments fill one of Proton's 4 MiB blocks exactly.
- Each segment's nonce holds its number and a last-segment flag. An empty file is the header
  and one empty last segment: 56 bytes.

So a segment cannot be changed, moved, dropped, repeated or cut off, and a file cannot be shortened, without decryption failing. The associated data is `"DA Drive content v1" | folder ID`, so a file cannot be moved into another encrypted folder unnoticed.

Every new version is encrypted afresh, with a new salt and prefix. The overhead is the header
and 16 bytes per segment, so each size follows exactly from the other, and no padding is used in
the first version. An encrypted size no plain size gives (shorter than 56 bytes, or ending
inside a tag) is an item not made by DA Drive: held.

Prior art: Cryptomator also seals content in AES-GCM chunks; Tink's format is chosen because a
phone app can read it with Tink itself.

### Names: AES-SIV

Each name is encrypted with AES-SIV (RFC 5297; Tink's deterministic AEAD with its "raw" output,
which adds no key prefix), with associated data `"DA Drive name v1" | folder ID`, and written
as unpadded base64url of the 16-byte synthetic IV followed by the ciphertext.

- **Deterministic** on purpose: the same name in the same encrypted folder always encrypts the
  same way, so Proton's duplicate-name check and the sync engine's conflict handling work as
  they do in a plain folder. The cost: equal names anywhere in the folder look equal to Proton,
  every name's length shows, and whoever can get a file of a known name into the folder (an
  attachment saved there, say) learns how that name looks and can spot it everywhere in the
  folder. (Decision D4.)
- **Not bound to the parent folder.** Binding would need something of the parent that a
  download from the web app does not carry (Proton's ID for it), or an extra file in every
  folder as Cryptomator has; either way `dadrive decrypt` could no longer open a plain
  download with the code and the header alone. That is the reason. A lesser one: a move made
  on the web inside the encrypted folder still opens.
- **Length**: Proton allows 255 characters per name, which leaves 175 bytes (UTF-8) for the
  plain name. Longer names are not synced in an encrypted folder; the folder's card lists them, as
  it lists names that are not valid text today. Linux allows 255 bytes. (Decision D7.)
  - Names that are not valid text are left out by the Linux file layer (its watcher and its
    listings), before the engine sees them. The length limit goes in the same place, as a
    limit the file layer is given for that sync folder: this is the one change to the local side.
  - The engine makes names of its own (a conflict copy's). One it makes too long for an
    encrypted folder is refused by the layer with the engine's "invalid name" error, which
    leaves the item for the user, and is listed on the card.
- Every encrypted name is base64url, so it never has an extension: Proton files everything
  under a generic type, and no name can start with a dot and be taken for the header file.

.NET has AES, AES-GCM and HKDF but not AES-SIV: it is written here from AES (CMAC and CTR, as
RFC 5297 defines them). RFC 5297's own vectors use keys half the size Tink takes, so the code
takes both sizes: it must match the RFC's vectors, Project Wycheproof's for 64-byte keys, and
names encrypted once with Tink itself and committed.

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
and the journal can later restore by name. (The record files hold those names and hashes, and
are themselves locked under the code.) The local side changes in one place only: the limit on
name length, above.

### What the layer does

- **Listing and item details:** child names decrypted; sizes turned from encrypted to plain;
  the header file left out. An item whose name does not decrypt (made on the web or by the server)
  is held through the existing held-item mechanism: not synced, never taken as removed, and listed
  for the user as "made outside DA Drive, not encrypted".
- **Change feed:** names decrypted and sizes turned, as for listings; entries that do not
  decrypt are dropped and the item held.
- **Upload:** name encrypted; the engine's plain stream is encrypted on the way.
  - The encrypted size is worked out up front. A file that grows or shrinks while it is read
    ends the upload (Proton's uploader checks the size it was told); the engine tries again.
  - **Nothing is ever encrypted twice under one key and nonce.** Proton's uploader reads the
    stream forward, but rewinds it and sends again when a small upload fails
    (`FileUploader.UploadFromStreamAsync`), and any uploader may. If the file changed in
    between, the same segment key and nonce would seal two different contents, which breaks
    AES-GCM for that file: the two give away their difference, and allow forgery. So the layer
    remembers each segment's tag from the first time it is sealed in an upload (16 bytes per
    MiB), and a segment that seals differently on a later read fails the upload. The engine
    tries again later, with a new salt.
  - The SHA-1 the engine passes for Proton to check is the plain content's, so it is not passed on. The authenticated encryption checks the whole of it instead.
  - The engine hands every upload a source of thumbnails and of photo details (camera, place,
    size). DA Drive's are empty today; the layer puts empty ones in their place itself, so
    that neither can ever leave an encrypted folder whatever is built later.
- **Download:** decrypted as it is written; a segment that fails, or a missing last segment, fails
  the download before the engine names the file (the engine's temporary file is discarded, and
  it treats the failure as "try again later"). The Drive's SHA-1 is of the encrypted content, so
  the engine is given none, and the Linux file layer then skips that check (it does when there
  is none).
- **Make folder, rename, move:** names encrypted.
- **Remove:** unchanged.

### Boundaries

- **An encrypted folder is a sync folder of its own.** It cannot be inside another sync
  folder, nor hold one, on the computer or on the Drive (DA Drive already refuses sync folders
  that overlap on the Drive, and that check stays as it is).
- **An encrypted Drive folder found inside a plain sync folder** (made there on another
  computer, or moved there) cannot be synced by either: not as plain files, and not as an
  encrypted folder of its own, since it is inside a synced one. (Decision D8.)
  - Every engine's view of the Drive gets a small guard, plain folders' included. When a
    listing of a folder shows a header file in it, the guard holds everything in that folder
    (the existing held-item mechanism: nothing is downloaded, and nothing is taken as removed),
    remembers the folder, and from then on shows the folder itself as held and refuses any
    upload into it, as DA Drive already does for a folder the server planted.
  - The local folder of that name stays as it is (empty, if it was new). The app says what it
    is and what to do: move it out of the synced folder on the Drive page, then add it as an
    encrypted folder.
  - A header the server plants in a plain folder therefore stops that folder syncing, loudly;
    a server can stop a folder syncing in any case. Nothing local is removed.
  - A file called `.dadrive-encrypted` on the computer is never uploaded from a plain sync
    folder (one more name the sync leaves out, like the desktop's Trash folders, and listed
    on the card): it would switch the folder off for every other computer.
- **A sync folder set up as encrypted is never treated as plain**, whatever the Drive shows:
  with the header gone, hidden or changed, it goes on encrypting with the key it has, and
  puts the header back.
- **The Drive page** shows and downloads the insides of an encrypted folder decrypted, when this
  computer has the code (so a held item can be looked at before it is accepted). Its view of
  the Drive is one client for the whole Drive, not one per sync folder, so it cannot be "the
  same layer" as an engine's: for each item it finds the encrypted folder it is in by walking
  up to a folder whose key this computer holds (the answer is kept for the folders passed),
  and decrypts with that. Moving an item into or out of an encrypted folder there is refused: it
  would leave a plain item inside, or an encrypted one outside. Uploading into an encrypted
  folder from the Drive page comes later (decision D5).
- **Change records' starting point** and **Check my Drive** read through the same layer.

### Setting one up

- **New:** Folders, **Add**, then "a new encrypted Drive folder" with a name.
  - DA Drive makes the key and the header, keeps both in the vault, makes the Drive folder and
    writes the header to it, then reads the header back from the Drive and compares it. Only
    then does anything else go up: no file is ever encrypted under a key whose header is not
    known to be on the Drive.
  - The app says that the folder's own name is visible to Proton, and that everything inside it is not.
  - The local folder may already hold files: they go up encrypted.
- **On another computer:** Folders, **Add**, then "an encrypted Drive folder from another
  computer", and pick it. The user says it is encrypted; DA Drive does not work it out from
  what the Drive shows. With no code on this computer yet, it asks for it first.
  - If the folder has no header, or the code does not open it, adding is **refused**, with
    the reason. It is never added as a plain folder instead: a server that hid the header
    would otherwise get every new file unencrypted.
  - Picking such a folder under the plain "a Drive folder" choice, when its header shows, is
    refused too, with a pointer to the right choice.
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
folder downloaded from Proton's web app, it writes out the plain files. It reads the web app's
zip file as it is: encrypted names run to 255 bytes, which some file systems cannot hold
unpacked (an eCryptfs home folder stops at 143). The format is also written up in full in this
repository, with a short Python script that decrypts it using only the `cryptography` package
(AES-GCM, HKDF and AES-SIV), which every distribution carries; Tink is used once, to make the
test vectors. That script is independent of DA Drive's code, so it also checks it. A user's
files must never be readable by DA Drive alone.

**Opening an encrypted folder takes the code and the folder's header.** Losing the code and
every computer that had it loses the files in encrypted folders; so does losing the header
with every computer and every recovery sheet that had it. Proton cannot help with either. The
app says so when the code is made, and suggests a password manager for the code and the sheet.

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
| E1 | Formats: header, Tink streaming AEAD, AES-SIV; test vectors from Tink, RFC 5297 and Wycheproof; the Python reference script | M |
| E2 | `dadrive decrypt`, from a zip or a folder, with the header from the download or a recovery sheet | S |
| E3 | The layer: listings, details, feed, upload (with the re-read check), download, names, sizes, held foreign items, long names in the file layer, the guard for plain folders, change records and journal through it | L |
| E4 | Service and app: new encrypted folder, adding one on another computer, keys and headers in the vault, the header put back, the recovery sheet, Drive page reading and downloading, the texts | L |
| E5 | Tests across the whole, documentation (manual, README), and a lab run at scale | M |

About twice the size of change records. E1 and E2 come first so that nothing is ever uploaded
in a format DA Drive cannot also undo with a separate tool. E3 starts only on top of the
change-records fixes of 2026-12-01 (the plan leans on change records for swaps, rollbacks and
removals), and each phase is reviewed before the next starts: change records landed in a day
and a review then found three ways past them.

## Tests

- **Formats:**
  - Tink's own output decrypts here, and output from here decrypts in Tink: vectors made once with Tink and committed.
  - AES-SIV matches RFC 5297's vectors and Wycheproof's.
  - Any byte changed, any segment moved, dropped, repeated or cut off, or the last-segment flag forged, fails.
  - A wrong code fails the header.
  - Plain and encrypted sizes turn into each other exactly, and an encrypted size no plain size gives is refused.
- **The layer:**
  - Sizes at every segment edge (0, 1, a segment less one, a segment, a segment plus one, many).
  - Re-reading any region while uploading gives the same bytes; with the file changed in between, the upload fails and no second sealing of a segment is ever handed on.
  - Names at 175 and 176 bytes, and a conflict copy's name that passes 175.
  - Names in every script.
  - Thumbnails and photo details given to an upload never reach Proton's client.
- **End to end, on the stand-in Proton:**
  - **Encryption:** two computers sync an encrypted folder, and no request either sends holds a plain name or any plain content. This is checked the way the native sign-in test checks that the password is never sent.
  - **Two computers:** renames, moves and conflicts between them.
  - **Large files:** several segments and several of Proton's blocks.
  - **Made outside DA Drive:** an item made on the web is held.
  - **Bad headers:** a missing or swapped header is refused when a folder is added; adding is never turned into adding a plain folder.
  - **Header removed later:** the folder goes on encrypting, and the header is put back.
  - **Wrong code:** refused.
  - **Plain parent:** a plain sync folder holding an encrypted Drive folder holds it whole and uploads nothing into it; a local `.dadrive-encrypted` in a plain folder is not uploaded.
  - **Change records:** they work across encrypted folders.
  - **Recovery:** `dadrive decrypt` recovers a folder downloaded as the web app gives it (the zip), and one whose header comes from a recovery sheet.
- **Lab:**
  - Both machines.
  - Encryption throughput on a folder of several GB, against a plain one.

## Decisions for review

- **D1. One code for change records and encrypted folders.** Recommended: yes, with separate
  keys derived from it. The alternative, a code per folder, means more codes to keep. A
  folder-only code, for sharing one folder without the whole code, can be added later.
- **D2. Modification times.** The first version leaves them visible to Proton. Hiding them needs the real time stored inside the encrypted content. The sync engine, though, sets a downloaded file's time from what the Drive lists before the content arrives. So hiding times means a change in how the local layer finishes a download. Recommended: later, as its own step.
- **D3. Segment size.** 1 MiB (Tink's `AES256_GCM_HKDF_1MB`). A smaller size costs more overhead and speed for no gain here.
- **D4. Names not bound to their folder.** Recommended, as above: a plain download stays openable with the code and the header alone. The cost is that Proton can see which items anywhere in the folder share a name, and how long every name is.
- **D5. Uploading into an encrypted folder from the Drive page.** Recommended: later. The first version reads and downloads there, and uploads only through the sync folder.
- **D6. Which folders.** Decide before the first upload: your four folders coming from Seafile
  are the ideal case, since an encrypted folder must start empty on the Drive.
- **D7. Names longer than 175 bytes.** Recommended: not synced in the first version (listed). A "long names" file per folder, as some other tools use, can come later.
- **D8. An encrypted folder inside a plain sync folder.** Recommended: not allowed in the first version. Found there, it is held whole and the user is told to move it out. Letting the two nest would mean an exception to the overlap rule and an engine that leaves a subtree out, neither of which exists today.
- **D9. Copies of the header.** Recommended: in each computer's vault, put back on the Drive when missing, and on a recovery sheet the user can keep with the code. The alternative, a folder key worked out from the code alone, would need no header but could never give one folder away without the whole code.

## Changes after review (2026-12-01)

- **Uploads:** a segment is never sealed twice with different content (Proton's uploader does rewind); thumbnails and photo details are cut off in the layer itself.
- **The header:** kept in every vault, put back when missing, and on a recovery sheet; losing it is named as a way to lose the folder.
- **Adding on another computer:** the user says the folder is encrypted, and a missing header refuses the add; a new folder's header is read back before anything goes up; a folder set up as encrypted never turns plain.
- **Plain sync folders:** an encrypted folder inside one is held whole, not "left out and added on its own", which the overlap rule forbids (D8).
- **What Proton still sees:** exact sizes and name lengths, equal names anywhere in the folder; swaps and rollbacks inside a folder are caught by change records only.
- **Smaller:** the long-name limit goes in the Linux file layer; the Drive page needs its own way to find an item's encrypted folder; Tink's segment sizes spelled out; Wycheproof vectors; the reference script on `cryptography`; `dadrive decrypt` reads the zip; E4 is large, and each phase is reviewed.
