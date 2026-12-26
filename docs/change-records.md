# Change records: design

Written 2026-12-01. How DA Drive's change records work, for anyone reviewing them. The user's
side is in the manual, [Change records](../MANUAL.md#change-records).

## Why

Every signature check DA Drive makes (see [the hostile-server plan](hostile-server-plan.md))
assumes the server does not have the user's password. Proton serves the code that takes the
password everywhere, the page DA Drive's sign-in opens included, so a server set on it can
capture it, unlock the keys, and sign anything as the user. Change records give the user's computers a second key
the server never sees, so they can tell their own changes from anyone else's.

## Threat model

- The server (Proton, or whoever controls it) holds the user's Proton keys and can make any
  change on the Drive, correctly signed. It can serve any file, any version, any listing, and
  can withhold, delay, reorder, replay or delete anything it stores, the record files included.
- It does not have the code, and cannot run code on the user's computers.
- Goal: no change in a sync folder reaches a computer's disk unless one of the user's DA Drives
  recorded it, or the user accepted it there. Detection, not prevention: the server can still
  change the Drive; it cannot make a computer take the change unnoticed.
- Not a goal: confidentiality, availability, or the Drive page (which shows the Drive as it is).

## Keys and format

- **Code**: the DA Drive code (`DADriveCode`): 20 random bytes, made by DA Drive, shown in
  Crockford base 32 as eight groups of four. Made on one computer, pasted on the others, kept
  in the vault. It has its own card and its own life (`DADriveService.Code.cs`): change
  records take their key from it, are turned on or joined with the code the computer has, and
  turning them off leaves it. A four-character check derived from it (HKDF, its own info)
  lets the user see that two computers have the same code.
- **Keys**: HKDF-SHA-256 (salt `DA Drive change records`, info `v1 key and group`) gives 48
  bytes: a 32-byte AES-256-GCM key and a 16-byte group ID.
- **Files** (`RecordsFormat`): `DADRC` | format 2 | kind (1 base, 2 recent) | group ID (16) |
  computer GUID (16, big-endian) | sequence (8) | base sequence (8) | nonce (12) | ciphertext |
  tag (16). The header is the AES-GCM associated data. The plaintext is a 4-byte big-endian
  length, then that many bytes of Brotli-compressed content (the computer's name, then
  entries), then zeros up to a padded length: at least 4 KiB, and above that the next length
  whose low bits are zero, as many as keep it within a ninth of the content ("Padmé"). The
  entries hold names in plain, and compress the better the more alike the names are; without
  the padding a file's length on the Drive gave that away. Anything but zeros after the
  content is refused. Format 1 (the compressed content as it is, written before the padding)
  is still read. A file with a higher format number may be one a newer DA Drive wrote: it
  is said as "update DA Drive here if another computer runs a newer one; if none does, it
  was changed". The number is read before anything vouches for it, so a server can raise it
  on a genuine file: such a file checks out once the number is put back, which a truly newer
  file does not, and is then said as altered. A file under the name of a computer whose
  files were read before that is not of this code's group at all (its first bytes changed,
  or cut short) is said as altered too, not passed over as another code's. A file already
  reported as altered stays reported until that file reads right again.
  A file of changes read while the file of all entries it follows is not in (it did not come)
  is not marked as read, and is read again at the next reading.
- **Entry** (`RecordEntry`): item, parent and version as 128-bit truncated SHA-256 of their
  Drive IDs (only equality is asked of them); name; folder or file; removed; SHA-256 of the
  content (when known); change count; time recorded (informational only).
- **Per computer**, in the `DADrive-Records` folder at the top of "My files" (`DA Drive records` before 1.3.0-beta.1:
  found under either name, and renamed in place, by its ID, by the first computer of 1.3 that takes its records up):
  `<guid>.base` (all its entries) and `<guid>.recent` (its changes since that base). A new base
  is written when the changes since outgrow a quarter of it (at least 2,000); removals older
  than 90 days are dropped then (see "Removals" below). Every file takes the next sequence
  number, reserved and saved locally before upload, so no number is ever reused; if the save
  fails, nothing is uploaded.
- **Reading**: a base is taken only if its sequence is higher than the last base read from
  that computer; a recent only if higher than the last recent and on top of the base read. A
  file whose name and header disagree, or that does not decrypt, is never used, and the app
  says a record file was changed by something other than DA Drive. A rightly locked file with a
  lower sequence than one already read of its kind is an older file put back: not used, and
  said too. Both are kept per file name and stay said until that file reads right again;
  another file reading right says nothing about it. (The same file read again, and a recent
  on top of a base not read, are neither: a computer is between writing its two files.)

## The decision

For an item, the candidates are this computer's own entry, each other computer's latest
entry, and, only if none of those exists, the **starting point**: the item as found when this
computer started checking its sync folder. Of the candidates, those with the highest change
count are current. A change records one more than the highest count its computer knew of, so
the order of changes does not depend on any clock; two computers changing an item at once give
two current entries, and either state passes.

An item as the Drive shows it (parent, name, kind, version; or gone) passes if a current entry
says exactly that, or if the user accepted exactly that here. An item no DA Drive knows of
passes only as gone. A download of a version must hash to the SHA-256 a current entry recorded
for it; a version no current entry names is not downloaded.

### Removals

A removal's entry cannot be kept for ever, and dropping it must not bring an older state back:

- Once any DA Drive has recorded an item, the starting point no longer speaks for it, on any
  computer that reads that record. When the removal is later dropped, the item is one no DA
  Drive knows of, not one "as found".
- A computer that reads a removal newer than its own entry for the item makes that removal its
  own entry (it goes out in its next recent file). So every computer that catches up stops
  saying "it is there".
- A computer drops its removal entry only when it is 90 days old **and** no other computer's
  records, as last read, still show the item as present from before the removal. A computer
  that has not caught up, or is no longer used (its files stay on the Drive), keeps the removal
  alive on the others.
- Removing a folder records the folder's removal only. When a computer drops a folder's
  removal, it drops its own entries for what was inside the folder too (by the parents
  recorded); an item moved out before the removal is elsewhere, and stays.

## Where it sits

- **Writing** (`RecordingFileSystemClient`): on every Drive client DA Drive changes the Drive
  with (each engine's, and the Drive page's), below the engine's own layers. Each change is
  recorded once the Drive has taken it; an upload's SHA-256 is taken from the stream the SDK
  reads (which seeks back to check each block; each byte is hashed once, in order, and a gap
  gives no hash).
- **Reading** (`RecordsGate`), per sync engine, above the change journal:
  - a listing's child that does not pass is replaced by a *held* placeholder (patch 0007's
    mechanism: the engine keeps the item as it was, and never adds a new one). A child is
    judged as being in the folder that was listed, which is where the engine puts it, never by
    the parent the Drive names for it;
  - one item read again on its own (`GetInfoAsync`, which the engine uses for an item it is
    unsure of, and takes the name and version from) is judged where the engine has it; an
    answer that does not pass is held and the engine is told `IntegrityFailure`, which leaves
    the item as it was;
  - an answer that an item does not exist (`ObjectNotFound`, which the engine takes as the
    item removed with all inside it), to a listing or a single read, is held the same way
    unless a DA Drive recorded the removal;
  - after a complete listing, an item recorded as in that folder but not listed is added as a
    held placeholder, so a removal or move no DA Drive recorded is not taken as one;
  - a change-feed entry for an item inside the sync folder (by the records) that does not pass
    is dropped; the feed's position still moves on;
  - a download is hashed as the engine writes it; one that differs fails at its end, before the
    engine names the file (the engine treats `IntegrityFailure` as "try again later").
- **Releasing**: a held change that is later recorded (another computer's records arrive) or
  accepted is put into the change feed again as the item is now (`ReleaseAsync`, the same way
  held items are rechecked), and the engine takes it up through every check. It stays on a
  saved list until the gate has seen the item pass (or held it again), and is passed on again
  every five minutes and at start until then. It is given up only after it was put before
  the engine twelve times (or the Drive answered for it twelve times with something that could
  not be used) and an hour has passed since the first: a go in which the Drive could not be
  asked about the item is not counted, so an hour offline, a fetch that fails, or a stop
  before the next poll does not lose it. An item the Drive says is not there any more is
  taken off the list, and is not passed on as removed: whether it was removed is for the
  change feed to say, where that removal is held like any other. One go at passing on has two
  minutes and asks the Drive about each item in turn, those asked about longest ago first; a
  list too long for that is passed on over several goes, the next following at once only when
  a go's time ran out after the Drive had answered for something (never because an item is
  still waiting: an item that could not be fetched, beside one not yet taken up, started go
  after go without a pause). Only one go runs at a time, however many were asked for. A go is
  the service's own: an Accept waits up to five seconds for it and answers, and the go goes on
  when the app stops waiting. A change made on this computer's own Drive
  page that the change feed told of before it was recorded (and that was held for that
  moment) is put on the same list when it is recorded.
- **A newly held change** has the other computers' records read again some seconds later (twice
  the write delay and the read delay: time for the computer that made it to have written its
  record), whether or not the change feed shows a record file written: a computer that began
  watching the feed just after that write would otherwise wait for the five-minute reading.
- **An answer that was not heard**: a change is recorded when the Drive's answer to it is back,
  so one stopped in between (Stop on an upload, a pause, a connection lost) was on the Drive and
  in no record. An upload's last request names its file and version, so the Drive is asked for
  that file's version afterwards, and exactly the one sent is recorded, unless anything of the
  file was recorded since (`LateAnswers`). What a folder made, a move or a removal did has no such
  name: its answer is waited for two seconds past the stop, and a folder upload that is resumed
  notes the folder it finds in that place as its own, unless the records know it already: that
  one is another, back from the trash perhaps, and is held as any other. Quitting and signing out hold back
  the last requests not yet sent and wait up to two seconds for those that were
  (`CommitGate.QuietAsync`), for the Drive page's uploads as for the engines'.
- **A held change in a folder that has left** the sync folders is kept but not listed, and does
  not count (`LeftSince`). Only the records say so: the folder, or one above it, recorded as removed
  or as being in a folder that is in no sync folder. It counts again once the records have the
  folder back. When the record of the removal is dropped after its 90 days, so is the held change
  (by the age of the removal, not of the change; a move's record stays, and so does what is held).
  Where two computers recorded the folder in different places at once, it counts.
- **Accepting** names the change by a token of the state shown (place, name, version, kind).
  A held item whose state changes is a new change with a new token and a new waiting time; an
  answer for the old one is refused.
- **The records folder** is never shown to an engine, by ID when records are on and by its
  name at the top of the Drive otherwise (a sync folder may be the Drive's top). If the folder
  is gone, the next failed write looks for it by name, makes it again if need be, and writes a
  base to it; a computer whose own base is missing from the folder writes one again.
- **Starting point**: read by walking each sync folder on the Drive when records are turned
  on, joined, or a sync folder is added; until it has been read, that folder's engine is not
  held to the records (what it does is still recorded). Which folders were read is kept. A
  walk that fails is tried again after 30 seconds, then later each time up to 15 minutes, and
  the app says the folder is not checked yet.

## Known limits

- Changes made on the web or a phone are held until accepted on one computer.
- Withholding cannot be detected: a computer that never receives newer records or changes
  keeps the older, consistent state.
- What is on the Drive at the starting point is trusted as found, including for a computer that
  joins later with empty folders. A server that keeps the starting walk from finishing keeps a
  folder unchecked for as long; the app says so throughout.
- An item a computer knows only from its starting point, removed by another computer while
  this one was away for more than 90 days, shows up on its return as a held removal.
- A computer with the code can vouch for anything; changing the code means turning records off
  everywhere, forgetting the code on each computer, and starting again with a new one.
- A crash between a change and the next local save of the records (5 seconds or more) loses
  that change's entry: every computer then holds it, this one included, and the user accepts it.
  A *held* change is not exposed to that window: the batch of the change feed it came in is
  told to be dealt with (which moves the feed's position past it) only once the hold has been
  saved, and a save that fails leaves the batch to come again.
- Killed (or without power) as an upload's last request is answered, or with an answer that takes
  longer than two seconds as it quits, DA Drive does not record that upload: it is held, and the
  user accepts it. So is one whose answer was lost with the connection, if DA Drive ends before
  that is back: what to ask the Drive is kept in memory only. So is a folder made, a move or a removal whose answer came more than two
  seconds after a stop.
- The warning for a record file that did not check out stays until that file reads right
  again; for a computer no longer used, that means until records are turned off and on.
- The held placeholders and dropped feed entries rely on the engine behaviour patch 0007 added;
  an upstream change there must be checked against this.

## Tests

`ChangeRecordsTests` (the code, the file format and its tampering, the decision, sequences,
older files put back, removals dropped and kept, held changes, accepting by token, changes
waiting to be passed on, the files a computer writes, what is kept locally, the first state
format), `RecordsGateTests` (a child listed under another folder than it names, an item read
on its own, "does not exist" answers, the records folder kept from engines) and
`ChangeRecordsSyncTests` (two computers on one stand-in account: each other's changes taken
unasked; a file planted with the user's own key held on both until accepted on one, then taken
by the other; a server-made new version and a removal held with the copy kept, and accepted; a
wrong code refused; a record file altered on the Drive refused, reported, and vouching for
nothing; a file shown in another folder held where it was; a folder answered as not existing
kept with all in it; an altered file still reported after a good one, and an older one put
back reported; the records folder removed and made again; a starting walk that fails tried
again).
