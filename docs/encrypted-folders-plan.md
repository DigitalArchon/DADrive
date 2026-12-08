# Plan: encrypted folders

Written 2026-12-01. Status: **built** (2026-12-02), phases E0 to E4 and the documentation of
E5, each reviewed and tested as described under Phases. Since run on real Proton accounts, with
up to three computers on one account (see [how it was tested](beta-testing.md)); **not yet at
scale on a real account:** the manual lists what to try first. What changed between the
plan and what was built is listed at the end.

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
| Sees modification times | Yes | Yes (decision D2) |
| Sees the encrypted folder's own name | Yes | Yes: it sits at the top of the Drive, which is plain |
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
- **Length: every name the computer can hold fits** (decision D7). Proton's apps allow a name
  255 characters, counted as UTF-16 units, and they are the only ones counting: the server
  never sees a name, only Proton's encryption of it (`NodeOperations.ValidateName` in Proton's
  SDK, which follows the web app's check). Base64url holds a name of up to 175 bytes (UTF-8) in
  that. Linux allows 255 bytes, so a longer name is written in a **denser form** instead:
  - 14 bits per character, each written as the CJK ideograph numbered U+4E00 plus those bits
    (U+4E00 to U+8DFF: all in use since Unicode 1.1, one UTF-16 unit each, and left alone by
    Unicode normalisation).
  - After the last byte comes a single 1 bit, then 0 bits to fill the last character, so that
    every length reads back one way only.
  - The longest name (255 bytes, 271 once encrypted) takes 155 characters.
  - **One name, one form:** up to 175 bytes always base64url, longer always the denser form.
    A name found in the other form, or one that reads back to anything but a whole number of
    bytes, was not made by DA Drive: held.
  - The cost is in a download from the web app: a name in the denser form takes up to 465
    bytes in UTF-8, more than a Linux file system holds, so such a folder cannot be unpacked
    as it is. `dadrive decrypt` reads the zip itself for that reason.
  - Nothing changes on the computer's side: the file layer and the engine work with plain
    names, limited as in any sync folder.
- No encrypted name, in either form, has a dot in it: Proton files everything under a generic
  type, and no name can be taken for the header file.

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
are themselves locked under the code.) The local side does not change at all.

### What the layer does

- **Listing and item details:** child names decrypted; sizes turned from encrypted to plain;
  the header file left out. An item whose name does not decrypt (made on the web or by the server)
  is held through the existing held-item mechanism: not synced, never taken as removed, and listed
  for the user as "made outside DA Drive, not encrypted".
- **Change feed:** names decrypted and sizes turned, as for listings. The feed is the whole
  Drive's, and an entry says only its parent's ID, so the rule needs no knowledge of the tree:
  an entry that carries a name is passed on only if the name decrypts with this folder's key.
  Everything else is dropped: items elsewhere on the Drive (which the engine ignores anyway),
  the header, and items in the folder that DA Drive did not make. The engine never hears of
  those, so nothing is downloaded, renamed or removed because of them, and no name ever
  reaches it as the Drive has it.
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

- **An encrypted folder is a folder at the top of the Drive ("My files"), and a sync folder of
  its own.** Never anywhere else, and never inside another sync folder or holding one, on the
  computer or on the Drive. This is not a limit of the first version: nesting is never
  supported (decision D8).
  - A new encrypted folder is always made at the top of the Drive, and only a folder at the
    top can be added as one.
  - DA Drive already refuses sync folders that overlap on the Drive, and that check stays as
    it is. So a computer that syncs the whole Drive as one sync folder cannot also have an
    encrypted folder; the app says so when one is added.
  - An encrypted folder that has been moved away from the top (on the web, or by the server)
    is not synced until it is moved back: its card says so, and nothing on the computer is
    removed. It is checked when the folder's sync starts and whenever the Drive reports the
    folder itself changed.
- **An encrypted Drive folder found inside a plain sync folder** (a sync folder of the whole
  Drive sees every one; elsewhere, one moved there) is never synced through it: not as plain
  files, and not as encrypted ones.
  - Every plain engine's view of the Drive gets a small guard. When a listing of a folder
    shows a header file in it, or the change feed tells of one, the guard holds everything in
    that folder (the existing held-item mechanism: nothing is downloaded, and nothing is taken
    as removed), remembers the folder with the sync folder's state, and from then on shows the
    folder itself as held, drops what the feed says of it, and refuses anything made in it,
    moved into or out of it, or removed from it, the folder itself included.
  - A listing is read through before any of it is passed to the engine: the header may come
    last, and the items before it must not have gone out as files to download by then.
  - **At any depth.** The engine may know folders below the encrypted one from before the
    header was seen, and what concerns them names only their own parent. So when a folder is
    found encrypted, the folders below it are read from the Drive once and remembered with it,
    and every folder met in it later is added. Until that is done nothing is passed on: calls
    wait, and what the feed says is kept back and judged afterwards.
  - What was found is written to disk before it is relied on. If that record is lost while
    the engine's own state is there, the whole sync folder is read from the Drive again before
    anything is passed on: the guard never assumes there is nothing to guard.
  - A header the feed tells of elsewhere on the Drive (the feed is the whole Drive's) is
    looked up, and is none of this sync folder's business if its folder is not in it.
  - The local folder of that name stays as it is: empty if the engine had made it before the
    header was seen, and not made at all otherwise. The app says what it is: an encrypted
    folder, synced only as a sync folder of its own from the top of the Drive.
  - A header the server plants in a plain folder therefore stops that folder syncing, loudly;
    a server can stop a folder syncing in any case. Nothing local is removed.
  - A file called `.dadrive-encrypted` on the computer is never uploaded from a plain sync
    folder: it would switch the folder off for every other computer. The upload is refused,
    and shows among the folder's failed items with the reason.
- **A sync folder set up as encrypted is never treated as plain**, whatever the Drive shows:
  with the header gone, hidden or changed, it goes on encrypting with the key it has, and
  puts the header back.
- **The Drive page works inside an encrypted folder as it does anywhere**, when this computer
  has the folder's key (decision D5): listing, downloading, uploading, making a folder,
  renaming, moving within the same encrypted folder, and removing. Names and content pass
  through the same encryption as a sync engine's, with the same checks (the header left out,
  an item not made by DA Drive shown as held, no segment sealed twice, no thumbnail).
  - The Drive page's view of the Drive is one client for the whole Drive, not one per sync
    folder. So the encryption is given a way to find an item's folder key instead of one fixed
    key: it walks up from the item to the top of the Drive (the answer is kept for the folders
    passed) and takes the key of the top folder it arrives in, if this computer holds one. An
    engine's is the same code with the one key it was started with.
  - Without the key (the folder is encrypted, but not added on this computer and no code
    here), the page shows the folder as encrypted and refuses to change anything in it: an
    upload there would be a plain file in an encrypted folder.
  - Moving an item into or out of an encrypted folder, or between two, is refused: it would
    leave a plain item inside, an encrypted one outside, or one under the wrong key. (Download
    and upload does it.)
  - Moving, renaming or removing the header file is refused, and so is moving the encrypted
    folder itself away from the top. Renaming the folder is allowed: its name is plain.
- **Change records' starting point** and **Check my Drive** read through the same layer.

### Setting one up

- **New:** Folders, **Add**, then "a new encrypted Drive folder" with a name. It is made at
  the top of the Drive.
  - DA Drive makes the key and the header, keeps both in the vault, makes the Drive folder and
    writes the header to it, then reads the header back from the Drive and compares it. Only
    then does anything else go up: no file is ever encrypted under a key whose header is not
    known to be on the Drive.
  - The app says that the folder's own name is visible to Proton, and that everything inside it is not.
  - The local folder may already hold files: they go up encrypted.
- **On another computer:** Folders, **Add**, then "an encrypted Drive folder from another
  computer", and pick it from the folders at the top of the Drive. The user says it is
  encrypted; DA Drive does not work it out from what the Drive shows. With no code on this
  computer yet, it asks for it first.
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
  - Uploading there makes a plain item, which is never synced. The folder's card names it, and
    the Drive page shows it as it is and can encrypt it into the folder (read as Proton has it,
    uploaded encrypted, the plain one trashed), download it, move it out or trash it: all
    through Proton's client below the encryption, and only for an item that is found, at that
    moment, to be in an encrypted folder this computer can open and not made by that folder's
    key. Taking one in is the user's decision, asked for with the name shown: it is how
    something not made with the key gets into the folder, and it is never done unasked. It is
    held to what was shown: the same name, and for a folder the same count of files, folders
    and bytes (at most 2,000 items, 32 deep), taken in item for item as it was counted. Only
    a name that is not ours is taken in or moved out: an item with one of our names and a
    size no encrypted file has is shown as changed on the Drive, and can only be downloaded
    as it is or trashed.
    (DA Drive's own Drive page encrypts what it uploads there.)
  - Moving one of DA Drive's items there, into a folder made on the web or to another place
    with a new name, is for the computers that item's removal: it is no longer where and what
    DA Drive made it. As with any removal on the Drive, it is held if change records are on;
    without them the computers' copies go to the desktop's Trash, through the same brake and
    questions as any removal. Moving it back, under its name, brings it back.
- Proton's version history keeps working: each version is a whole encrypted file.
- Thumbnails: DA Drive uploads none today. When thumbnails are built, encrypted folders must never get any: a rule for later, and a test.

## Phases

Each phase is its own branch from `main`, merged fast-forward after every suite passes on the
lab machines (ext4 and btrfs) and the AppImage builds identically twice.

Tests never reach Proton, so one thing here rests on reading Proton's code and not on a run:
that a name in the denser form (CJK characters, up to 465 bytes) is taken by Proton's servers.
A name of 255 CJK characters, which Proton's own apps allow, is larger still. It is the first
thing to try on a real account before any folder is trusted to this (E5 lists the checks).

| Phase | What | Size |
|---|---|---|
| E0 | The DA Drive code as its own card and lifecycle; change records use it | S |
| E1 | Formats: header, Tink streaming AEAD, AES-SIV, both forms of a name; test vectors from Tink, RFC 5297 and Wycheproof; the Python reference script | M |
| E2 | `dadrive decrypt`, from a zip or a folder, with the header from the download or a recovery sheet | S |
| E3 | The layer: listings, details, feed, upload (with the re-read check), download, names, sizes, held foreign items, the guard for plain folders, change records and journal through it | L |
| E4 | Service and app: new encrypted folder (top of the Drive only), adding one on another computer, keys and headers in the vault, the header put back, a folder moved from the top not synced, the recovery sheet, the Drive page working inside encrypted folders, the texts | L |
| E5 | Tests across the whole, documentation (manual, README), a lab run at scale, and the list of checks to make on a real account | M |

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
  - Names at 175, 176 and 255 bytes: the form changes at 176, and each reads back.
  - A name in the wrong form for its length, and one with stray bits at the end, is held.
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
  - **Top of the Drive only:** an encrypted folder cannot be made or added anywhere else, nor beside a sync folder of the whole Drive; one moved from the top is not synced until it is back.
  - **Drive page:** an upload, a new folder, a rename and a move made there inside an encrypted folder send no plain name or content, and sync to the other computer; a move across the folder's edge is refused; without the key nothing in the folder can be changed.
  - **Change records:** they work across encrypted folders.
  - **Recovery:** `dadrive decrypt` recovers a folder downloaded as the web app gives it (the zip), and one whose header comes from a recovery sheet.
- **Lab:**
  - Both machines.
  - Encryption throughput on a folder of several GB, against a plain one.

## Decisions (settled 2026-12-01)

- **D1. One code for change records and encrypted folders.** Yes, with separate keys derived
  from it. A folder-only code, for sharing one folder without the whole code, can be added
  later.
- **D2. Modification times stay visible to Proton.** They are not encrypted. Hiding them
  would need the real time stored inside the encrypted content, and a change in how the local
  layer finishes a download (the engine sets a file's time from the Drive's listing before the
  content arrives). A maybe for the future; nothing in the format stands in its way.
- **D3. Segment size.** 1 MiB (Tink's `AES256_GCM_HKDF_1MB`).
- **D4. Names not bound to their folder.** A plain download stays openable with the code and
  the header alone. The cost is that Proton can see which items anywhere in the folder share a
  name, and how long every name is.
- **D5. The Drive page works inside encrypted folders from the start,** uploads included.
- **D6. Which folders.** The four folders coming from Seafile first: an encrypted folder must
  start empty on the Drive.
- **D7. Long names work from the start.** Every name the computer can hold syncs; names over
  175 bytes are written in the denser form (see Names).
- **D8. Encrypted folders are folders at the top of the Drive only, for good.** One inside a
  sync folder, or below another folder, is never supported. Found inside a plain sync folder,
  it is held whole.
- **D9. Copies of the header.** In each computer's vault, put back on the Drive when missing,
  and on a recovery sheet the user can keep with the code.

## Changes after review (2026-12-01)

- **Uploads:** a segment is never sealed twice with different content (Proton's uploader does rewind); thumbnails and photo details are cut off in the layer itself.
- **The header:** kept in every vault, put back when missing, and on a recovery sheet; losing it is named as a way to lose the folder.
- **Adding on another computer:** the user says the folder is encrypted, and a missing header refuses the add; a new folder's header is read back before anything goes up; a folder set up as encrypted never turns plain.
- **Plain sync folders:** an encrypted folder inside one is held whole, not "left out and added on its own", which the overlap rule forbids (D8).
- **What Proton still sees:** exact sizes and name lengths, equal names anywhere in the folder; swaps and rollbacks inside a folder are caught by change records only.
- **Smaller:** the long-name limit goes in the Linux file layer; the Drive page needs its own way to find an item's encrypted folder; Tink's segment sizes spelled out; Wycheproof vectors; the reference script on `cryptography`; `dadrive decrypt` reads the zip; E4 is large, and each phase is reviewed.

## Changes with the decisions (2026-12-01)

- **Top of the Drive only (D8):** an encrypted folder is made and added there and nowhere else, for good; one moved away is not synced until it is back.
- **Long names (D7):** names over 175 bytes are written in a denser form, so every name Linux allows syncs. The limit in the Linux file layer is gone, and with it the only change to the local side.
- **Drive page (D5):** everything it does works inside an encrypted folder from the start, through the same encryption, which finds the folder's key by walking up to the top of the Drive.
- **Modification times (D2):** left visible; hiding them is a maybe for the future.

## As built (2026-12-02)

What differs from the plan above, or was settled only while building:

- **The header is not hidden from every view by name alone.** A sync engine's and the Drive
  page's listings leave it out at the top of an encrypted folder; a file of that name anywhere
  else in the folder is an item DA Drive did not make, and is held.
- **A plain sync folder's guard** remembers every folder below an encrypted one, reads them
  from the Drive when the header is first seen, and holds back everything (calls and the
  feed) until it has. If its record is lost it reads the sync folder again before passing
  anything on. A local `.dadrive-encrypted` is refused at upload, not left out by the file
  layer.
- **The change feed** passes an entry on only if its name decrypts. Items in the folder that
  DA Drive did not make are counted on the folder's card: at once when the feed names a
  parent folder the engine has listed or heard of, otherwise after asking the Drive where
  that folder is, one folder at a time and paced (the feed is the whole Drive's, so this is
  never done per item). The count is kept with the engine's state, and an item trashed on
  the web leaves it.
- **The Drive page** finds an item's encrypted folder by looking at every folder from the
  item up to the top of the Drive for a header, so an encrypted folder that was moved under
  another folder is still one there. A folder set up on this computer is known by its key,
  whatever the Drive shows. What was found encrypted, and every folder listed or reached
  inside it, stays so until DA Drive is restarted; what was found plain is looked at again
  after five minutes (a folder at the top of the Drive after twenty seconds, before
  anything is put into it). If the Drive's answers do not add up (no parent, a circle, or
  another place than a moment ago), nothing is changed. With the code but without the
  folder set up here, it opens the folder's header and works in it all the same; without
  the code the folder is locked. When the session ends, the page's view answers nothing
  more and waiting transfers are stopped.
- **A folder moved away from the top** is looked at again every two minutes while it is
  away (also after a restart), since its engine is stopped and nothing else would say when
  it is back. "The Drive did not say" is never taken as "it is back".
- **The header** is looked at when a folder's sync starts, when the feed speaks of it, and
  every six hours. A header that cannot be put back is said on the card and tried again
  every five minutes. One that says it was written by a newer DA Drive is left alone, and the
  card says it may not be genuine (it cannot be checked). After three put-backs
  in one run DA Drive stops and says so: two computers holding different keys for one
  folder would otherwise write over each other's header for ever.
- **A header says nothing of which folder it belongs in**, so when a folder is added (or its
  key is had again) the names at its top are tried with the key the header gives: if there
  are items and none opens, the header is another folder's and the folder is not added.
  That check says nothing for an empty folder, or one a server has put an item of the other
  folder into. So besides: each computer writes down the folder's own ID (from its header)
  beside the sync folder when it is added, and takes a key again only from a header with
  that ID; a header whose ID is that of another encrypted folder synced on the computer is
  refused; the Drive page applies the names check before treating a folder as open; and each
  folder has four check letters made from its ID, shown on its card, on the recovery sheet
  and before a folder is added, so that a second computer's first look (which has nothing
  else to go by) can be compared with the first computer's.
- **Added only with one side empty** (the owner's decision, 2026-12-04). An encrypted folder
  that holds files on the Drive is added only into an empty local folder, and one that holds
  nothing yet may be added over local files; with files on both sides it is refused, in the
  window before it is added and by the service. The two sides of an encrypted folder are
  never compared: the Drive's SHA-1 of a file there is of the encrypted file, under that
  upload's own salt, so a comparison has to fetch the start of every file (a block, up to
  4 MiB). One was built on 2026-12-03 and taken out again for its complexity and risk (on a
  slow line it doubled files, S46) for little gain. Plain folders are still compared.
- **A key lost on a computer** (the vault item gone) is had again from the folder's header
  with the code when the folder's sync starts, as on the day it was added. Keys left in the
  vault for folders not on the list are deleted at start.
- **A new folder whose setting up fails** after the Drive folder was made keeps no key, and
  the empty Drive folder is moved to the trash if it can be.
- **Keys left over are not deleted** when the list of sync folders could not be read at
  that start: nothing then says which folders there are.
- **Uploads** do not pass on the plain content's SHA-1, so Proton's own check that what
  arrived is what was read does not run for them; the encryption's own check does (a file
  that changes size, or between two reads, ends the upload).
- **Not built:** adding an encrypted folder with a header from the recovery sheet when the
  Drive has none (the sheet's header works with `dadrive decrypt`, and any computer that syncs
  the folder puts the header back); a way in the app to make a plain sync folder forget an
  encrypted folder it once found (removing and re-adding the sync folder does).
- **Known limits found in review:** an item of DA Drive's that is moved on the web into a
  folder made there, or moved and renamed, is for the computers a removal (held if change
  records are on, else to the desktop's Trash through the usual brake). A size check on its
  own refuses almost nothing: nearly every size is some encrypted file's size.
- **What the Drive page cannot tell,** for an item it has not met in a listing since DA
  Drive started (the sync engines are not open to either of these: they encrypt by the sync
  folder, not by where the Drive says an item is):
  - The item is placed by what the Drive says its parent is. A server that holds the
    account's keys can say that falsely, and have something inside an encrypted folder
    taken as plain for an upload or a rename made straight to it. A server without the keys
    cannot: Proton's own encryption refuses the answer. Items and folders reached by opening
    folders on the page are placed by what was listed, and are not open to this.
  - An encrypted folder that is not set up on that computer is known only by its header. A
    server that leaves the header out of the listing the first time the folder is looked
    at has it taken as plain there. A folder set up on the computer is known by its key.
    (Since 2026-12-02 the page marks such a folder without its being opened: a listing of
    the top of the Drive asks each folder there whether it holds the header's name, with
    Proton's own "is this name free here" request, and reads only a folder that says yes.
    The mark is for show; a server can answer that falsely as it can hide the header, and
    adding a folder or changing anything in it still looks for the header itself.)
- **A very large folder** on the way from an item to the top of the Drive is listed in full
  to look for a header (the one at the top again after twenty seconds, before a change).
  With tens of thousands of items in it, a change made from the Drive page below it can
  run into the page's one-minute limit.
- **Signing in to another account** after a session ended used to forget the first account's
  code and folder keys there and then, and say so afterwards. Which account a sign-in is
  for is the server's word, and a browser signed in to the user's other account is an
  ordinary accident: the user is now asked which account the computer is for, and until
  then nothing is removed and nothing synced (decided 2026-12-02; keeping several accounts'
  set-ups side by side was left for later).
- **Not done:** the watcher's retry delays are still a static that two tests change. (Done
  2026-12-02: an encrypted folder the Drive page has never opened is no longer moved under
  another folder; what is moved below a folder is asked about first.)
