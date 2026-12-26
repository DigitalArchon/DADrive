# DA Drive technical information

This document is about how DA Drive protects your files and where that protection stops: what it
is built to withstand, what it checks, what can still go wrong, the faults it fixes in Proton's own
code, and how to check the app itself. For how to use DA Drive, see the [manual](MANUAL.md).

DA Drive is a third-party application, not made, endorsed or supported by Proton AG.
"Proton" and "Proton Drive" are trademarks of Proton AG.

Contents:

1. [Why DA Drive exists](#why-da-drive-exists)
2. [The threat model](#the-threat-model)
3. [What end-to-end encryption does not cover](#what-end-to-end-encryption-does-not-cover)
4. [What Proton's design already does](#what-protons-design-already-does)
5. [What DA Drive checks](#what-da-drive-checks)
6. [Change records](#change-records)
7. [Encrypted folders](#encrypted-folders)
8. [How far it goes](#how-far-it-goes)
9. [Keeping your files: where it can fail](#keeping-your-files-where-it-can-fail)
10. [Ransomware and other harmful programs](#ransomware-and-other-harmful-programs)
11. [Silent corruption](#silent-corruption)
12. [Time and clocks](#time-and-clocks)
13. [What no client can fix](#what-no-client-can-fix)
14. [Privacy](#privacy)
15. [Checking the app itself](#checking-the-app-itself)
16. [Further reading](#further-reading)

## Why DA Drive exists

DA Drive has two aims, and each needs the other.

**Proton Drive on Linux.** DA Drive syncs folders on your computer with your Proton Drive in both
directions, as real files on disk or with files on demand, and lets you browse the whole Drive
without syncing all of it.

**A client that does not have to trust the server.** Proton Drive is end-to-end encrypted: files,
names and keys are encrypted and signed on your computer, and Proton's servers store only what they
cannot read. That promise is only as good as the app that checks it, because the app is what decides
whether to believe what the server sends. DA Drive assumes that the server could be compromised, and
it makes up for that on its own side. It checks everything the server sends and refuses what fails,
so that a server cannot change your files or slip files of its own onto your computer unnoticed. For
files that must stay closed even to a server that has your password, it adds a second layer of
encryption with a key Proton never has. The aim is a client that can be trusted with very private
files, much as people use Cryptomator to encrypt files on their own computer before they reach a
cloud service they would rather not have to trust.

A sync app hands the server your files every day without being asked, so it is exactly where the
server's honesty matters most. That is why the two aims belong together.

**A principle, not a suspicion.** Digital Archon believes that all secure software should assume by
default that its server can be compromised, and be built with security measures that limit the harm.
Otherwise everything from password managers to file sync tools has a gaping potential for
supply-chain attacks built into its design. The server, and the apps its provider hands out, stand
between every user and their data. Any service can be broken into, an insider can turn, a company
can be forced by law to act against its users, and its apps can be changed; whoever does any of that
reaches every user at once. Software that trusts its server passes all of that on to its users. DA
Drive is built to that standard because all such software should be, not because of anything about
Proton. Nothing here suggests that Proton is compromised or reads its users' files, and Proton
Drive's design is sound (see [What Proton's design already
does](#what-protons-design-already-does)). If the server is never compromised, the cost is a few
extra checks, and old items that fail them held until you accept them.

**How far that goes depends on the folder.** In every sync folder, a server without your password
cannot change files, swap keys or plant items unnoticed. With [change records](#change-records) on,
a change in a sync folder that none of your DA Drives made is held even if the server has your
password. But whoever has your password can read an ordinary sync folder: it is end-to-end
encrypted, with keys your password unlocks. Only an [encrypted folder](#encrypted-folders) keeps
names and content closed to a server that has your password, and this is the part that compares
with Cryptomator. Even then, Proton still sees how many files there are, their sizes, how they nest
and when they change. For very private files, use an encrypted folder.

## The threat model

DA Drive looks at each of these in turn. The sections after this one say how, and what is left.

| Who | What they can do | What DA Drive does about it | What is left |
|---|---|---|---|
| Someone who gets hold of what Proton stores: a break-in, a leaked backup, an insider reading the disks, a demand for the data Proton holds | Read whatever is stored | Nothing more is needed: Proton's end-to-end encryption already keeps your files and names from them | What the server sees of every Drive (sizes, counts, times, how folders nest) |
| A hostile server, without your password | Answer every request as it likes: hand out keys of its own, plant files and folders, rearrange a file's blocks, change sizes and times, put old versions back, stop answering | Trusts only your own keys, refuses what does not verify, holds what fails instead of syncing it, checks every download whole, and talks only to Proton's domain with Proton's keys pinned ([What DA Drive checks](#what-da-drive-checks)) | Swapped names, and rollbacks to before DA Drive first saw an item, cannot always be told from real changes; it can withhold or delete what it stores |
| A hostile server that has your password, taken at a sign-in page it serves or through any Proton app | Sign anything as you, and read your ordinary sync folders | [Change records](#change-records) hold a change in a sync folder that none of your DA Drives made; [encrypted folders](#encrypted-folders) keep names and content closed; local guards hold many removals at once, keep what sync removes in the Trash and never make a downloaded file executable | It can read everything on your Drive outside encrypted folders; change records cover sync folders only, not the Drive page |
| The people you share with, and their keys | A key for someone's address is the server's word the first time; whether someone is an editor is the server's word | Keeps each person's keys as first seen and asks before taking new ones; an editor's work is taken only once their invitation and acceptance check out ([Other people's keys, and editors](#other-peoples-keys-and-editors)) | No key transparency yet: the first key is not checked |
| A harmful program running as you, such as ransomware | Change and delete files, and ask DA Drive's service to do anything the window can | Holds many changes at once, keeps what is replaced or removed, deletes nothing for good until it has been in the Drive's trash for three days, and always puts an encrypted folder's header back ([Ransomware](#ransomware-and-other-harmful-programs)) | It can go round DA Drive: take the session from the keyring and use Proton directly. Only a backup the computer cannot change protects against that |
| Your own disk | Rot a file without changing its size or time | Keeps a checksum of every synced file and reads them again slowly ([Silent corruption](#silent-corruption)) | Damage from before a file was first recorded |
| DA Drive itself | Anything: you are trusting this app | Open source, built reproducibly, with its changes to Proton's code kept as separate, explained patches ([Checking the app itself](#checking-the-app-itself)) | You, or someone you trust, have to check it |

## What end-to-end encryption does not cover

End-to-end encryption keeps your files from anyone who gets hold of what Proton stores: an
attacker who breaks in, a leaked backup, an insider reading the disks, a demand for the data
Proton holds. **It does not keep them from Proton, if Proton (or whoever controls its servers
and its apps) sets out to read them.** Proton writes and serves the apps you use: the web
pages where you type your password, the phone and desktop apps, the code that unlocks your
keys. A version of any of them that passed your password or keys on would unlock everything
you have stored, old files included. Changing your password afterwards would not undo it: a
new password locks the same keys again, and the server keeps the copy locked with the old one.

This is true of any service whose provider also supplies the app, not of Proton alone, and it
is not a claim that Proton does it. But it is a limit of the design, and no client can remove
it. You sign in to DA Drive on Proton's own page in your browser, like any other sign-in to
Proton on the web: your password passes through Proton's code there too, and with Proton's usual
single password it also unlocks your encryption keys. DA Drive cannot avoid that: Proton's
servers refuse a sign-in typed into an unofficial app's own window.

So for an ordinary sync folder, DA Drive's first aim is not to keep your files from Proton,
which in the end it cannot, but to keep Proton from changing them or slipping files onto your
computer unnoticed, which a client can enforce on its own side. For the files that must stay
closed to Proton as well, it has [encrypted folders](#encrypted-folders), whose key never depends
on your password.

## What Proton's design already does

Proton Drive's design is sound. Every file has its own key; every block is encrypted with
authenticated encryption; keys, names, the list of a file's blocks and its details (size, time,
checksum) are signed by whoever made them. The connection to Proton is TLS with Proton's
certificate keys pinned. If Proton's servers behave as they should, none of what follows
matters.

### Where Proton's own clients fall short

DA Drive is built on Proton's own code: the sync engine of Proton's Windows app and Proton's
Drive SDK. Read with a hostile server in mind, the checks are mostly there, but their results are
not acted on: signature failures on keys, names and content keys are logged and the item used
anyway; the keys used to check signatures come from the server; and the Windows client caught
and ignored a failed check of a file's list of blocks. So a compromised server could swap the
key of a folder or file for one it holds, and everything later put in it would be encrypted to
the server; and it could plant files and folders that the client syncs as yours. Proton's web
app marks failed items and asks before downloading one, but still offers it.

This is a gap in enforcement, not in the design, and partly a trade-off: refusing locks people
out of old items signed with keys they have since replaced, and Proton's early Drive did not sign
everything. DA Drive takes the strict side, and lets you accept such items one by one. It also
sends Proton no counts of failed checks, which would tell a tampering server it had been noticed.
The [hostile-server plan](docs/hostile-server-plan.md) has the details.

## What DA Drive checks

**Only your own keys are your keys, and only ones that prove themselves.** An address key counts
only if it unlocks: through a token your user key decrypts and signed, or, for an old account's
key made without one, with your key password. A key the server lists for your address that does
not unlock is ignored. What claims to be signed by you is checked against these keys only. Other
people's keys are used for what they share with you, and in your own Drive for people proven
editors of something you share; each is kept as first seen (see
[Other people's keys, and editors](#other-peoples-keys-and-editors)).

**A signature that fails is a refusal.** When DA Drive reads an item, the share it belongs to,
the item's key, its name, a folder's hash key, a file's content key and its signed details must
all verify, on both of the paths Proton's code reads items by (the sync engine's and the SDK's),
so a server cannot show the checks one thing and the upload another. An item that is anonymous
in some parts and signed in others is refused too.

<a id="held-items"></a>**Items that fail are held.** A plain refusal would cost data: the sync
engine takes an item missing from a listing as deleted, and one item it cannot read stops its
folder and the whole change feed. DA Drive changes Proton's engine so that such an item is
**held**: it stays exactly as it was, is not synced either way, is never taken as deleted, and
holds up nothing else. Held items are read again every hour: one held for a cause that has passed
(a key made on another device since, a clock that was wrong) then syncs as usual. Held items are
listed without their names: a name that does not check out cannot be trusted, and showing it would
let a server put words in front of you. For the same reason DA Drive never shows a message the
server sends; it shows at most Proton's numeric error code.

**Using a held item anyway** is yours to choose, for an item held only because signatures on it do
not check out (an old upload, signed with a key you no longer have or made before Proton signed
everything). It is taken exactly as it is then: DA Drive keeps a fingerprint of each part that
failed, and if the server later changes any of them, the item is held again. What you put into
such an item afterwards is encrypted with its keys, so if the server made them, the server can read
it. An item that cannot be decrypted at all cannot be used.

**Downloads are checked whole.** A file whose list of blocks is unsigned, signed by a key that is
not trusted, or does not match the blocks that arrived is refused, and nothing of it is kept. So
is one that is not as its signed details say: each block as long as its uploader made it, and the
whole file as long and with the same SHA-1. A version with no signed list of its blocks' lengths (a
very old upload, or a server that leaves its signed details out) must be laid out as Proton's apps
write it (each block but the last 4 MiB, at most a thumbnail and a preview, and none on a file with
no content), or it is refused: otherwise a server could pass a thumbnail off as part of the file.
The whole file is compared with the SHA-1 its uploader signed wherever there is one, whatever the
server says of having checked it. This holds for sync, the Drive page, earlier versions, photos and
files shared with you. A video played from the Drive, or opened from a folder with files on demand,
has its signed list of blocks, and each block, checked before any of its bytes are handed over, and
the whole-file SHA-1 only when it is played through from the start: after a seek, parts of the file
were never fetched.

**What the server says of a file is not taken on its word.** Sizes, times and checksums are taken
only from what was signed. The file type the server sets never renames a file with content, and its
"checksum verified" flag is not relied on. A Proton Doc or Sheet is told apart by what the Drive
says the item is, never by a file's name or content, and nothing written into its placeholder file
is ever uploaded onto the document.

**The network is fixed.** Every request goes over HTTPS to `proton.me` or a subdomain of it,
whatever address the server hands out for file blocks; anything else is refused before it is
sent. Certificates must pass the ordinary checks *and* carry one of Proton's pinned keys. They are
checked against the chain the server sends and this computer's trusted roots only: a certificate
missing from the chain is not fetched from the address the certificate names (usually over plain
HTTP, from a host of the certificate's choosing), and revocation is not looked up online. Proton's
hosts send their whole chain.

**Every protection has an attack test.** DA Drive's tests include a stand-in Drive server that
misbehaves: it swaps keys, plants items, rearranges file blocks, adds keys to your address,
strips signatures. Each attack DA Drive fixes in [How far it goes](#how-far-it-goes) is a test
that fails without DA Drive's change and passes with it.

### Other people's keys, and editors

**Others' keys.** The keys of someone else's Proton address are taken from Proton when DA Drive
first meets the address (an invitation from them, or one you send), and kept. DA Drive cannot check
that a key is theirs the first time: Proton's apps check it against Proton's key transparency,
which DA Drive does not have yet. Keys Proton lists for that address later are not trusted, and
nothing more is shared with it, until you choose **Trust the new keys**, after checking with the
person, another way than Proton, that they changed their keys. An item in your own Drive is taken
as yours only when your own keys signed it.

**Editors.** What an editor makes in what you share is signed with their key, not yours. DA Drive
takes it as theirs once it has checked that they are an editor of something you share: your key
signed what invited them, to a key DA Drive keeps for their address, and that key signed their
acceptance. Only that key counts: another key listed for the address proves nothing, as the server
chooses what it lists the first time an address is met. From then on, what that key signs is taken
as theirs anywhere in your Drive, not only in that share (a file they made still reads after you
move it out of the share). Anything else signed in someone else's name in your Drive is held.

Whether someone is an editor or a viewer is Proton's word, though: nothing signed says which. **Ask
me about editors DA Drive did not make** (Settings) narrows that: someone's key then counts only
once you have made them an editor of one of your shares in DA Drive, or said so when asked on the
Drive page. Once it counts, it stays trusted, also after **Make viewer** or **Remove**, and also for
what it signs later: Proton does not change a share's keys when someone is removed, so what they
could read stays readable to them.

**In what others share with you,** everything is checked against the owner's keys as DA Drive keeps
them, and an invitation whose signature is not that of the address it says it is from says so. As
an editor there, DA Drive writes only where it can trace each folder key above to you, the sharer,
or someone you have exchanged an invitation with: a folder someone else made in the share opens,
but is not written into.

### Links

**A link you make.** What opens the item is the part of the link after `#`, which Proton never
sees in plain: it is kept on your Drive encrypted to your own key, so that the link can be shown
again, and Proton is given only what lets it check that a visitor knows it. A link whose details
on the Drive do not fit together is not shown, as its address could give your own password away.
DA Drive uses an item's existing share only if it is the item's own and you signed it. Items in an
encrypted folder cannot be shared.

**A link someone gave you** is opened as Proton's web page opens it for a visitor, with a session
of its own, never your account's; the part after `#` is never sent. Proton must prove it knows the
link, and every file is checked against the list of blocks its version gives and, where there is
one, the SHA-1 in its encrypted details, whose signature a visitor cannot check. Who made what a
link gives cannot be known: treat it as any download from the internet.

### Documents and pictures

**Proton Docs exported as Markdown.** DA Drive checks that the document's key is signed by the
item's key (or, as older Proton apps signed it, by one of your address keys) and that each change
is signed by its author with a key DA Drive trusts; a change by someone it has no trusted key for
is named when the export ends. The document is read in a separate, limited process, so one made to
be enormous stops that process, not DA Drive. A picture on the web is written as a link, not as a
picture, so a Markdown reader does not fetch it from a server anyone who can edit the document
chose.

**Thumbnails and previews** are shown only once DA Drive has checked them against the uploader's
signature. For uploads, thumbnails are made with the desktop's thumbnailers, always run inside
bubblewrap (`bwrap`), as a picture or video made to attack a decoder would otherwise run as you;
without bubblewrap, uploads have no thumbnail. Files in an encrypted folder get no thumbnails at
all, so nothing of a picture leaves its encryption.

## Change records

Every check above rests on one thing the server must not have: your password, which unlocks your
keys. A server that captures it (at a sign-in on the web, or in any Proton app whose code it
serves) can sign anything as you, and every signature check passes. Change records add a second
key the server never sees. The [manual](MANUAL.md#change-records) says how to turn them on.

**What they are.** Each of your computers running DA Drive records the changes it makes on your
Drive: an item made, a new version of a file (with the SHA-256 of what it uploaded), a rename or
move, a removal. The records are locked with your DA Drive code, which only your computers know,
and kept on your Drive, where your other computers read them. A change in a sync folder that none
of your DA Drives recorded (made on the web, on your phone, or by the server itself) is **held**:
the copy here stays as it was, and the change is listed on the Account page. A file a DA Drive
recorded must also download with the content recorded for that version. Proton's apps ignore the
records. The [design](docs/change-records.md) has the format and the threat model.

**The code.** A code made by DA Drive is 32 letters and digits (160 random bits). A passphrase
chosen instead must be at least 16 characters, and at least 70 bits by the strength estimate (160
recommended): whoever holds what it locks on your Drive (encrypted folders' headers, change
records) can try guesses against it, each costing one Argon2id stretch. The code is
kept in the vault and never sent anywhere.

**Joining never starts afresh.** If the records on the Drive do not open with a computer's code,
or there are none, joining says so and changes nothing, so a server that hid the records cannot get
a computer to start over. A held change is shown only after two minutes, as another of your
computers may not have written its records yet, and an answer counts only for the change as listed.
The name shown is the Drive's, which a server with your password can choose. A held change is left
out of the list only while your DA Drives' own records say its folder is in the trash or outside the
sync folders; nothing the server says of a place hides a change to an item that is here.

**An upload stopped as it ends.** An upload's last request makes the version. If DA Drive stops
waiting for the answer (**Stop**, a pause), Proton may have taken it all the same. DA Drive then asks
which version that file has: four times within a minute and a half, and while Proton does not answer
at longer gaps up to 15 minutes, for a day at most. Only if it is exactly the version DA Drive had
sent is it recorded, with the SHA-256 of what was read here, so nothing the server puts in its place
is vouched for. A folder found where DA Drive had asked for one is recorded only if no DA Drive knew
of it before. Before quitting or signing out, DA Drive sends no more last requests and waits up to
two seconds for the answers still out, and as long again for a sync folder's own. The question is not
kept past the end of DA Drive: if it is killed at that moment, or quits or is signed out before
Proton has answered (no connection, say), the file is held for your answer.

**How they are kept.** In `DADrive-Records` at the top of your Drive, two files per computer,
compressed and locked with AES-256-GCM under a key derived from the code. A record file altered,
put under another computer's name, or replaced by an older one is not used, and the Account page
says so. The server sees how many of your computers keep records (each has its own pair of files),
when each pair changes, and their length, which is padded.

**What they cannot do.** Changes from your phone or the web need accepting, every one, on one
computer. A server can withhold records, so a computer may not learn of newer changes, though
nothing false gets through. A computer that is itself compromised holds the code and can vouch
for anything. What is on the Drive when you turn records on, join, or add a sync folder is
trusted as found. A removal is remembered for 90 days. They add no privacy, and cover sync
folders only, not the Drive page.

## Encrypted folders

Proton encrypts your files with keys it gives your account, and whoever has your password (or
serves the page you type it into) has those keys. An encrypted folder adds a second layer with a
key Proton never has: every name and every file's content in it is encrypted on your computer with
the folder's own key before Proton's encryption. On your computers running DA Drive it is an
ordinary sync folder with plain files. On Proton's side, and in Proton's own apps, there are only
names like `kA3x0…` and files nobody can open. The [manual](MANUAL.md#encrypted-folders) says how
to make and use one.

| Proton, or whoever controls its servers | A plain sync folder | An encrypted folder |
|---|---|---|
| Reads content and names | Only with your password | **Never** |
| Learns file types | Yes | No |
| Sees how many items there are, how they nest, when they change | Yes | **Yes, still** |
| Sees each file's size and each name's length | Yes | **Yes, to the byte** |
| Sees which items in the folder share a name | Only with your password | Yes |
| Sees the folder's own name | Yes | Yes |
| Adds a file or a name of its own making | Held, unless it has your password | **Cannot, unless you let it in** |
| Swaps two files, puts an old version back, copies or moves one within the folder, removes one | Caught by [change records](#change-records) | Caught by change records only |

Sizes, name lengths and the shape of the tree can together give away a well-known set of files
without a name or a byte being read. Modification times are not hidden. A passphrase you chose in
place of a code made by DA Drive can be guessed at: whoever holds the header on the Drive can try
guesses against it, each costing one Argon2id stretch. That is why a chosen passphrase must be long
and strong. Files on your own computer stay plain: that is what full-disk encryption is for.

**The key and its header.** Each encrypted folder has a random key of its own, kept on your Drive
in a small file in the folder, `.dadrive-encrypted` (the **header**), locked with your DA Drive
code. Opening a folder takes the code and the header. Your code opens all your headers, so a server
could put one folder's header into another: that is what each folder's four check letters are for.
If the header keeps being *changed* after DA Drive puts it back, DA Drive stops writing over it and
says so, rather than going on for ever.

**Why the rules are as they are.**

- An encrypted folder whose header is missing, or that the code does not open, is not added at
  all, and never as a plain folder: a server that hid the header would otherwise get every new file
  unencrypted. For the same reason the Drive page asks before putting anything into a folder at the
  top of your Drive that shows no header and that this computer does not know: a server with your
  account's keys could hide a header.
- A plain sync folder knows an encrypted folder inside it by its header, or, on a computer that has
  its key, its items by their encrypted names; a server that hides the header from a computer
  without the key could have it synced as a plain folder there.
- A folder is not converted in place, and the code is not changed, as either would leave the plain
  or old material in Proton's version history.
- A second computer adds an encrypted folder only into an empty local folder (unless the encrypted
  folder holds nothing yet): every upload is encrypted with a fresh key, so a file here cannot be
  told to be the Drive's without downloading it.
- Anything in the folder that a DA Drive with the folder's key did not make (uploaded or renamed on
  the web or a phone, or put there by the server) is never synced. An item under the name of one of
  your files but holding something DA Drive did not put there is never synced either.

**If your code gets out.** The code by itself opens nothing; with access to your Drive (Proton, or
anyone in your Proton account) it opens every encrypted folder made under it. There is no button to
change the code, as the old header stays in Proton's version history; the manual says how to put
the files up again under a new code. Whatever was on Proton's servers under the old code may have
been copied before; the steps protect everything from then on.

**How it is encrypted.** Standard constructions only, so that other software can read it: content
with Tink's streaming AES-256-GCM (1 MiB segments, a fresh key for every version of every file),
names with AES-SIV, keys derived with HKDF-SHA-256, and Argon2id for a chosen passphrase. `dadrive
decrypt` opens a download of an encrypted folder without DA Drive's sync, sign-in or network;
[`tools/dadrive-decrypt.py`](tools/dadrive-decrypt.py) does the same in Python, and
[the format](docs/encrypted-folders-format.md) is written down in full. Opening a file proves its
content was encrypted with the folder's key; it cannot prove that each content is the one under its
name, that a file is its newest version, or that nothing is missing, and the tool says so.

## How far it goes

The yardstick is the study *End-to-End Encrypted Cloud Storage in the Wild: A Broken Ecosystem*
(Jonas Hofmann and Kien Tuong Truong, ETH Zurich, ACM CCS 2024,
<https://brokencloudstorage.info/paper.pdf>). Its Table 2 scores five providers against 13 kinds
of attack by a malicious server; the best of them fails four. Columns 12 and 13 are about what the
server stores, which no client can change; DA Drive aims to pass the other 11.

| # | Attack | Proton's Windows client | DA Drive |
|---|---|---|---|
| 1 | Key material the server can swap | Fails | **Fixed**: a swapped share, folder or file key, or content key, is refused, and the item is held |
| 2 | Public keys the server can swap | Fails | **Fixed** for your own keys. Partly for the people you share with: the key Proton gives for an address is the server's word the first time (no key transparency yet); later changes are not taken without your say (see [Others' keys](#other-peoples-keys-and-editors)) |
| 3 | Downgrade to weaker encryption | Passes | Passes |
| 4 | Leaks through shared links | Not applicable | Not scored: a link is made as Proton's apps make it; the part after `#` reaches Proton only encrypted to your own key |
| 5 | Encryption without integrity | Passes | Passes |
| 6 | Blocks of a file reordered, dropped or swapped | Fails | **Fixed** |
| 7 | Files and names swapped, or rolled back to older versions | Partly | Partly: items cannot be moved between folders, and a name, or a version with signed details, older than one DA Drive has seen for the item is held (an hour's allowance for clocks). Swapping two names for newer ones, or a rollback before DA Drive first saw an item, cannot be told from a real change; a local version replaced still goes to the Trash, and many at once are held |
| 8 | Metadata the server can change | Partly fails | **Fixed**: a changed author is refused; sizes, times and checksums are taken only from what was signed; the file type the server sets never renames a file with content, and its "checksum verified" flag is not relied on |
| 9 | Files planted by the server | Fails | **Fixed**: held, not synced |
| 10 | Folders planted by the server | Fails | **Fixed**: held, and nothing is uploaded into a planted folder |
| 11 | Plaintext leaks | Passes | Passes |
| 12 | Metadata visible to the server | Fails | Cannot be fixed by a client |
| 13 | Folder structure visible to the server | Fails | Cannot be fixed by a client |

"Proton's Windows client" means the sync client DA Drive is built on, at Proton's version 3.1.0,
scored by DA Drive's own reading of its code; the study did not look at Proton. The table assumes
the server does not have your password. A server that has it can sign as you, and every row
that rests on your signatures (1, 2 and 6 to 10) then falls back to what DA Drive enforces on its
own side; with [change records](#change-records) on, a change in a sync folder that none of your
DA Drives made is held all the same.

## Keeping your files: where it can fail

The [manual](MANUAL.md#keeping-your-files-safe) lists the rules DA Drive keeps so as not to lose
your files: what sync removes or replaces goes to a Trash, many removals at once wait for your
answer, a missing folder is never taken as deleted, and conflicts keep both versions. These are the
cases where those rules reach their limits.

- **What is held for your answer is kept on disk,** so a restart, a crash or a change of settings
  lets none of it through; only your answer does. A held removal is dropped only once sync has run
  for a day without asking for it again (you put the files back). If that record cannot be read, or
  DA Drive stopped with a change to it not yet saved (a full disk, then a crash), every removal is
  held until you answer, as what was held cannot be known, even one you let through just before.
  So is every removal while that record cannot be written when DA Drive starts. **Keep them** then
  stands for what you were shown. One case is not caught: a disk that turns read-only while DA
  Drive runs keeps the mark that the record is whole, so a change held then can be lost at a
  restart after the disk is writable again.
- **The record of what is held is not encrypted** (`~/.local/share/dadrive/safety.json`), as it
  must work without the keyring: it names the folders and files concerned.
- **If the desktop Trash cannot be used,** the file stays as it is and the folder's card says so:
  a failed move to the Trash never falls back to deleting for good. (Proton's engine did fall back
  to deleting; see [Faults in Proton's own code](#faults-in-protons-code).)
- **The limit on removals counts each sync folder and each direction on its own.** A server
  replaying old versions of everything, or a program here scrambling your files, is held once it
  passes the limit, but what stays under it goes through: by default 100 files within ten minutes,
  or 1,000 within a day.
- **A sync folder is known by its own ID and the file system it is on,** so another disk mounted
  in its place, the same disk reformatted, or an empty folder made at its path, is not taken for
  it. A snapshot restored *into* a folder (with `rsync`, a file manager's copy or snapper
  undochange) cannot be told from your own edits; only one brought back *over* the folder is
  recognised.
- **Sync folders must be on ext4 or btrfs:** DA Drive relies on file IDs and change notifications
  that it has tested on these two.
- **A file that arrives from the Drive is never made executable** here, so a server cannot slip a
  program onto your computer that runs when opened. A new version keeps the file's permissions and
  its access control list, and opens it to no one more: while it is being written, only you can
  read it.

## Ransomware and other harmful programs

Ransomware scrambles your files, or replaces them with scrambled copies, and asks for money to
undo it. A sync folder carries that to your Drive like any other change, and from there to your
other computers. The [manual](MANUAL.md#ransomware-and-other-harmful-programs) says what to do
before and after; this is what stands in its way, and what does not.

**What DA Drive does.**

- **Many files at once are held**, on the computer that is hit as its changes go up, and again on
  each of your other computers as they come down.
- **What does go through is not destroyed.** A file replaced on the Drive keeps its earlier
  versions there, for as long as Proton keeps them; a file removed goes to your Drive's trash. On
  your other computers, what sync replaces or removes goes to the desktop Trash.
- **Nothing is deleted for good through DA Drive until it has been in the Drive's trash for
  three days**, whichever program asks, and a refusal is said on the desktop: if you did not
  ask, a program on this computer did. Anything DA Drive's window could do at once, any program
  running as you could ask of the sync service too, which is why this is not a setting. The time is
  Proton's word of when the item went to the trash, and the days are counted by the earlier of this
  computer's clock and Proton's; while this computer's clock is too far from Proton's, nothing is
  deleted for good.
- **Restoring versions again and again is limited:** where your plan keeps no more versions of a
  file, its versions are restored at most three times an hour while DA Drive runs (the count starts
  afresh when it starts), so that its history cannot be emptied quickly that way through DA Drive.
- **An encrypted folder's header stays on the Drive.** Without it your code opens nothing. DA
  Drive refuses to remove it, puts it back whenever it is gone, and does not delete its last copy
  for good.
- **A folder can be copied as it was at a moment you choose**, onto a disk of yours, from any
  computer signed in to your account, and with the Drive history on, put back in place.

**What it cannot do.**

- **A program running as you can do what you can.** It can read what the keyring keeps for you
  and use your Proton session directly, without DA Drive: empty the Drive's trash at once, or
  delete anything. It can change DA Drive's settings and files, or replace DA Drive. The limits
  above hold for what is asked of DA Drive as you installed it, not against a program that goes
  round it; no sync client can make them. Only a backup that the computer cannot change protects
  against that.
- **A slow attack stays under the limit:** up to 100 files every ten minutes, and 1,000 a day,
  in each sync folder and each direction, go through unasked. Their earlier versions and the trash
  are then what you have.
- **Proton keeps only so many versions, for so long**, by your plan. Damage found later than
  that cannot be undone from the Drive, and a file changed again and again here loses its oldest
  versions the same way.
- **A second computer is not a backup.** It receives the damage, with what was replaced in its
  Trash.
- **A copy of a folder as it was, made without the Drive history,** cannot know what was moved or
  renamed since, or what was deleted for good, and goes by Proton's word of when each file was made
  and changed.

## Silent corruption

Most Linux systems use ext4, which keeps no checksums of file contents. A file can rot on disk
(a bad sector, a failing drive, faulty memory) without its size or time changing, and the sync
engine, which goes by size and time, never notices. The next edit then uploads the damage over
the good version on your Drive. The [manual](MANUAL.md#silent-corruption) says how DA Drive's
check is used; this is how it works.

- **What is recorded.** Whenever a file's whole content passes through DA Drive, up or down, its
  size, time, SHA-256 and SHA-1 are recorded, by file ID, encrypted in DA Drive's vault. Files
  synced before get a record the first time they are checked.
- **What is reported.** A file whose size and time are as recorded, but whose content is not, and
  one the disk cannot read. Until you choose, the file is held: an edit to it is not uploaded over
  the Drive's good copy.
- **It never takes a folder it cannot see properly as one whose files are gone.** A missing sync
  folder is waited for, a file it cannot read is passed over, and records are dropped only after a
  pass that looked at everything.
- **On upload**, each encrypted block is decrypted and compared with what was read from the file
  before it is sent, so a block damaged in memory is not uploaded. In an encrypted folder this
  checks Proton's layer of encryption only, not DA Drive's own: a block damaged as DA Drive
  encrypts it is found when it is downloaded.
- **Restore from Drive keeps other programs out while it writes,** with a write lease on the file:
  a program that opens the file to write stops the restore, and the file stays held. A reader waits
  for up to the system's lease time (45 seconds, unless changed), and after that reads what is there
  so far. A file DA Drive cannot take a lease on (another user's file, or one on a disk without
  leases) is not restored in place.

**Limits.** Damage from before a file was first recorded cannot be told from an edit. A tool that
edits a file and puts its old time back looks like damage. A file changed through a long-lived
memory map (some databases and virtual machine images) can look damaged too. The Drive's copies are
checked each time they are downloaded, not on a schedule.

## Time and clocks

Syncing does not depend on time zones: every time DA Drive keeps or compares is in UTC, as are
the file times of ext4 and btrfs, and signatures are dated by Proton's servers' clock, as
Proton's own apps date them. Moving between zones or a change for daylight saving changes
nothing.

Proton's apps date signatures by Proton's servers' clock, and DA Drive does too, to stay readable
by them, but never lets that time move more than ten minutes from this computer's clock. When they
differ by more, nothing is synced, and nothing is uploaded, made, renamed, moved or deleted for good
from the Drive page (moving items to and from the trash still works); the window says so, and
syncing starts again by itself once the clocks agree. A server can therefore shift signature times
by ten minutes at most, and stop syncing by lying about the time, which it could do anyway.

## What no client can fix

- **What Proton's servers see.** Proton knows how many files you have, their sizes, when they
  change, their file types, and how they are arranged in folders, as well as your IP address and
  when DA Drive is active. An [encrypted folder](#encrypted-folders) hides names, content and file
  types, but not the rest.
- **The sign-in page, wherever you sign in.** Proton's servers send the page your password is typed
  into, for DA Drive and for every Proton web app. A compromised server could take it there and
  work out your keys, and then sign as you. Only an [encrypted folder](#encrypted-folders) stays
  closed to it; [change records](#change-records) catch the changes it makes; and what DA Drive
  enforces on its own side still holds: nothing new from the Drive is made executable, removals and
  replacements over the limit are held, and what sync removes goes to the Trash.
- **Availability.** A server can refuse service, withhold files or delete what it stores. DA
  Drive makes sure that does not destroy your local copies without asking. Keep backups of what
  matters.
- **Name swaps within a folder** can be detected only in part (always with change records on),
  and not prevented, without a change to Proton's format.
- **The time signatures carry** can be shifted by ten minutes at most (see
  [Time and clocks](#time-and-clocks)).
- **Your own computer.** DA Drive cannot protect files from someone who controls your computer or
  your user account; see [Ransomware and other harmful
  programs](#ransomware-and-other-harmful-programs).
- **DA Drive itself.** You are trusting this app. It is open source, its build is reproducible,
  and its changes to Proton's code are separate, explained patches, so what it does can be
  checked.

**Proton's new encryption model.** Proton has said that clients built on its older Drive library
"will not interoperate" once its new model is in use. DA Drive watches every answer from Proton for
signs of it (keys in the new form, a newer crypto version, Proton's answer that this app must be
updated). When it sees one, syncing stops on this computer and nothing here is changed, rather than
DA Drive reading a format it does not know; the [manual](MANUAL.md#when-da-drive-says-to-update-it)
says what you then see and can do. An item in the new form may first show up as a held item.

## Privacy

### What DA Drive sends

Only the requests the work needs, to Proton, over HTTPS.

- No telemetry, crash reports or analytics of DA Drive's own, Proton's reports of failed checks
  and feature flags left unwired, and no update check: see [No telemetry](#no-telemetry).
- Besides what the work needs, each request carries only:
  - `x-pm-appversion: external-drive-dadrive@1.3.0-beta+4`, as Proton asks of third-party apps;
  - `User-Agent: DADrive/1.3.0-beta.4`: DA Drive's name and version;
  - on requests made through Proton's SDK, `x-pm-drive-sdk-version:
    dotnet-csharp@0.32.1-rust+99a87d6637885d27b03a9bb11d2ecede29653bda`: the SDK's version and the
    commit of Proton's source it is built from, the same in every copy of this release;
  - `Accept-Language: en-US,en` and `x-pm-locale: en-US`, the same whatever your computer's
    language;
  - once signed in, the session's ID and its token; on file blocks, the storage token Proton gave
    for them; Proton's own cookies, sent back to it; and which compressions are accepted.

  No system, distribution, kernel, processor, .NET version, time zone, user name or computer name
  is sent. Uploads, and the check whether a name is free, also carry a **ClientUID**: a random ID
  made once, kept in the vault and forgotten at sign-out, with which Proton tells an unfinished
  upload of this computer's from another device's. It is the same for every upload from this
  computer while you stay signed in. The computer's name goes only into the change-record files,
  locked with the code.
- The sign-in page is opened through the desktop portal where there is one, so that its address,
  which carries a key, is not on a command line other users can read.
- Besides what you ask for, the sync service makes these requests by itself, all to Proton and all
  about your own account and Drive. The window makes none: it talks only to the service, and opens
  Proton's sign-in page in your browser when you sign in.
  - **While signed in:** the Drive's change feed, about every 90 seconds (a little more or less
    each time), for all sync folders together, and once more as each sync folder starts; every ten
    minutes, your account's record (for how much of the Drive is used), whether a folder above a
    sync folder's Drive folder went to the trash, and (unless turned off in Settings) new
    invitations, also at sign-in; each encrypted folder's header every six hours and just after
    each start; and each archive's folder every hour, for whether it is still there. At
    start, the stored session is checked once (while that fails, again after 10 seconds, then at
    longer gaps up to five minutes).
  - **While something is waiting:** held items every hour; held change records, and other
    computers' record files with them, every five minutes; your account's record every minute
    while the clocks differ, for Proton's time; the change feed every 30 seconds while Proton
    cannot be reached, and about every minute while a sync folder has changes it could not pass on
    yet; the version of a file whose upload was stopped as it ended (see
    [Change records](#change-records)); every two minutes, a sync folder's or an archive's missing
    Drive folder, two sync folders whose Drive folders lie one inside the other, an encrypted folder
    moved from the top of the Drive or whose place is not known, and items in an encrypted folder
    that DA Drive did not encrypt (every 30 seconds while not connected); and every minute, a file
    that could not yet be compared with the Drive.
  - **After a failure, at growing gaps:** a sync folder that did not start (after 1, 5 and 15
    minutes, then every hour); a first comparison with the Drive that did not finish (from 10
    seconds up to five minutes); an encrypted folder's header (after five minutes); the change
    records' reads and writes (up to every 15 minutes); and file transfers (Proton's own back-off,
    up to 30 minutes).
- With [change records](#change-records) on: this computer's record files, locked with the code.

### No telemetry

DA Drive contains no telemetry, analytics or crash reporting of its own, and no update check. It
leaves the reporting in Proton's code unwired, and Sentry, the crash-reporting library Proton's
engine is built with, out of the build. It refuses requests to Proton's report addresses, and its
requests carry only the headers listed above. Its AppImage takes out of the environment the
settings known to load code into a .NET program or to turn reporting on, and turns the .NET
runtime's diagnostics off; the programs refuse startup hooks. Every build checks that no known
telemetry or crash-reporting library ships. In detail:

- **Proton's reporting is left out.** Proton's engine and SDK, which DA Drive runs, come with error
  reporting (Sentry), usage statistics and metrics, reports of failed pin checks, bug reports and
  feature flags. DA Drive puts Proton's parts together itself and never wires its reporting in:
  stand-ins that send nothing take the place of the error reports, telemetry and pin reports, and
  feature flags are never fetched (all stay off, Proton's normal state). Sentry, the
  crash-reporting library Proton's engine is built with, is not in the AppImage, and the settings
  built in hold no key for Proton's crash reports and ask the pin check for no reports (engine
  patch 49). Proton's code still makes clients for statistics, metrics and bug reports; nothing
  calls them, and DA Drive's network rule refuses every request under `/data/` or
  `/core/v4/reports/` before it is sent.
- **No update check.** DA Drive has no code that asks whether there is a newer version.
- **Settings from outside.** The AppImage starts DA Drive's programs with the .NET
  runtime's diagnostics off (its tracing socket, debugger and profiler), whatever was set before,
  and takes out of their environment what could load code into them or turn a report on:
  `DOTNET_STARTUP_HOOKS`, the profiler's `CORECLR_*` settings, `DOTNET_DiagnosticPorts`, the
  runtime's trace to a file (`DOTNET_EnableEventPipe`), `DOTNET_ADDITIONAL_DEPS`,
  `DOTNET_SHARED_STORE`, and every `OTEL_*` and `SENTRY_*`. The programs they start get none of
  these either, and the window and the sync service refuse startup hooks themselves. To trace DA
  Drive yourself, see [What DA Drive keeps on your computer](#what-da-drive-keeps-on-your-computer).
- **How to check:**
  - Unpack the AppImage (`./DADrive-…-x86_64.AppImage --appimage-extract`) and run
    `build/check-no-telemetry.sh squashfs-root` from the source: it finds no Sentry, Application
    Insights or OpenTelemetry. Every build runs it too.
  - `squashfs-root/usr/lib/dadrive/*/*.runtimeconfig.json` say
    `"System.StartupHookProvider.IsSupported": false`.
  - `squashfs-root/AppRun` is a shell script: what it sets and takes out is near its top, with
    why.
  - Quit DA Drive and start it again with `HTTPS_PROXY` set to a proxy you run on this computer
    that logs the hosts asked for: every connection is to a `proton.me` address. (Proton's pinned
    certificates keep the proxy from reading the requests.)

  These show what DA Drive itself contains and does. They cannot prove that nothing else on the
  computer reports, and the environment is cleaned of the settings known to matter, not of every
  possible one: a program running as you can still change DA Drive's own files or start it
  another way.

### What DA Drive keeps on your computer

Only your user account can open these folders.

- **The vault** (`~/.local/share/dadrive/vault`): the session, the key password, the account, the
  record of your sync folders' content, your DA Drive code, change records, each encrypted folder's
  key and header, and each folder upload that is not done (where from and where to, the folders in it
  by name, and what was sent into a place whose checksums the Drive does not have), each in a file
  encrypted with AES-256-GCM, with the key in your desktop keyring. There is no readable fallback:
  without the keyring, DA Drive does not sign in. An upload's record is deleted when the upload is
  done, when you clear the list on the Drive page with its line on it (one into an archive with a
  code of its own is not listed after a restart until that archive is open), when you sign out and
  when another account signs in.
- **What is held for your answer** (`~/.local/share/dadrive/safety.json`): removals waiting for
  you, damaged files and held Drive items, with the folder and file names concerned. Not
  encrypted, as it must work without the keyring.
- **The sync engine's database** for each sync folder (`~/.local/share/dadrive/engine`): the
  folder's tree, with file names, not encrypted, as the synced files themselves are not.
- **The files-on-demand store** (`~/.local/share/dadrive/ondemand`), **archives' and newer folders'
  engine databases** (`archives`, `later-engine`) and **the resume records of folder downloads**
  (`folder-downloads`), all in the same folder: like the engine's database, they hold names in
  plain.
- **The Drive history**, if you turn it on: encrypted, on this computer only.
- **Settings** and the list of sync folders in `~/.config/dadrive`. A damaged one is set aside
  under a new name, never written over, and the window says so.
- **The programs copied out of the AppImage** (`~/.local/share/dadrive/install`).
- The window, the sync service and the recovery tools keep their memory out of core files and
  crash collectors, and stop before reading your private data if Linux refuses that. They run
  without the .NET runtime's diagnostics (its socket, debugger and profiler), so another program
  running as you cannot trace them or load code into them that way: the AppImage turns them off
  whatever was set before. To trace them yourself, start a program from its copy in
  `~/.local/share/dadrive/install`, not through the AppImage, with `DOTNET_EnableDiagnostics=1`.
- **Keys in memory are not wiped:** your code and folder keys are dropped at sign-out, not
  overwritten, as the runtime can leave copies no program can find. They are gone once the service
  stops.

### Logs

The log, `~/.local/state/dadrive/daemon.log`, names no files and not your account: file names, and
any value a message passes as a path or a file's name, are written as `<private>`, an error's text
that holds a path or a quoted name is left out, and Proton's IDs for your Drive, folders and keys
are shown as `[id]`. The **detailed log** has everything, names included, in a file of its own
(`daemon-detailed.log`), deleted when it is turned off. `appimage.log`, in the same folder, names
the folders the AppImage copies its programs to, which include your user name. **Copy details for a
report** names no files, folders or account.

## Checking the app itself

You are trusting DA Drive with your files and your keys. This is what lets you, or someone you
trust, check it.

- **Proton's code, at pinned versions:** the sync engine and app logic of Proton Drive for Windows
  3.1.0 (GPLv3), Proton's Drive SDK (MIT) and its cryptography library (MIT), fetched at fixed
  commits and built from source; Proton's Rust crates are pinned by checksum.
- **Patches to Proton's code** are in [build/patches](build/patches), each with a note on what it
  changes and why: 49 to the sync engine, 16 to the SDK and one to the cryptography library. They
  refuse or hold what fails a check, fix faults found in Proton's code, give DA Drive what it
  needs from the engine (which items are synced, how much is left, the exclusion rules, pausing a
  transfer), and take the error-reporting settings out of the settings file built in (patch 49).
  [docs/upstream-maintenance-plan.md](docs/upstream-maintenance-plan.md) says how they are carried
  to each new Proton release.
- **DA Drive's own code:** the Linux file layer (file IDs, change watching, the desktop Trash), the
  removal gate, the vault, the corruption check, the background service, the window, the trusted
  keys and the network rule; the files-on-demand mount and the Docs reader (Rust); and the file
  manager parts: Nemo's and Files' extension (Python) and Dolphin's plugin (C++, built in a pinned
  Debian container).
- **Tests:** the file layer, the engine on top of it, the vault, the service against the stand-in
  Drive with its attack tests, and the window, on ext4 and btrfs. See
  [docs/beta-testing.md](docs/beta-testing.md).
- **Third-party notices:** `usr/share/doc/dadrive/THIRD-PARTY-NOTICES.txt` in the AppImage lists
  every other component that went in, with its licence.

### Faults in Proton's own code

<a id="faults-in-protons-code"></a>Several engine patches fix faults that Proton's own app has too.
Among them, an item that cannot be decrypted, or has a part missing, stopped the reading of its
whole folder or of the change feed (patches 7 and 34); when moving an item to the Trash failed, the
engine deleted it for good instead (patch 3); and an operation finished just as syncing was paused
was not recorded, so what was then put into that folder was never synced (patch 25). Three more
were found by DA Drive's own tests, and each has a test of its own: whenever DA Drive moves to newer
Proton code, each is checked first with its test, and dropped where Proton's own fix covers the
case.

- **Engine patch 40:** the Drive's report of a file's new version, arriving just before the
  engine had recorded its own upload, was taken for an edit made elsewhere, and later edits of
  the file stayed on this computer only. Test: `UploadEchoTests`.
- **Engine patch 42:** a file saved into a folder removed on the Drive within a few seconds of
  the save lost the engine's record of it; the engine then stopped with "Database is faulty" and
  synced nothing more in that sync folder. Test: `SavedWhileRemovedTests`.
- **Engine patch 48:** a batch of the Drive's reports made just before one of the engine's own
  changes (an upload, a rename), and taken in just after it, undid that change in the engine's
  records: the file went back to its earlier version or name, and the change's own report was
  then taken for a change made elsewhere. An archive stopped for good, saying its copy on the
  Drive had been changed; a sync folder brought the older state back for a while. Test:
  `StaleReportTests`.

### The reproducible build

The AppImage is built in a pinned container with every tool and package pinned by version and
checksum, file times from the commit, compiled without the network and without build paths in the
output. Building the same commit twice gives the same file, byte for byte, on any x86-64 Linux with
podman; the [README](README.md#the-appimage) says how to check a release. Releases are not signed
yet: rebuilding the tag is what shows that a release is the one its source makes.

Each build uses the builder container twice: first with the network, only to download what the
lock files pin, then without it, to compile. What a build can reach in the builder, and what it
cannot:

- **The project is read-only but for what a step writes.** The step that downloads can write
  only `build/cache`. The step that compiles can write only Proton's checkouts (`upstream/`),
  the `bin/` and `obj/` folders of the projects, the `target/` folders of DA Drive's Rust parts,
  and the two folders of downloaded packages (`build/cache/nuget-packages`,
  `build/cache/cargo-registry`). Neither can change a script, a source file of DA Drive, or the
  history of the clone or of Proton's checkouts.
- **The builder's home folder is new for every step.** Nothing a compile step leaves there
  (a setting for MSBuild, cargo, curl or git) is there when a later step has the network.
  Only the downloaded packages are kept from step to step and from build to build.
- **The compile step runs code from the pinned packages** (code analyzers, build scripts,
  Proton's tests). Without the network it can send nothing out and fetch nothing. It can
  change what it may write: the outputs, Proton's checkouts and the downloaded packages.
  Proton's checkouts are compared with their pinned commits before every step (build outputs
  in them are not). A package's hash is taken when it is downloaded, and compared with its
  lock file's (by NuGet at every restore, by cargo at the download); the unpacked files are
  not read again, so a change made to those folders later is not noticed.
- **Hidden from the builder** are podman's store and whatever git ignores: private folders
  (`archive/`, `.claude/`), local secrets (`.env`, keys) and the like. Each is covered by an
  empty folder or an empty file, so its name is still there. **Not hidden** are the clone's
  own `.git` (read-only; it holds the remotes' addresses, with a token if one is written into
  an address, and anything stashed), `upstream/`, `build/cache` and the projects' `bin/`,
  `obj/` and `target/`.
- **What a build leaves in the folders it writes stays on this machine.** If it leaves a
  `.git` there, the build fails and names it: git would take settings from it, and a setting
  can name a program to run. Other files are not looked at. A file such as
  `obj/<project>.csproj.<name>.props`, for one, is read by the next `dotnet build` or
  `dotnet test` of that project on this machine, outside the builder.
- **A maintainer remaking the lock files of Proton's projects,** with `DADRIVE_UPDATE_LOCKS=1`,
  gives the compile step the network and lets it write `build/nuget-locks`; no release is built
  that way.

Every input is pinned: the builder's base image by digest, its packages (the C compiler
and library, mksquashfs and its zstd) by snapshot date and by a hash of the list of packages
then installed with their versions, Rust and the .NET SDK by checksum, the
runtime packs by checksum in `build/toolchain.lock`, NuGet packages by lock file (DA Drive's
beside its projects; those of Proton's projects, the analyzers that run in the compiler and
the test packages included, in `build/nuget-locks`), Proton's sources by commit and Proton's
crates by checksum, and the AppImage runtime by version and SHA-256 in
`build/appimage/runtime.lock`. The build refuses anything else. File times come from the
commit, and the build folder leaves no trace in the output. The tree is compared with the commit
file by file, as it is on disk; the clone's own index and settings are not asked.

Each script that builds DA Drive first checks that `./upstream` holds exactly the pinned commits
with every patch applied, and nothing else (`build/check-upstream.sh`), so none of them can leave
out a security fix unseen. The AppImage's About page shows a digest of the pins, the patches and
the lock of Proton's Rust crate, which anyone can work out from the repository and compare.

## Further reading

- [The hostile-server plan](docs/hostile-server-plan.md): the work list, with the findings
  in Proton's code that it answers.
- [The corruption-check plan](docs/integrity-plan.md).
- [Change records](docs/change-records.md): how DA Drive's computers vouch for each other's
  changes, and what they cannot do.
- [Encrypted folders](docs/encrypted-folders-plan.md): the design and its limits, and
  [their format](docs/encrypted-folders-format.md), byte for byte.
- [How DA Drive was tested](docs/beta-testing.md), and what was not tried.
- How sync goes wrong elsewhere, as people report it, and where the safeguards here came from:
  [OneDrive, Dropbox and Google
  Drive](docs/research/sync-failures-onedrive-dropbox-google-drive.md), and [Proton Drive, Seafile
  and others](docs/research/sync-failures-proton-seafile-and-others.md).
