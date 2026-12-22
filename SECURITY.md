# Security policy

What DA Drive protects and what it cannot (what the server sees, what leaves your computer,
what is kept on it) is in [TECHNICAL.md](TECHNICAL.md): see
[The threat model](TECHNICAL.md#the-threat-model),
[What DA Drive checks](TECHNICAL.md#what-da-drive-checks),
[How far it goes](TECHNICAL.md#how-far-it-goes),
[What no client can fix](TECHNICAL.md#what-no-client-can-fix),
[Ransomware and other harmful programs](TECHNICAL.md#ransomware-and-other-harmful-programs) and
[Privacy](TECHNICAL.md#privacy).

## Reporting a vulnerability

Please email **jason@digitalarchon.com.au** with the details and, if you can, steps to
reproduce. Don't open a public issue or pull request for a vulnerability.

You'll get a reply as soon as I can manage. This is a one-person project with no bug bounty,
but reports are taken seriously and credited in the fix unless you'd rather not be named.

## Supported versions

DA Drive is a public beta. Only the latest release (or `main`) gets fixes.

DA Drive is released as an AppImage only. Releases are not signed yet. The build is
reproducible, in pinned containers, on any x86-64 Linux with podman, so a release can be
checked by building its tag and comparing the SHA-256 of the result
([README.md](README.md), "The AppImage", says how, and what that needs).

## What's in scope

Anything that breaks one of DA Drive's promises, for example:

- something the server sends being taken into a sync folder, the Drive page or a download
  when the manual or TECHNICAL.md says it is refused or held: a swapped key, a file or folder not signed by
  you, blocks reordered, dropped or swapped, a name or version older than one DA Drive has
  seen, sizes, times or checksums taken from anything but what you signed, a download that
  does not match its signed SHA-1;
- a file from the Drive being made executable, or written outside the folder it belongs in
  (a name with `/` or `..`, a link followed out of a sync folder);
- local files removed, replaced or overwritten without going to the desktop Trash, or more
  of them than the limit at once without DA Drive holding them for your answer;
- with change records on, a change in a sync folder that none of your DA Drives recorded
  going through without being held;
- anything in an encrypted folder (content, a name, the folder's key) reaching Proton
  unencrypted, your DA Drive code leaving your computers, an encrypted folder opened without
  the code, or a flaw in how the files, names or header are encrypted;
- the session, your keys, your DA Drive code or an encrypted folder's key readable on disk
  outside the keyring-protected vault, or written to a log, a crash dump, a command line or a
  message on screen you did not ask for; DA Drive signing in without the keyring;
- the normal log naming a file, a folder or your account;
- anything sent to anyone but Proton, any request over plain http, a certificate left
  unchecked, telemetry or a crash report of any kind from DA Drive, a setting from outside DA Drive
  (an environment variable, say) that turns one on in it or loads code into it, or more about your
  computer in a request than TECHNICAL.md says;
- another user of the computer, or a web page, reaching the sync service, its socket or the
  files DA Drive keeps;
- a request to the sync service, from the app or from any other program running as you,
  that deletes something for good which has been in the Drive's trash for less than three
  days, removes an encrypted folder's header from its folder, or deletes for good the last
  copy of that header on the Drive (for a folder whose key is on the computer);
- a crafted file, folder name, Drive listing, record file or settings file doing more than
  it should when it is read, or making DA Drive freeze or use up the disk or memory;
- the AppImage not building byte for byte from its source, or containing something its
  source does not;
- a build reaching the network while it compiles, taking in something that is not pinned, or
  reading or changing on the machine that builds what TECHNICAL.md ("The reproducible build") says
  it cannot.

Not in scope, because no client can fix them (TECHNICAL.md says so): what Proton's servers can
see of your Drive, the sign-in page Proton serves, a server that withholds or deletes what it
stores, and someone who already controls your computer or your user account. That last one
includes a program running as you that goes round DA Drive: one that takes the session from
the keyring and talks to Proton itself, or changes DA Drive's own files or settings. The
service's socket takes requests from any program running as you, and that is by design (the
command line and the file managers' menus use it). What such a request can lower or reveal
without asking is also out of scope for now (the limits on removals, the Drive history, the
code shown), apart from the item above.

Weaknesses in upstream projects (Proton's Drive SDK and sync engine, Proton's servers and
web apps, .NET, Avalonia, libsecret and so on) should go to those projects, though a heads-up
is welcome if DA Drive can mitigate them.
