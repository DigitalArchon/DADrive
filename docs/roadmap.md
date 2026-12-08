# What is still to be built: the plan

8 December 2026, after `1.0.0-rc.9`. Everything DA Drive does not do yet, and how each is to
be done, in the order proposed. Each item ends with how it is tested and what is still to be
decided. Sizes are rough: **small** is a day or less, **medium** a few days, **large** a week
or more.

The rules every item keeps, as everything before it did: nothing is lost or replaced without
going to a Trash; nothing waits without a limit; the server's word is checked, not trusted;
nothing is sent to Proton that its own apps would not send, and no more often; each change
comes with a test that fails without it, and a full lab run before a release.

## Order

| Phase | What | Why then |
| --- | --- | --- |
| 1 | Release work for 1.0.0 and the public repository | Needed before anyone else tries it |
| 2 | Tests that fail only under load | Every later phase relies on the lab run |
| 3 | Small features: damage-check settings, encrypted-folder gaps, more file managers, thumbnails | Each stands alone, and each is small |
| 4 | Codes with symbols | Waits on a decision (below) |
| 5 | Checking the Drive's own copies | Needs care with what Proton allows |
| 6 | A drive with files on demand | Large; starts with a trial |
| 7 | Editing what others share | Agreed to come with the drive |

## Phase 1: release work

**1.1 Version strings for a release without a suffix (small).** `ProtonApi.Version` and
`AppVersion` assume a prerelease ("1.0.0-rc.9", "…@1.0.0-beta+rc.9"). With `Prerelease`
empty they must give "1.0.0" and "external-drive-dadrive@1.0.0-stable", and `<Version>` in
`src/Directory.Build.props` must match (a test already checks the two agree; it gets the
case without a prerelease). The AppImage name follows `<Version>`. Test: the existing
version test, for both forms; the request header in the stand-in's log.

**1.2 A way in for testers at the top of the README (small).** The prerelease's download,
its SHA-256 and how to check it, making it executable, starting it, trying the Test Drive
first, and the advice to use a spare account and files kept elsewhere. Bug reports go through
**About → Copy details for a report**; the README says detailed logs can hold names. Needs:
the prerelease's link, once the public repository exists.

**1.3 The same advice on the welcome screen (small).** One line under the third-party
notice: "This is a beta: try it first with files you also have elsewhere." Test: the screen
tests look for the line.

**1.4 The public repository and its build (medium, mostly the owner's).** Export the tracked
files only into a fresh repository (the local Git rules that keep `incoming/`, the downloaded
zip and the review reports out do not travel with a copy); check the reporting address in
`SECURITY.md`; tag; build from the tag with `build/check-appimage.sh` (twice, compared);
publish the AppImage with its SHA-256 and the distribution it was built on. The binary built
here names the internal commit, so it is never the one published. Pushing and publishing are
the owner's.

## Phase 2: tests that fail only under load

Four tests failed on the lab's virtual machines with every machine loaded at once, and passed
alone: `LateAdoptionTests` (a file being written when its folder is listed),
`NemoExtensionTests` (its Python test of letting go of a service that takes nothing more),
the change-records test of two swapped files in an encrypted folder, and the hostile-server
key test A1 (medium together).

For each: find what the test waits for with a clock, and what tells instead that the thing
happened (a log line, a state, a file), as the progress wait in `SyncProgressTests` now does.
A limit stays, as a guard against a hang, measured from the last sign of progress. Test: the
six-machine run, all at once, twice without a failure; each test also with the change it
guards undone, to see it still fails.

Also in the lab, not the repository: install Python's `cryptography` on the CachyOS, Omarchy
and Fedora machines, so the Python reader's tests run there too.

## Phase 3: small features

**3.1 The damage check's settings and progress (medium).** Settings: how fast it reads (the
rate it keeps to now, or faster on mains power), how often a full pass comes round (monthly
now), and deleting its record (the checksums of every file, which hold no names but are
a list of what is there). Progress: on each folder's card, "Checked 4,120 of 10,355 files this
month", with the time of the last full pass. All per computer, in the service's settings.
Test: settings round-trip and take effect on the next pass (the pass's own rate shows it);
deleting the record leaves nothing on disk and starts afresh; the card's numbers rise to the
whole.

**3.2 Encrypted folders: three gaps (medium together).**
- **Adding a folder with the header from the recovery sheet** when the Drive no longer has one
  (deleted for good, say). The add screen takes the sheet's header text; the header is checked
  against the code (as `dadrive decrypt --header` does), written to the Drive, and the folder
  added as usual. Refused if the Drive has a header and it differs. Test: a folder whose
  header was deleted for good, added on a new computer from the sheet, syncs and decrypts.
- **Making a plain sync folder forget an encrypted folder it found inside it**, which is
  ignored from then on. A button on the folder's card ("Forget it"), with a question; the
  ignored folder then syncs as plain items do. Test: found, forgotten, synced as plain.
- **Uploads pass on the SHA-1 of what is uploaded,** as Proton's own apps do, so Proton's
  check that what arrived is what was read runs for encrypted folders too. It is the SHA-1 of
  the encrypted content (what Proton stores), never of the plain one. Test: the stand-in
  checks the value on each upload, and refuses a wrong one.

**3.3 Marks and menus in more file managers (medium).** Caja (MATE) runs the same Python
extensions as Nemo (`python-caja`): the Nemo extension with its few differences. Thunar
(Xfce) has no Python extensions: its menus are custom actions (`uca.xml`, which DA Drive
would add to, never replace), and its marks are emblems set through GIO metadata. The same
switch in Settings, shown only where that file manager is installed. Test: as for Nemo, the
extension's own tests against a stand-in service; a look on an Xfce and a MATE session in
the lab (two new VMs, or the desktops installed on an existing one).

**3.4 Thumbnails (medium).**
- **On the Drive page:** Proton keeps thumbnails that its apps upload with photos and
  videos. Shown on the Drive page as the folder is listed, read and checked like any item
  (signed, decrypted with the file's keys; one that fails is not shown).
- **On upload:** the engine has a thumbnail step that DA Drive leaves out now. Made with the
  desktop's own thumbnailers in a separate, time-limited process (a picture can be made to
  crash a decoder). Never for an encrypted folder: a thumbnail is a small copy of the
  picture, readable with Proton's keys, and would undo the second layer. In a plain folder
  it shows Proton nothing new: the thumbnail is encrypted with the file's own key, as its
  content is, and Proton sees only that there is one and its encrypted size.
- Test: a picture uploaded with a thumbnail shows it on the Drive page here and in the
  stand-in's store; none is made inside an encrypted folder; a thumbnailer that hangs or
  crashes is let go of, and the upload goes on without one.

## Phase 4: DA Drive codes of the user's own choosing (medium)

**Decided (owner, 8 December):** the user may enter whatever they want as the code, with a
minimum strength enforced. Today a self-made code must be 32 letters and digits.

- **Any text,** in any script, as typed (normalised to Unicode NFC, so the same words typed on
  two computers give the same code), stretched into the key with a slow, memory-hard function
  (Argon2id; its parameters stored beside the folder key, so they can be raised later). Each
  guess then costs an attacker about a second of a computer's time and a few hundred MB of
  memory.
- **The minimum, proposed:** at least 16 characters, and an estimate of at least 70 bits
  of guessing work from a strength estimator in the manner of zxcvbn (dictionary words, names,
  keyboard runs, repeats and dates count for little). Refused below that, with what would
  make it stronger. The 32-character codes DA Drive makes are unchanged and remain the
  default offered.
- **A change of format:** a folder whose key comes from such a code says so in its header;
  an older DA Drive refuses it rather than misreading it; `dadrive decrypt` and the Python
  reader learn it too; the recovery sheet says which kind of code it is.
- **Test:** the strength rules on examples from each class (word lists, keyboard runs, long
  random text, other scripts); a folder made with a passphrase opens on a second computer and
  with both recovery tools, and is refused by a build that predates it; the same passphrase
  typed in another normalisation opens it.

## Phase 5: checking the Drive's own copies (large)

Not the same as the damage check, which re-reads the local files monthly (or on **Check for
damage now**) against the checksums recorded when they synced, nor **Check my Drive**, which
reads every item's keys, names and signatures on the Drive but no file contents. Today the
contents of a file's copy on the Drive are checked only when it is downloaded: a stored copy
that went bad, or was replaced, unseen, is found only when it is next needed. A periodic check would
read each file's blocks, check them against the signed list of their hashes and against the
local record, and keep nothing. It means downloading everything, which Proton's rules for
third-party apps discourage when done often. So: very slowly (all of a large Drive over many
weeks), only while the computer is on mains power and otherwise idle, stopped at the first
sign of rate-limiting, off unless turned on, and with what it costs said in Settings. A copy
that fails is reported, with the local file (if it is good) offered as the copy to put back.
Test: the stand-in serves a block with a changed byte and a block list that does not match;
both are reported, and nothing local changes.

**To decide:** whether it is worth the traffic, or whether a sample (a few files a day) is
enough.

## Phase 6: a drive with files on demand (large)

Designed in [desktop-sharing-drive-plan.md, part 4](desktop-sharing-drive-plan.md#part-4-a-drive-with-files-on-demand),
with the owner's answers: an added way to use a folder, real files staying the default; a
file opens only once it is whole and checked, except video in formats that can play while
incomplete. In short:

1. **The trial,** before anything is built for real: Proton's engine in its on-demand mode
   over an ordinary folder (no mount), then a pass-through mount with a gate on open, on
   Mint, CachyOS, Fedora and Ubuntu, ext4 and btrfs. It decides between building on Proton's
   engine (the advice) and a second engine.
2. **The Linux on-demand file layer,** with the engine's scenario tests run against it.
3. **The helper,** a small program that mounts the store, restarted at most three times in
   five minutes, and never leaving a mount that hangs whoever touches it.
4. **Service and app:** adding a folder with files on demand, the states (on the Drive only,
   here, always kept), Keep on this computer, Free up space.
5. **Attack tests through the mount:** every download attack the suite has, by opening the
   file.
6. **File managers:** the three states as marks and menu items in Nemo, Dolphin and Files.

Open from the design (assumed, not yet seen by the owner): the helper in Rust needing
`fuse3`, nothing freed automatically at first, and how video is told apart and checked
before it is whole.

## Phase 7: editing what others share with you (medium)

Agreed to come with the drive ("Later, with the drive"). Read only today. For an item shared
with you as an editor: uploads, renames and new files inside it, made with the share's keys
and signed with your own address key, as Proton's apps do; conflicts kept as for your own
items; refused where your role is viewer. On the Drive page first, then (with phase 6) on
demand. Test: on the stand-in, an editor's change reaches the owner signed by the editor, a
viewer's is refused before anything is sent, and a key the sharer changes is held as other
people's changed keys are; then live, between the test account and the owner's account, both
ways.

## Decisions wanted from the owner

1. Codes of the user's own choosing (phase 4): **decided**, build them, with a minimum
   strength; the proposed minimum is still to be agreed.
2. The Drive-copy check (phase 5): wanted at all, given the local damage check and the check on
   every download; and if so, all files slowly, or a daily sample.
3. Thumbnails (3.4): uploading them for plain folders (never for encrypted ones).
4. More file managers (3.3): a lab VM with the MATE and Xfce desktops (Linux Mint's editions
   would fit), for Caja and Thunar.
