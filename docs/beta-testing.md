# How we tested DA Drive for the public beta

DA Drive is an independent Linux client for Proton Drive. An important question for a sync client is *which copy survives when something goes wrong*. We tested that by comparing file contents, revision IDs and Trash entries after interrupted transfers, conflicting edits, disk failures and recoveries. We also checked whether the app told the user what actually happened.

**Evidence through 18 December 2026, `1.3.0-beta.1`.** The whole test suite, 2,269 tests, ran on six Linux machines: Linux Mint, CachyOS, Omarchy, Fedora and Ubuntu, on ext4 and btrfs, under Cinnamon, KDE Plasma, Hyprland and GNOME. In the last full run, after the security fixes of 18 December, one test failed on every machine, a real fault, since fixed; the main suite then ran again on all six, with one test failing once under load (see [What ran, and where](#what-ran-and-where)). What changed since 1.2.0-beta.1, and how it was checked, is under [Since 1.2.0-beta.1](#since-120-beta1); [Since 1.1.0-beta.1](#since-110-beta1) covers 1.2.0-beta.1; [Since beta.3](#since-beta3) covers 1.1.0-beta.1; [Since beta.2](#since-beta2) covers beta.3; [Since beta.1](#since-beta1) covers beta.2, and [Since RC.9](#since-rc9) the work for the first beta. The sections after it describe the RC.9 runs and reviews, which every beta builds on. Use files you have an independent copy of when trying sync or recovery. [Release history](../CHANGELOG.md)

[Since 1.2.0-beta.1](#since-120-beta1) · [Since 1.1.0-beta.1](#since-110-beta1) · [Since beta.3](#since-beta3) · [Since beta.2](#since-beta2) · [Since beta.1](#since-beta1) · [Since RC.9](#since-rc9) · [Test results](#what-ran-and-where) · [Failure families](#how-we-reviewed-199-ways-sync-can-fail) · [Comparison with Proton](#what-da-drive-changes-compared-with-proton-drive) · [Found after RC.8](#what-the-passing-suite-missed) · [All 199 scenarios](#index-of-the-199-scenarios)

## Since 1.2.0-beta.1

**Hardening against ransomware and other harmful programs running as you.** Nothing is deleted for good through DA Drive until it has been in the Drive's trash for three days; a refused deletion is said on the desktop; an encrypted folder's header is always put back and its last header never deleted for good. [Manual](../MANUAL.md) · [Trash](../tests/DADrive.Core.Tests/DriveTrashTests.cs) · [Clock](../tests/DADrive.Core.Tests/ClockTests.cs) · [Header](../tests/DADrive.Core.Tests/HeaderStaysOnDriveTests.cs)

- *On the test account, through this release's AppImage* (Fedora 44): a file put in the Drive's trash and then asked to be deleted for good was refused, with the reason and the time from which it can be deleted (three days on), and the refusal was kept to be shown on the desktop.

**A copy as it was…**, **videos straight from the Drive**, **Photos** (timeline, gallery, private albums, viewer), **Proton Computers**, **rules for what a sync folder leaves out**, and **transfers that can be paused**, each with tests of its own. [Copy](../tests/DADrive.Core.Tests/RestoreCopyTests.cs) · [Video](../tests/DADrive.Core.Tests/MountedVideoTests.cs) · [Computers](../tests/DADrive.Core.Tests/ComputersTests.cs) · [Exclusions](../tests/DADrive.Core.Tests/MovedExclusionTests.cs) · [Pause](../tests/DADrive.Core.Tests/TransferPauseTests.cs) · [Photos](../tests/DADrive.App.Tests/DrivePhotosScreenTests.cs)

**Reviews of 17 December.** Two reviews looked for faults that could lose data or leave something unsynced while DA Drive said it was up to date, and six more reviews each checked the fixes of the one before, the last of them the release's first build, every reviewer with tests of their own against the stand-in Drive. Most of what they found was in how DA Drive tells an edit made here from a move or a change made on the Drive when it has no checksum record to go by: after **Delete checksum records**, and after the upgrade from 1.2.0-beta.1, whose records were not confirmed by a transfer. Among them: an edit saved with its old size and time put back that stayed off the Drive, or went to the desktop Trash when the Drive removed or replaced the file; a folder renamed or swapped that left older contents in an archive or on the Drive; a file renamed on another computer that stopped the rest of its folder for good when its Drive version had no checksum; a file that could not be read while it moved, which hid an edit or stopped its folder; an archive that kept accepted changes from their comparison notice. Every finding is fixed, with the reviewers' tests and tests of our own in the suites; what is left is listed in `docs/state-2026-12-17.md` and in the release notes.

- *On the test account, through this release's AppImage*, with two computers (Fedora 44 on btrfs, upgraded from 1.2.0-beta.1, and Linux Mint 22.3 on ext4, upgraded straight from 1.1.0-beta.1, each also syncing a 967 MB encrypted folder, the Mint one a folder with files on demand as well), change records on: both upgrades were up to date in under 40 seconds; a new file, an edit and a rename each reached the other computer at its next look at the Drive's change feed (under 80 seconds), and a removal within four minutes, the removed file in the desktop Trash. Then, with checksum records deleted on Fedora and DA Drive stopped there: an edit with its exact size and time put back, while the other computer renamed its folder, went up through the rename and reached the other computer; a folder renamed over another, its file edited back to the displaced file's contents with the same time, ended with the new contents on both computers and on the Drive once the removal of the displaced folder was confirmed; and an archive given the same change held the new contents when downloaded whole into an empty folder, after its update and again after a second one. The other computer's rename was first held by change records, then let through once that computer's record of it arrived. **Compare with the Drive** on the trial folder took 2 seconds.

**What the release runs found.** Two full runs on three machines before the release run, and the release run on all six. The runs on three machines found one fault in the stand-in Drive, none in the product: a file a test planted from its own thread wrote the stand-in's block index at the moment the service's upload stored a block, which lost that block, and the upload's commit then failed (once, on CachyOS). The release run found three tests failing once each under load. Two read a state once where they should have waited for it (a folder's status while the engine retried a file a program held open, on this machine; a file's state while the watcher was still reading a renamed folder, on Omarchy): both now wait. The third, on Ubuntu, was counted but not named: its line followed another program's message on the same line, which the runner did not look for. The runner now finds it wherever it starts, and the main suite then ran again on four machines, Ubuntu among them, with no failure.

## Since 1.1.0-beta.1

**Archives.** A folder of this computer copied to the Drive and updated when you say, plain or encrypted with the DA Drive code or a code of its own, and found from other computers. [Manual](../MANUAL.md#archive) · [Tests](../tests/DADrive.Core.Tests/ArchiveTests.cs)

- *The suites.* Thirty tests of their own: making, updating (a mirror: what was removed here goes from the archive too) and removing an archive; the folder here never changed, with every write the sync engine would make refused; own-code archives whose key is kept or forgotten, locked and opened with the code; discovery from another computer through the pointer file; change records kept below the archive's own encryption; signing out, the keyring missing a key, an archive list that does not fit; and the screens, the wizard's warnings and cancelling. [Safety](../tests/DADrive.Core.Tests/ArchiveSafetyTests.cs) · [Discovery](../tests/DADrive.Core.Tests/ArchiveDiscoveryTests.cs) · [Records](../tests/DADrive.Core.Tests/ArchiveRecordsTests.cs) · [Screens](../tests/DADrive.App.Tests/ArchiveScreenTests.cs)
- *A review and a check of its fixes* (13 December) found thirteen things and then four more, among them a preview that could change the source's timestamps, archives that an earlier version would have synced as ordinary folders after a downgrade, and change records that would have kept the plain names of an archive with its own code. All are fixed.
- *On the test account, through this release's AppImage* (Fedora 44, GNOME, opened over 1.1.0-beta.1, which it replaced): a plain archive made in 16 seconds and updated (a new file went up, a removed one went from the archive, the source unchanged); an archive with its own code made in 13 seconds with its key forgotten; both found again from the Drive, the locked one listed as locked with its pointer in Archives; a wrong code refused; opened with its code, its names shown, and downloaded whole, every file's SHA-256 as the source's; both taken off the list and their Drive copies put in the trash.

**Compare with the Drive**, on each folder's card: the sync engine lists the folder on the Drive again and syncs what it missed. Tests: a file put on the Drive and one taken off it, neither in the change feed, are synced once compared; a start goes by the feed alone; with change records on, what no DA Drive recorded is held, not synced. [Tests](../tests/DADrive.Core.Tests/DriveComparisonTests.cs)

- *Timed on the test account* (the same machine, an encrypted folder of 499 folders and 1,318 files): 4 minutes 40 seconds at a start, and 4 minutes 29 seconds asked for, about half a second for each folder. A file written meanwhile was noticed at once, but went up only once the listing was over. So the comparison is not made at each start, only when asked for: at each start it would hold every change back for minutes, longer on a larger Drive, and walk the whole tree each time.

**A review of the release before it went out** (14 December) found two faults in Compare with the Drive, both fixed, each with a test that fails without the fix: asked for during a download, it said it was done 47 ms later, as the download's pass ended, with the folder's listing still to come (and also when a listing failed); and its button pushed the card's last buttons off the card, at the window's usual width and more so at its least. It now ends only once the engine has nothing left to read, and the buttons wrap onto a second line. [Tests](../tests/DADrive.Core.Tests/DriveComparisonTests.cs) · [Screen test](../tests/DADrive.App.Tests/CompareWithDriveScreenTests.cs)

- *A fault in the stand-in Proton, found testing a failed listing:* an answer a test gave of its own went back without its request, which a real network stack always sets, and a failed request then ended in a null reference inside the client. One test had passed only because of it: an answer about an item that could not be read (its JSON cut short) was never counted as a try against an accepted change. Answered as a real stack does, it was, and after enough tries the change was given up. Such an answer now counts as no answer (Proton's own client counts output that is not JSON as a server error), and the test runs through the real path.

**What the release runs found.** Each full run for this release ran every suite on all six machines. Three faults turned up that way, all in the product, none in a test, and each is fixed:

- *Accepted changes lost with change records on* (twice in the 11 machine runs before the fix, on this machine and on Ubuntu, in the tests of long lists of accepted changes): when a new file appeared in a folder, Proton's own download file being enough, DA Drive listed the folder to compare it with the Drive's files, and the change records took that listing for the engine's and every accepted change in it for passed on. One never reached the engine, and the folder said it was up to date. Reads DA Drive makes for itself no longer count. The new test sets this up on purpose and fails without the fix: the accepted change is no longer waiting to be passed on. [Test](../tests/DADrive.Core.Tests/ChangeRecordsPassedOnTests.cs)
- *A change made on the Drive page missed for a while* (once, on the second Mint machine, in an archive test): sync folders share one reading of the Drive's change feed for a few seconds, and a reading taken just before a change was still handed out after it. A change made from this computer now ends the sharing. [Test](../tests/DADrive.Core.Tests/SharedChangeFeedTests.cs)
- *Nemo's marks without the folder's kind* (2 of 40 and 5 of 60 runs of the extension's tests on CachyOS): when the first answer on a new connection came before Nemo's own "connected", what had been learned on it was forgotten. None of 100 runs, nor of four times 25 side by side, failed after the fix.

**Photos** moved to a page of its own; its screens are tested there. [Test](../tests/DADrive.App.Tests/DrivePhotosScreenTests.cs)

## Since beta.3

**Folders with files on demand.** A Drive folder can be added so that it is listed in full and a file is fetched only when a program opens it, through a FUSE mount of DA Drive's own (`dadrive-mount`, in Rust) over a store that Proton's sync engine keeps in its own on-demand mode. [Manual](../MANUAL.md#folders-with-files-on-demand) · [Plan and findings](desktop-sharing-drive-plan.md#found-while-building-it-12-december-2026)

- *The suites, through the real mount.* The engine's on-demand scenarios over the store, and tests of the engine and of the whole service through the real mount: a file opened on the mount fetched whole and nothing going up, a reader killed while it waits, writes through the mount going up, Keep and Free, the brake on a program opening many files, thumbnailers refused. They ran on the five lab machines and here, none skipped.
- *On the test account* (Fedora 44, GNOME Files): the folder listed in full with nothing downloaded; files read through the mount had the originals' SHA-256 (a 30 MB one in 3.4 seconds); GNOME Files showing the folder fetched nothing; `dadrive free`, a file written through the mount and one added on the Drive all went as they should; removing the folder kept what had been downloaded.
- *Attacks through the mount.* Each attack the suite makes on a download is also made by opening the file on the mount, with `cat` as the reader: blocks reordered, cut off, altered or taken from another file, the manifest's signature taken away or remade with a key the server listed, a thumbnail passed off as the first block, an earlier version's content answered for the current one, an earlier version put back, the server's own size and time, a planted file. Each time the program was given an error and none of the file, the file stayed on the Drive only, and the same program was given the genuine file once the server answered honestly again. A block that does not decrypt is refused at once, as a failed check: Proton's download took it for a dropped line and tried again a minute later, so the program waited that minute and was told the fetch timed out (engine patch 36 now fails it at once, in folders synced in full too). A file held on the Drive (an earlier version put back, say) is refused too, and the notice now says it is held and why. [Tests](../tests/DADrive.Core.Tests/OnDemandAttackTests.cs)
- *The engine's scenarios with files on demand.* Twenty classes of the engine's scenario tests now run both in an ordinary folder and in one with files on demand, the mass-removal brake's included; nothing in the product had to change for them. [Scenario base](../tests/DADrive.Sync.EngineTests/EngineScenario.cs)
- *Through the AppImage, over rc.9, on the test account* (Linux Mint with Nemo, CachyOS with Dolphin). Three faults were found that the suites could not see: the AppImage's copy of the mount program could not be run, so no folder with files on demand could be mounted from it (the earlier live tries had used a development build); Nemo showing a folder fetched its pictures and PDFs, the PDFs through Mint's own thumbnailer and the pictures by Nemo itself once its thumbnailer was refused; and the Overview said "Downloaded" of files only shown. All three are fixed, and the build now stops if a program in the image cannot be run, or if a Rust part was built from older sources than it has. With the fixes, showing the folder in Nemo and in Dolphin fetched nothing, and neither did GNOME Files on Ubuntu (tried on the stand-in Drive); Dolphin showed both marks on each file, and every file read through the mount had its original's SHA-256.
- *Move to Trash on the mount* is refused by GIO (Mint, Fedora, Ubuntu) and by KIO (CachyOS): nothing goes to the home Trash, so nothing is fetched; the file manager offers to delete, and the item goes to the Drive's trash.
- *A large store.* The mount on its own over 500,000 placeholders on CachyOS: a folder of 100,000 listed in 0.06 seconds and `ls -l` of it in 5.3; 64 programs opening at once waited at most 22 ms at the 95th percentile with the service answering at once; 100,000 changes behind the mount were taken in 1.7 seconds within 15 MB. A walk through all 500,000 found the fault of this release: the mount held a descriptor for every item the kernel knew, and past the process's limit each lookup failed with "too many open files" (16,405 times under a limit of 300,000). It now has the kernel forget the items used longest ago, and the same walk found every file under limits of 300,000, 4,096 and 1,024. [Test](../tests/DADrive.Sync.EngineTests/MountDescriptorsTests.cs)

**Proton Photos, Docs as Markdown, and public links someone gave you**, on the Drive page. All three were tried on the test account on 12 December: a Doc exported, a file, a folder and a password-protected link downloaded, and the whole Photos flow. That try found a fault in Proton's SDK: its Photos operations dispose the address key every other check of the address uses, so after one favourite every signature of your own failed to verify. DA Drive now gives the SDK a copy of its own (engine patch 35). Favourites are asked of Proton as such (`Tag=0`): seen on the test account to send only the favourites, none before one was marked and that one after. [Photos tests](../tests/DADrive.Core.Tests/PhotosTests.cs) · [Docs tests](../tests/DADrive.Core.Tests/DocsExportTests.cs) · [Link tests](../tests/DADrive.Core.Tests/PublicLinkDownloadTests.cs)

**Two reviews of everything since beta.3**, one for bugs and one for memory and speed, read the code on 12 December before any of it was released. The bug review reproduced six faults with synthetic data, among them a folder download whose `.part` folder was moved aside while files arrived writing the rest into the folder put in its place (for a copy of an encrypted folder, in plain), and a resumed copy sending a file it had fetched to the desktop Trash. All six are fixed, each with a test of its own, and so are the three notes on the work then on the feature branch. The memory and speed review found work that grew with the size of a history, a report or a listing: each is fixed, and the measurements it asked for are above and below. [Release history](../CHANGELOG.md)

**Two more reviews, and what they changed** (12 December, after the two above). The third looked for lost files, account boundaries, untrusted content and interrupted work, and the fourth reviewed the fixes of the third with measurements of their cost. Between them: removing a folder with files on demand is written down before anything is moved, never synced again once begun and finished at the next start, and keeps files changed there that never reached the Drive; freeing a file's space can no longer empty an edit; the folders with files on demand name their own account; a Proton Doc of deeply nested lists, which crashed the service, is read by a program of its own with limits on memory and time; a file kept on another disk is copied under a name of its own and let go of only once it is written there; a folder with files on demand is shown whenever its account is signed in, also without a connection or while paused. Each is in the [release history](../CHANGELOG.md) and has a test of its own that fails without the fix. [Findings](desktop-sharing-drive-plan.md#found-while-building-it-12-december-2026)

**beta.3's own tests against this release** (13 December). The test suites of the published 1.0.0-beta.3, unchanged but for two calls whose arguments changed, ran against this release's code here, on Omarchy (btrfs) and on Ubuntu: 1,409 of their 1,411 tests passed on each, and the same two failed on each, both on purpose: a refused restore now lists a folder still in the trash as not restored, not as lost; and the window reads a file's versions as this release's service gives them (the window replaces a service of another build when it connects, so the two never meet). Every assertion taken out of beta.3's tests since was replaced by one as strict or stricter, or by a wait for the same outcome.

**On the test account, through this release's AppImage** (13 December):

- *Upgrading from beta.3* (Fedora 44, GNOME, an encrypted folder with change records): beta.3 ran on the machine's setup and made files; the new AppImage, opened over it while it ran, replaced the window and the service within four seconds, kept the change records and the DA Drive code, and synced on. Then the files beta.3 made were on the Drive; an edit, a delete and a rename went up; a file's versions were listed and an earlier one downloaded; a file of the encrypted folder downloaded in plain; a deleted file was in Proton's trash and came back; a folder downloaded whole; public links to a file and, with a password, to a folder opened, refused a wrong password, downloaded and were removed; and a Proton Doc exported.
- *Files on demand* (Linux Mint with Cinnamon on ext4, CachyOS with KDE on btrfs, each upgraded over its earlier build): 26 files added on the Drive were listed without being downloaded; opening one downloaded it; Free up space emptied a 20 MB file and opening it brought it back with its SHA-256; Keep on this computer downloaded a file; the 21st file a program opened in a minute was held until allowed. Paused, and restarted while paused, the folder stayed shown; started without a connection (through a proxy that leads nowhere) it was shown, said that Proton could not be reached, opened what was here and refused a file on the Drive only at once; connected again, that file opened. Removing a folder without keeping downloads left only a file edited there while paused, said so, and changed nothing on the Drive.

**Measured against beta.3** (Ubuntu 26.04, the stand-in Drive, the same profile for both, each run in a home of its own): cold start, five quiet minutes, ten rounds of local changes, a 100,005-file folder download from the Drive page, with the window open and closed, and the Drive history. Nothing was worse by more than about 15% in a way that held: the download took 13.6 seconds in both with the window closed (about 7,400 files a second), quiet and churn took the same CPU, and churn ended with 15 to 20% less private memory. A look at the history took 0.83 seconds against 1.30, putting a folder back 1.3 against 2.0, and after Stop the service's CPU fell to almost nothing, where beta.3's look went on to its end. A copy's panel stayed at 100 lines, its CSV held all of 20,003 rows, and its report was freed when dismissed. A copy that succeeds could not be measured this way: the stand-in keeps no versions.

**A copy of a folder as it was.** Putting a folder back as it was can now make a copy of it as it was in another folder instead, leaving the Drive and the sync folder as they are. [Manual](../MANUAL.md#a-copy-of-a-folder-as-it-was-in-another-folder) · [Tests](../tests/DADrive.Core.Tests/RestoreCopyTests.cs)

**On the test account** (12 December 2026, Fedora 44, this branch's service in place of beta.3's):

- *A plain folder and a new encrypted folder*, each damaged after the moment chosen: a file rewritten, a file deleted, a folder of two files deleted, a file deleted and then deleted from the trash for good, a note added. In both, the copy held every file as it was, matched by SHA-256 and by its date, the file deleted for good was listed as not in it, and the sync folder and the Drive were unchanged. The encrypted folder's files came out in plain.
- *What the stand-in server had wrong.* Proton answers 422 to the list of a file's versions while the file is in its trash, by itself or inside a trashed folder, and the copy first failed on every such file. Proton does give a trashed file's version out when it is asked for by its ID, so that is what the copy now does; the stand-in server refuses the list as Proton does.
- *A larger copy, stopped and resumed.* The test account's older encrypted folder, 1,322 files in 503 folders (969 MB), was copied as it was two minutes before. Stopped once 100 files had arrived, the copy answered in 2 seconds and kept what had arrived; resumed, it fetched the rest in under nine minutes. Every one of the 1,789 items that arrived matched the sync folder by SHA-256. The 36 it left out are those of two folders whose paths in the copy would be longer than Linux takes (4,095 bytes; the folder holds stress-test names), and the copy said so and kept its working name, as a folder downloaded from the Drive page does. The first try also showed that reading the whole folder on the Drive before fetching anything held the copy up for over half a minute; each file's version is now asked for at once.

## Since beta.2

**A review, the day beta.2 was published.** Beta.2 was reviewed by reading its code, for bugs, security faults and gaps in the window. Every finding was fixed with a test that fails without the fix: the fix was taken out again and the test was seen to fail.

- *An editor was proven by address, not by key.* Beta.2 proved an editor of a folder you share by three signatures a server cannot make, and then trusted every key Proton listed for that editor's address. A server could have listed a key of its own beside a real editor's and had what it signed read as theirs. Now only the key the invitation went to, which also signed the acceptance, counts. Editors proven by beta.2 are proven again the first time something of theirs is read. The beta.2 notes said the server could not fake this; they now say that was wrong. [Tests](../tests/DADrive.Core.Tests/EditorSignatureTests.cs)
- *Whether someone may edit is Proton's word.* Nothing signed says whether someone you invited may edit or only view. A new setting, off by default, has DA Drive count as editors only those it made editors, or that you say are when asked. [Tests](../tests/DADrive.Core.Tests/EditorSignatureTests.cs)
- *Smaller findings.* A sender's "address" of megabytes cut the app off from its service. An unknown kind of item stopped syncing around it. An address the server listed as a member was pinned before anything proved it. Invitation notices were repeated after a restart. Putting a folder back again moved a file to a later version each time. Each is in the [release history](../CHANGELOG.md).

**A second review, of the fixes themselves, before publishing.** What was changed for beta.3 was read again the same evening, by four readers on a fixed copy, before anything was published. It found faults in the fixes, and each was fixed with a test that fails without it:

- *The new role setting could be got round.* "Make editor" asked the server again whose row had been clicked, and noted that address. A member shown under a spelling of your own address was kept under your address. "Not an editor" was kept by share ID, which the server chooses. All three are fixed. One limit is left and documented: your signature covers an invitation's key, not whom it was for, so for someone invited outside DA Drive a server working with another person you invited could have you asked about a name you know. The manual says so, and tying each invitation DA Drive makes to its address for good is still to come. [Tests](../tests/DADrive.Core.Tests/EditorSignatureTests.cs) · [Tests](../tests/DADrive.Core.Tests/PinnedKeysTests.cs)
- *Putting a folder back.* Walking on to later versions was closed only while the copy put back was still the file's current version; the choice of the oldest version was offered only when Proton had not said its limits; and the new limit on an upload without progress also counted the time an upload waits behind a large file syncing up. [Tests](../tests/DADrive.Core.Tests/RestoreVersionRunTests.cs) · [Tests](../tests/DADrive.Core.Tests/RestoreUploadTests.cs)
- *Invitations.* The name of what an invitation shares had no limit, and a few names of megabytes cut the window off from its service, as the sender's address had. An invitation listed in the window was still announced. The check of a sender's address passed blank characters that count as letters, and every character outside Unicode's first 65,536. The service now also refuses to send the window any answer longer than the window reads. [Tests](../tests/DADrive.Core.Tests/SharedWithMeTests.cs) · [Tests](../tests/DADrive.App.Tests/DesktopNoticesTests.cs)
- *The build.* A compile step, which has no network, shared its home folder with the next download step, which has; the name of a release could go to a tree that differed from the commit in ways `git status` does not show; and `apt-get update` counts as done with a package list missing. Each step now has a home folder of its own, the tree is compared with the commit file by file, and the packages of both builder images are pinned as a set.

**What the lab found that the build machine did not.** With the fixes in, one test failed on three of the four virtual machines and passed here. Turning the role setting on started a look through the shares that counted as the look of that minute, so someone who accepted just afterwards had their first file held, with nothing to look again for up to an hour. It is fixed, and two tests now force that order. [Tests](../tests/DADrive.Core.Tests/EditorSignatureTests.cs)

**The build.** Proton's own projects now restore their packages from lock files, by hash, as DA Drive's always did. The build downloads what those files pin, then compiles without the network, with the project read-only to it. The release check builds twice: once in this clone, and once in a fresh clone with its own home folder, caches and builder images. Both gave the same AppImage, byte for byte. During the first try of that check, a download of Ubuntu's package lists hung for half an hour on a connection that neither failed nor timed out. Every download of the build now has a time limit and a fixed number of attempts. In the check that passed, one attempt failed and the next succeeded. The release commit was also built from nothing on CachyOS (podman 6.2) and on Fedora 44 (podman 5.8, SELinux enforcing): each gave the same file as the build machine (Linux Mint, podman 4.9).

## Since beta.1

**What was added and fixed.** A notification when someone shares something with you; putting a folder back as it was now says ahead which files' versions from then Proton no longer keeps, from the account's own limits, and can give them the oldest version kept instead; an editor's work in a folder you share reads on your side; the requests Proton has deprecated are replaced; and the AppImage is built in a pinned container. [Release history](../CHANGELOG.md)

**On real accounts.** Each of these was tried on the test account, a free Proton account that holds no real data, and the sharing checks also with a second, real account:

- *Editing in a share, both sides.* One account shared a folder with the other as an editor; the editor renamed a file, uploaded a new version of it and added a file, from DA Drive. All of it showed as it should in Proton's web app on both accounts, but DA Drive on the owner's side held all of it as unreadable: in the owner's own Drive it trusted only the owner's keys. It now trusts an editor's key once the editor is proven one by three signatures a server cannot make (the owner's on the invitation, to the key DA Drive pinned for the editor's address, and that key's on the acceptance). With the fix, both files read and downloaded whole on the owner's side. Eight tests take each part of the proof away in turn. [Tests](../tests/DADrive.Core.Tests/EditorSignatureTests.cs)
- *Putting a folder back.* On the test account's encrypted sync folder, a new version, a deletion, two renames and a new file were put back to a moment chosen a minute and a half after the last change before it; every file matched its SHA-256 at that moment, and nothing was held. With the account's limits read from Proton (7 days and 10 old versions for that free account), a file edited eleven times after a moment kept its newest 11 versions on the Drive, and the look said, before anything was done, that the version from the moment was gone. [Drive history](../MANUAL.md#the-drive-history) · [Tests](../tests/DADrive.Core.Tests/RestoreVersionTests.cs)
- *The replaced requests.* The trash, 157 items, listed whole with Proton's paged listing, and a file trashed a moment before was found in it and put back. A picture uploaded by DA Drive on Fedora got a thumbnail, which came back from Proton by its version and checked out against the signed manifest.

**Found by these checks.**

- *No thumbnails on four of the six systems.* DA Drive made picture thumbnails only with GDK-Pixbuf's thumbnailer, which Fedora 44, Ubuntu 26.04, CachyOS and Omarchy no longer install; they have glycin's. There every picture went up without one, and the test that uploads a picture with its preview skipped there, so the gap went unseen. Glycin's thumbnailer is now used where GDK-Pixbuf's is missing, in the same sandbox; its tests ran on those four machines, and fail without the fix. [Tests](../tests/DADrive.Core.Tests/DesktopThumbnailerTests.cs)
- *One unreadable item stopped the change feed.* Tests of what Proton has said of its coming encryption (keys not in OpenPGP's form, no OpenPGP signatures, folders with a second key) found that an item with no passphrase signature made Proton's engine fail the whole page of Drive changes it came in, and ask for it again every second, so nothing else in the folder synced. A server could have done the same with any item. Such an item is now held as any unreadable item is (engine patch 0034). [Tests](../tests/DADrive.Core.Tests/CryptoVersionTests.cs)

**The build.** The AppImage is built in a container pinned by digest, with Ubuntu's packages from a dated snapshot and Rust and .NET by checksum. The same commit gave the same AppImage, byte for byte, on Linux Mint, CachyOS and Fedora, and a second build from a fresh clone, with its own builder made again from the pins, gave the same file as the first.

## Since RC.9

**What was added.** Passphrases of your own choosing for encrypted folders (Argon2id, at least 70 estimated bits); editing in folders others share with you; previews on the Drive page, checked against what the uploader signed; restoring an encrypted folder's header from the recovery sheet; settings and progress for the local damage check; and an updated Proton crypto library. [Release history](../CHANGELOG.md)

**Three reviews, and what they found.** The new work was reviewed three times, each time by readers who read the code only, and each finding was fixed with a test that fails on the code before it. The first review found ways a write could miss DA Drive's encryption or reach keys the server made: an editor's upload into an encrypted folder shared from Proton's other apps; "Forget it" releasing encrypted folders that arrived later; an editor's upload into a folder made with keys first met in the share; and a passphrase's account key salted the same for every user. The second found that the service had stopped normalizing passphrases (a passphrase typed with combining marks gave other keys than the recovery tools), that a file shared on its own could be given a plain version, and three smaller gaps. The final checks before the release found that a build from a fresh clone did not match the lock files (Proton's SDK had been built against a cached copy of the old crypto library), and that the window no longer followed the desktop's dark or light look once it kept itself out of crash collectors. Both are fixed: the beta builds byte for byte the same from a fresh clone, Proton's sources fetched and built from nothing. A third, whole-app review of RC.12, which also looked for anything planted (it found none), asked for the release to be held for crash-dump protection, dependency advisories, and a download that could delete a file already in its folder; and found that the AppImage reused its copied-out programs without checking them again, that the recovery tools could run out of memory on a crafted zip or wait for ever on a named pipe, and that passphrases showed as they were typed. Each is fixed, with a test. Of the dependency advisories, four remain in Proton's pinned OpenPGP and SRP libraries; the [release history](../CHANGELOG.md) names them.

**Tests that failed once under load, and why.** Each had failed once or twice in full runs on the lab machines and passed alone. The causes were found by making the failure happen on purpose, or by catching it again with every computer's log kept. Two were faults in DA Drive; the rest were tests looking a moment too soon.

- *A change another computer made stayed held.* The test of change records between two computers, in an encrypted folder, waited 90 s for a file that never came. The cause was in DA Drive, not in the test: a computer whose sync folders are all encrypted never learned from the Drive's change feed that another computer had written its records, because the folder's own encryption passes on only what has a name of that folder's. It read the records once, shortly after holding a change, and then only every five minutes. On the busy machine the other computer's record arrived just after that one reading. No file was at risk: the change stayed held, and could be shown as held, for up to five minutes longer than it should. With the record written two seconds late on purpose the fault showed every time; it is fixed, and a test holds that order. [Test](../tests/DADrive.Core.Tests/EncryptedFolderSyncTests.cs)
- *A file another computer made never arrived.* With change records on and two sync folders, a folder tree made on one computer reached the other without its file, twice in thirteen full runs. This too was DA Drive's fault, and an older one: a held change, once recorded, is put back into the Drive's change feed for the sync engines, and it was dropped from there as soon as any folder's look at the feed told of a change of the same item. For a folder a step behind in the feed, that was the very change that had been held. The file then stayed held, unsaid, until its folder was next read in full (at a restart, for one); the same had been seen live on 5 December. It is dropped now only for a newer change. Twenty-eight full runs since, on the six machines, did not show it again. [Test](../tests/DADrive.Core.Tests/SharedChangeFeedTests.cs)
- *The folder watcher reported a change nobody made.* Here the watcher was right and the test's set-up was wrong. A test wrote a file, closed it and then started watching; another test starting a program at that instant held the file open in the new process for a moment, so the kernel told of its closing only after watching had begun. With programs started beside it on purpose this happened 46 times in 300, and never in 300 without. No program is started any more while a test prepares a watched folder. [Test](../tests/DADrive.Sync.Linux.Tests/WatcherHarnessTests.cs)
- *Two tests that looked a moment too soon,* each once in twenty-eight full runs: one took "ready" for "passed on" where the second follows the first by an instant, and one read a note in the instant before it was taken back. They wait for the thing itself now.

**On real accounts and desktops.**

- *Taking over from RC.9.* On Fedora with GNOME, signed in to a test account and syncing an encrypted folder of 1,302 files, a build of this code was opened while RC.9 ran, as a user updating would. RC.9 made way; the new version resumed the session, unlocked the account's keys with the new crypto library, and settled with no warnings. Every file was unchanged, by SHA-256. A new 3 MB file and a note saved twice then went up, and came back from the Drive, downloaded and checked, byte for byte (the note in its second version).
- *A first run, as the README gives it.* On Cinnamon (X11), GNOME on Ubuntu, KDE Plasma and Hyprland, a build of this code was started by the README's own lines, in an empty home folder on the Test Drive: the checksum checked, the programs were copied out and verified, the window opened, the service started, and `status` answered, with no warning in the logs. The same with `APPIMAGE_EXTRACT_AND_RUN=1`, for a system without FUSE. The one fault it showed is fixed: `status` said `NotSyncing` before sign-in.
- *An update on a real account, with change records on.* After the update the sync folders said they were up to date for a minute and more, while files another computer had made meanwhile were still to come; they then came whole. The cause was found with a test in the same proportions: the files were held for the instant it takes to read the other computer's records, and the look at the Drive asked for when they were passed on came too soon after the first to be allowed, so they waited for the next regular look. They now come about twenty seconds after the start, and the folder says it is syncing until they have. [Test](../tests/DADrive.Core.Tests/ChangeRecordsSyncTests.cs)
- *Signing in.* The step that opens the browser was run against each desktop's own portal: on KDE Plasma, Hyprland and GNOME (Fedora and Ubuntu) it opened the browser. On each, the portal refuses a program that has kept itself out of crash dumps, which is why the window asks for the dark or light look before it does.
- *Version.* Requests carry `external-drive-dadrive@1.0.0-beta+1`, in the form Proton's SDK asks third-party apps to use.

### Not yet known

- **Beta.3's editor changes on real accounts.** The key-based editor check and the setting to be asked about editors were tested against the stand-in server only. They were not yet tried with two real accounts, as beta.2's editor check was. How Proton spells a member's address when it differs from the one invited is not known either; tying an invitation to its address for good waits for that.
- **Notifications on a real account.** The notice of a new invitation is tested against the stand-in and in the app's own tests, not yet with an invitation from a real account.
- **Thumbnails made by Proton's own apps.** Fetching a thumbnail by its version was checked on a real account with one DA Drive made; a picture shared to the test account from another had none on Proton to fetch.
- **Older notes below.** The rest of this page describes the RC.9 runs and reviews. Their tests all ran again for each beta and passed; where the first beta changed what those reviews looked at (the guard for encrypted folders, the damage check, sharing), the change was reviewed as described above, not by the RC.9 reviews.

## What ran, and where

Every machine ran the same five suites, 2,269 tests, built once and copied to each. The lab machines are virtual machines with 4 CPUs and 6 GB of memory, except the two Mint machines. Each machine ran all five suites side by side: the build machine and the four virtual machines at the same time, then the second Mint machine, which hosts two of them, on its own. The counts are of the last full run for 1.3.0-beta.1, on 18 December after the security fixes, with the main suite from its run again on all six once the one fault it found was fixed.

| Machine | Desktop | File system | Passed | Skipped | Failed under load, then passed |
| --- | --- | --- | ---: | ---: | ---: |
| Linux Mint 22.3, kernel 7.0 (the build machine) | Cinnamon | ext4 | 2,238 | 31 | 0 |
| Linux Mint 22.3, kernel 7.0 | Cinnamon | ext4 | 2,238 | 31 | 1 |
| Ubuntu 26.04 LTS, kernel 7.0 | GNOME | ext4 | 2,239 | 30 | 0 |
| Fedora Workstation 44, kernel 7.3, SELinux enforcing | GNOME | btrfs | 2,251 | 18 | 1 |
| CachyOS, kernel 7.3 | KDE Plasma | btrfs | 2,247 | 22 | 0 |
| Omarchy (Arch), kernel 7.2 | Hyprland | btrfs | 2,251 | 18 | 0 |

In the full run, a test of a Proton Doc's placeholder failed on every machine: a real fault of a fix made the day before (the placeholder was compared with the empty document and taken for an edit), fixed and passing since. On the second Mint machine an archive overwrite case also failed once; its message was lost, and twelve runs of its class there, and the next full run of the main suite, passed. In the main suite's run again, one test failed on Fedora: it slept ten seconds and then looked for a refused upload, which a loaded machine had not tried yet; it now waits for it, and passed three times there. The runs before, and their failures, are under [Since 1.2.0-beta.1](#since-120-beta1). The keyring and mount-namespace runs below were not repeated for this release.

| Suite | Tests | What it exercises |
| --- | ---: | --- |
| [Linux file layer](../tests/DADrive.Sync.Linux.Tests) | 183 | Real files, directory events, names and permissions, replacing files, and desktop Trash. |
| [Sync engine](../tests/DADrive.Sync.EngineTests) | 224 | Proton’s sync engine with DA Drive’s Linux file layer. Local and remote edits, renames, conflicts, holds and restarts. |
| [Secrets](../tests/DADrive.Secrets.Tests) | 32 | Storing and reopening accounts and keys, handling damaged vault data, and dealing with a locked or unavailable keyring. |
| [Core service](../tests/DADrive.Core.Tests) | 1,516 | Sign-in, transfers, sharing, encryption, integrity checks, restores and the background service. The Proton test server lets us control the order of writes and replies. |
| [Desktop app](../tests/DADrive.App.Tests) | 314 | Screens, confirmations, transfer status, starting the service and handing off between app versions. |

**Failures under load** (in the runs for beta.1). No test failed on either Mint machine. On the four virtual machines, a few tests failed when all five suites ran at once while the two Mint-hosted VMs also shared their host with that host’s own run: a wait ran out, or the service answered late. Every test that failed passed when its class ran again alone on the same machine. A first run on all six at once had more such failures (up to 26 on Ubuntu). Three of them were faults in the tests themselves, and were fixed before the run above: one gave a sync of 120 files a fixed 90 seconds although it was still progressing steadily, one compared a time stamped when its helper was loaded, and one wrote to a program that read nothing. A few tests fail this way on more than one machine and are being made to wait for what they need rather than for a time. [Test runner](../tests/run-all.sh)

**What skips, and where it ran instead.** The skips are tests that need something the run does not set up: a private keyring, a private mount namespace, btrfs, Python’s `cryptography` package, or a user who cannot read everything. Run separately:

- **Keyring**, with a private GNOME Keyring and with a session bus that never answers: all 18 cases passed on both Mint machines, Ubuntu, Fedora and Omarchy. CachyOS uses KDE’s wallet, which the keyring runner does not set up, so it was not run there. [Keyring runner](../tests/run-keyring-tests.sh)
- **Mounts**, inside a private mount namespace: bind mounts inside and across sync folders, the disk a folder is on, and the recovery tools on a file system where names differing only in case collide. All passed on both Mint machines, CachyOS, Omarchy and Fedora. Ubuntu 26.04 does not let an ordinary user make such a namespace, so they were not run there. [Bind-mount tests](../tests/DADrive.Sync.EngineTests/MountInsideTests.cs) · [Recovery tests](../tests/DADrive.Core.Tests/FolderRecoveryTests.cs)
- **btrfs**: a sync folder that is a btrfs subvolume, an item in a subvolume made inside another, and a snapshot swapped into the place of a running sync folder ran on the three btrfs machines and passed. [Snapshot test](../tests/DADrive.Sync.EngineTests/RootReplacedTests.cs)
- **The Python reader** ran on both Mint machines and Ubuntu. The other three have no `cryptography` package installed, so its tests skipped there.

**The packaged program on each desktop.** The RC.9 AppImage was started on the five lab machines, each in a private home folder with the Test Drive, so that no keyring was opened and nothing was sent to Proton. On every one it mounted with FUSE, copied its programs out and checked them, started its sync service, answered `dadrive status`, and opened its window in the running desktop: Cinnamon, GNOME on Wayland (twice), KDE Plasma on Wayland and Hyprland, the window through XWayland where the desktop is Wayland.

**Encryption and offline recovery.** We compared encrypted names and file contents byte for byte with test vectors made with Google Tink, and checked name encryption against RFC 5297 and Project Wycheproof vectors. We also opened encrypted directories and ZIPs with the C# recovery command and the separate Python reader. Those tests check empty files, lengths on either side of an encryption segment boundary, long names, altered data and partial input. Successfully opening a file proves its contents authenticated with the folder key. It cannot establish that the download contains every expected file or its newest version. [Test-vector provenance](../tests/DADrive.Core.Tests/EncryptionVectors/README.md) · [Format tests](../tests/DADrive.Core.Tests/EncryptionFormatTests.cs) · [Independent reader tests](../tests/DADrive.Core.Tests/ReferenceScriptTests.cs)

**When a server response is wrong.** The stand-in lets us return incomplete listings, unverified metadata or a previously seen revision without using anyone’s account. We check whether the affected item is held, whether its last local copy survives and whether other files can still sync. In one test, a user accepts an unverified file, its name later changes, and the new change is held again. Separate process and screen tests exercise lost service connections, cancellation and status reporting. [Verification tests](../tests/DADrive.Core.Tests/HostileServerTests.cs) · [Held-item decisions](../tests/DADrive.Core.Tests/AcceptHeldItemTests.cs) · [Service timeouts](../tests/DADrive.Core.Tests/ServiceWaitsTests.cs) · [App connection tests](../tests/DADrive.App.Tests/ServiceConnectionTests.cs)

**Scale and real accounts.** In an opt-in run, the client uploaded 60,000 files totalling 120 GB, in 3,000 folders, using real cryptography and a local stand-in for Proton. After a restart, each file still had one revision and nothing uploaded again. In a separate live KDE trial, the client discovered 20,480 small files while downloading 512 others. All 512 downloads matched the sources by SHA-256. We stopped the upload workload after observing 415 distinct completions. The scale run measured client behavior without internet latency, and the live run sampled concurrent transfers. [Scale harness](../tests/DADrive.Core.Tests/ScaleTests.cs) · [Mixed-transfer harness](../tests/DADrive.Core.Tests/MixedTransferTests.cs)

Ordinary sync, conflicts, sign-in and the integrity controls were tried across two real Proton accounts. The encrypted-folder trial was narrower. On one computer with one real account, empty files, long multilingual names and files up to 300 MB came back byte for byte. The trial also interrupted an upload and recovered after removing the local folder key. Later, on a real account, a second computer added an encrypted folder that a first computer had uploaded, and received every file whole. Public sharing links were exercised with a real account, including opening a link as a visitor. Invitations between two real accounts worked both ways: on 8 December the test account invited another account to a folder as an editor, that account read the file in it and shared a picture back, and DA Drive accepted the invitation, checked its signature and downloaded the picture whole (an earlier invitation had been tried on 6 December). A ZIP of a new encrypted folder downloaded in Proton’s web app showed only unreadable names and the folder’s header; the C# recovery command and the Python reader each opened it, and both results matched all 25 files and the empty folder byte for byte, including 255-byte, Japanese, emoji and case-twin names. Three computers on one real account (Linux Mint, Fedora and CachyOS, on RC.9, with change records on) then synced one encrypted folder together: changes made on each reached the others byte for byte, deletions went to each computer’s desktop Trash, the same file saved on two of them at once was kept twice on all three, an upload whose service was killed half way arrived once and whole, a removal of 150 files was held on each computer until confirmed there, a change made while one computer kept no records was held on the other two until accepted, and a same-size edit with its time put back was held as possible damage and put right with Restore from Drive. At the end the folder was identical on all three. [Account coverage](../README.md#where-it-stands) · [Encrypted-folder trial](../MANUAL.md#encrypted-folders) · [Sharing trial](desktop-sharing-drive-plan.md#stages)

**The shipped program.** The beta's AppImage is published with its SHA-256 in a `.sha256` file beside it. The checksum cannot be written on this page: the file is built from the commit this page is part of, and names it. It was built twice from that commit and the two files compared, as every release is, the second time from a fresh clone at another path with its own home folder, package caches and Proton sources fetched and built from nothing. The figures that follow are RC.9's, whose runs the rest of this page describes: its AppImage was 56,613,368 bytes with SHA-256 `4d8520d07b1db6957b614ff328a8a03590bcb1f5fcc3da876fd8f3d93b5ac8e9`, and it built byte-identically twice from its commit: once in the working checkout from clean, and once from a fresh clone at another path with its own home folder, package caches and Proton sources fetched and built from nothing. The build checks the AppImage runtime against its pinned SHA-256 and Proton’s sources against the pinned commits and the project’s patches before it starts. On each lab machine above, the image copied its programs out and checked them against the list of files made when it was built before running them. Reproducing the eventual public binary requires building its own tag and comparing its published checksum. [Upstream pins](../build/upstream.lock) · [Source-tree verifier](../build/check-upstream.sh) · [AppImage build check](../build/check-appimage.sh) · [Build requirements](../README.md#the-appimage)

## How we reviewed 199 ways sync can fail

We drew up 199 scenarios from documented sync failures across several products and from DA Drive’s own design. Each went through a source review of the Linux client and its pinned Proton engine. Uncertain cases and findings judged medium or high severity received another trace or a lab exercise. Reports about other products suggested questions to test on DA Drive. These scenarios overlap. For example, crossing a mount boundary and destroying a backup mounted beneath the sync folder led to one underlying fix. [Research on OneDrive, Dropbox and Google Drive](research/sync-failures-onedrive-dropbox-google-drive.md) · [Research on Proton Drive, Seafile and other clients](research/sync-failures-proton-seafile-and-others.md)

The **initial assessment on 6 December** found **105 guarded**, **28 needing a change**, **36 limitations**, **24 outside the feature set**, and **6 unresolved**. “Guarded” means the reviewers identified a protection for the stated scenario in source or in a lab run. The 28 are scenario counts. They include two high-severity entries for the same bind-mount defect. The nine main corrective findings received fixes and regression checks. For several, we restored the old behavior and saw the new test fail. Some lower-priority items were documented, partly addressed or deferred. Later checks of RC.8 found additional ways past some protections; RC.9 closes them, as described below.

| Catalogue entries | What could go wrong | What we tested, changed or documented |
| --- | --- | --- |
| **1–14 · Choosing the folder and account** | A missing disk looks empty, another volume takes its place, or two pairs end up managing the same tree. | Swapped in an actual btrfs snapshot and moved remote folders inside each other. The client checks filesystem identity as well as folder identity and pauses overlapping pairs. A recognized earlier snapshot offers a choice of which side to bring up to date. [Root replacement](../tests/DADrive.Sync.EngineTests/RootReplacedTests.cs) · [Overlap](../tests/DADrive.Core.Tests/OverlappingSyncFoldersTests.cs) · [Snapshot choices](../tests/DADrive.Core.Tests/EarlierCopyTests.cs) |
| **15–35 · Seeing all changes** | A partial listing looks complete, a watcher misses a rename, or an editor replaces a file with different bytes of the same size and timestamp. | Replayed editor backup-and-rename saves and replaced a file while preserving its size and time. The watcher and engine now recognize the new file identity while retaining the document’s remote history. Server pagination under concurrent changes remains a limit. [Editor saves](../tests/DADrive.Sync.EngineTests/BackupSaveTests.cs) · [Same-size replacements](../tests/DADrive.Sync.EngineTests/ReplacedInPlaceTests.cs) |
| **36–51 · Deletion and retention** | One folder deletion conceals hundreds of files, a new child gets swept up, or the desktop Trash cannot take the old copy. | Removed large trees from each side and saved files inside a folder being removed. The bulk-removal limit counts descendants. A newly saved or unrecognized file can hold the folder in place. We also forced the Trash copy path to fail. The rollback and permanent-delete failures found in RC.8 are fixed in RC.9, as described below. [Bulk-removal tests](../tests/DADrive.Sync.EngineTests/MassRemovalTests.cs) · [Saves during removal](../tests/DADrive.Sync.EngineTests/SavedWhileRemovedTests.cs) |
| **52–69 · Conflicts and stale decisions** | Two devices edit the same revision, one deletes while another edits, or a stale approval applies to different work. | Exercised edits, moves and conflict copies. Proton’s single-file rule gives an edit precedence over a competing deletion. DA Drive’s bulk-removal approval identifies the set shown to the user. History restore has its own approval path: in RC.9 each step is bound to the item as the preview showed it, and changes after the preview are shown again before anything is done. [Conflict behavior](../MANUAL.md#conflicts) · [Removal approvals](../tests/DADrive.Sync.EngineTests/RemovalGateTests.cs) · [Restore tests](../tests/DADrive.Core.Tests/RestoreTests.cs) |
| **70–94 · Names and folder structure** | Case, Unicode, duplicate names, path length or a missing parent puts a file in the wrong place. | Tried long multibyte names and recovered two folders whose names differed only in case onto a case-folding filesystem. Recovery reported the collision and kept their contents separate. Generated conflict names are shortened at whole-character boundaries. [Recovery tests](../tests/DADrive.Core.Tests/FolderRecoveryTests.cs) · [Name-length patch](../build/patches/windows-drive-0027-cut-made-up-names-by-bytes.patch) |
| **95–114 · Getting the right bytes** | An upload reads a moving target, a transfer is cut short, or authenticated bytes belong to a different revision or rendition. | Used known contents and checked what reached disk. The download path verifies block lengths and the full result against verified signed details when available. Separate tests check the encrypted-folder layer and changes during a transfer. [Signed-content tests](../tests/DADrive.Core.Tests/SignedContentTests.cs) · [Encrypted transfers](../tests/DADrive.Core.Tests/EncryptionLayerTests.cs) |
| **115–133 · Crashes, retries, limits and upgrades** | A write fails at flush, an old worker finishes after cancellation, two daemons start, or a retry consumes the last free space. | Interrupted transfers, restarted the service and contested its data-directory lock. Sync downloads reserve free space. Cross-filesystem Trash tests check copy and flush failures before removal, including the folders above a Trash made just then. A physical power cut and recovery from mixed generations of engine databases remain unverified. [File I/O tests](../tests/DADrive.Sync.Linux.Tests/FdStreamTests.cs) · [Daemon tests](../tests/DADrive.Core.Tests/DaemonProcessTests.cs) · [Trash tests](../tests/DADrive.Sync.Linux.Tests/DesktopTrashTests.cs) |
| **134–149 · Linux file types and metadata** | Links or mounts lead outside the root, hard links join a backup to a live file, or metadata disappears during recovery. | Put a same-filesystem bind mount inside a sync tree, then removed its parent on the remote side. The fix skips the mount and protects the parent. In RC.8 the cross-filesystem Trash copy lost a user extended attribute; RC.9 copies them and checks the copy has them, and repair refuses a file with other hard links. [Mount-boundary tests](../tests/DADrive.Sync.EngineTests/MountInsideTests.cs) · [Linux file layer](../tests/DADrive.Sync.Linux.Tests/LinuxFileSystemClientTests.cs) |
| **150–164 · Application data and online-only files** | A database and its journal arrive from different moments, or a placeholder gets mistaken for the document. | Tested the handling of Proton Docs and Sheets. DA Drive uses explicit placeholders for those cloud documents and stores ordinary synced files as full files. File-by-file sync cannot take a consistent snapshot of a running database, VM or repository. Close it or sync an application-consistent export. [Document tests](../tests/DADrive.Core.Tests/ProtonDocumentTests.cs) · [Document behavior](../MANUAL.md#proton-docs-and-sheets) |
| **165–179 · Sharing, keys and encrypted folders** | Moving an item changes who can read it, a key or encrypted header is lost, or an older valid version comes back. | Tested changed and missing headers, invitations, revoked access, recovery with the DA Drive code and changes from another device. Optional change records give enrolled clients a shared account of changes after their trusted starting point. Previously downloaded plaintext can survive access revocation. [Sharing tests](../tests/DADrive.Core.Tests/SharingPeopleTests.cs) · [Header tests](../tests/DADrive.Core.Tests/HeaderBindingTests.cs) · [Change records and limits](change-records.md#known-limits) |
| **180–199 · Recovery and misleading success** | A green status hides omissions, a restore mixes points in time, or a permanent action removes something the user never saw. | Compared actual file trees, bytes and remote revision IDs with what the UI and journal reported. Also tested interrupted folder downloads and long names in offline recovery. A changed Trash selection and an incorrect historical revision survived the ordinary test suite, were found in follow-up checks, and are fixed in RC.9. [Folder downloads](../tests/DADrive.Core.Tests/FolderDownloadTests.cs) · [Restore planner](../tests/DADrive.Core.Tests/RestorePlannerTests.cs) · [Drive Trash tests](../tests/DADrive.Core.Tests/DriveTrashTests.cs) |

The **six originally unresolved cases** were premature and stale server listing pages (16, 18), residual bytes after a block retry (98), recovery from inconsistent engine databases (118), durability of the cross-filesystem Trash copy (123), and memory and restart behavior at one million files (126). RC.8 added flush checks and passed a nested-btrfs functional test for 123; RC.9 also flushes the folders above a newly created Trash. No power cut was simulated. The 60,000-file scale run addresses a smaller workload than 126.

## What DA Drive changes compared with Proton Drive

Proton supplies the storage service, end-to-end encryption, digital signatures, the C# SDK, and the Windows engine that DA Drive uses for two-way sync. DA Drive supplies the Linux file layer and additional checks. The code comparisons below refer to **Proton Drive for Windows 3.1.0 and the C# SDK cs/v0.32.1**, the sources pinned for this candidate. Official web and Windows features are identified separately. These comparisons describe how specific operations work on those versions. [Pinned sources](../build/upstream.lock) · [Proton’s security design](https://proton.me/drive/security)

| When it matters | What official Proton Drive does | What DA Drive adds or changes |
| --- | --- | --- |
| **Choosing what stays on disk** | The Windows app supports folders synced from the PC and on-demand access to cloud files. Removing a synced PC folder through that app moves it to Drive trash. | DA Drive pairs a local folder with a chosen Drive folder. Ordinary synced files stay on disk. Removing the pair stops sync and keeps the files on both sides. This helps when detaching a disk, at the cost of local space. [Proton’s Windows sync guide](https://proton.me/support/proton-drive-windows-sync-folder) · [DA Drive folder controls](../MANUAL.md#sync-folders) |
| **Deletion and many simultaneous replacements** | Proton documents desktop Recycle Bin/Trash and cloud Trash for downloaded files. In the pinned Windows engine, a failed move to the Recycle Bin can trigger permanent deletion. | DA Drive disables that engine fallback, attempts to keep replaced files in desktop Trash, and pauses batches of removals or replacements above a configurable limit in either direction. A rollback failure in DA Drive’s Linux layer, found in RC.8, is fixed in RC.9 (below). [Proton’s deletion guide](https://proton.me/support/proton-drive-delete-restore-synced-files) · [Fallback patch](../build/patches/windows-drive-0003-no-permanent-deletion-fallback.patch) · [Bulk-removal tests](../tests/DADrive.Sync.EngineTests/MassRemovalTests.cs) |
| **Checking transfers and stored files** | Proton encrypts and signs files. The pinned C# SDK checks a sample of the plaintext after encrypting an upload block. | DA Drive additionally decrypts and compares the entire upload block before sending it. It keeps an encrypted local digest record and periodically rereads synced files, including files whose size and timestamp have stayed the same. The local scan can flag silent damage long after a successful transfer. It does not verify every cloud copy periodically. [Proton’s signature guide](https://proton.me/support/drive-signature-management) · [Upload check](../build/patches/sdk-0002-check-each-upload-block-in-full.patch) · [Integrity tests](../tests/DADrive.Core.Tests/IntegrityTests.cs) |
| **A change cannot be verified or explained** | Proton’s signatures authenticate the uploader and data. Its web app can flag verification problems. In the pinned Windows sync paths some verification failures are logged and processing continues. | DA Drive holds affected items while other files continue. Users can explicitly accept certain unverified parts. With change records enabled, an otherwise valid web or phone edit can also wait for review because an enrolled DA Drive computer did not record it. This adds prompts and trusts the initial state. Sharing keys are trusted on first use. [Proton’s signature guide](https://proton.me/support/drive-signature-management) · [DA Drive’s rules](../README.md#rules-this-project-holds-itself-to) · [Change records](change-records.md) |
| **Recovering an earlier state** | Proton’s web app shows earlier versions of a file and can restore one. Availability depends on which versions are retained. | Optional local Drive history records names, parents and revision IDs to preview a whole-folder restore. It can only retrieve content that still exists. Separately, optional DA Drive encrypted folders add a key controlled by the user and an offline reader. The added layer requires keeping the code and folder header, and limits what other clients can do with the encrypted contents. [Proton version history](https://proton.me/support/version-history) · [DA Drive history](../MANUAL.md#the-drive-history) · [Encrypted-folder format and recovery](encrypted-folders-format.md) |

## What the passing suite missed

A second review of RC.8 used disposable data and placed a save or disk failure between two steps of a normal operation. Twelve focused checks exercised the Linux file layer, the service and the Python reader. Three separate service scenarios exercised historical restore. Each case below is fixed in **RC.9** and has a regression test. Where the same test could run against the RC.8 code, we ran it there first and saw it fail.

| Operation | What happened in RC.8 | What RC.9 does |
| --- | --- | --- |
| **Replacing a local file with a downloaded revision** | An editor saved successfully after the downloaded file became visible. The desktop Trash then filled. Rollback restored the previous local version and cleanup removed the editor’s only saved copy. | The download is removed only if it still holds exactly what was downloaded. Anything saved into it, in place or by rename, is kept beside the file as “name (kept by DA Drive)”. [Tests](../tests/DADrive.Sync.Linux.Tests/LinuxFileSystemClientTests.cs) |
| **Permanently deleting from Drive trash** | On the stand-in Drive, one client selected a trashed empty folder. A second restored it, added a file and trashed it again. The original selection permanently removed the new file too. Deleting a parent could also permanently remove a configured sync root despite the direct-root protection. | Each item is read again just before deletion and must still be in the trash with the trash time it was shown with. A folder above a sync folder of this computer is refused, followed through the trash. Proton records trash times to the second, and the check comes a moment before the deletion, not with it. [Tests](../tests/DADrive.Core.Tests/DriveTrashTests.cs) |
| **Copying to Trash on another filesystem** | A same-length edit that restored the old timestamp was removed after the older bytes had been copied. A separate test lost a user extended attribute without any concurrent writer. Source review also identified a missing parent-directory flush when the home Trash is first created. | The file’s status change time, which no program can set back, is compared too. User extended attributes are copied and read back; a Trash that cannot keep them is not used. The folders above a newly created Trash are flushed. [Tests](../tests/DADrive.Sync.Linux.Tests/DesktopTrashTests.cs) |
| **Repairing a damaged file** | Repair could overwrite an edit made after the backup or change a hard-linked backup outside the sync folder. With a 1 MiB input, one simulated unreadable 4 KiB sector and a genuinely full backup filesystem, the salvage routine also blanked **764 KiB of readable input** in the recovery copy. | Only read errors count as unreadable: a backup that cannot be written stops the repair, and the backup is on disk before the file is touched. A save during repair leaves the file as saved, still held. A file with other hard links is refused. [Tests](../tests/DADrive.Sync.Linux.Tests/ContentRestorerTests.cs) |
| **Restoring from Drive history** | A preview could trash a file renamed since approval or include a newly arrived child. After a concurrent save, the journal could certify a different revision as restored. Source review also found that restore could overlook a hold created by change records. | Each step is bound to its item as previewed (place, name, version, and a folder’s contents), and anything changed is shown again first. The journal records the revision the upload returned. Changes held by change records, and the folders they are in, are left alone. [Tests](../tests/DADrive.Core.Tests/RestoreTests.cs) |
| **Running offline recovery or Test Drive** | The Python reader could overwrite a file another process created in its new output directory. Separately, opening Test Drive could change the desktop integration used by a real profile. | The reader never replaces a file at its destination (it uses a rename that refuses to, or a hard link). Test Drive neither reads nor writes desktop integration. [Recovery tests](../tests/DADrive.Core.Tests/FolderRecoveryTests.cs) · [Desktop tests](../tests/DADrive.App.Tests/DocumentFileTypesTests.cs) |

The local rollback and repair defects were in DA Drive. For permanent deletion, Proton’s pinned SDK accepts item IDs without an expected trash date or folder membership, so DA Drive’s check runs just before the request rather than as part of it. For the history error, Proton already returned the exact uploaded revision ID, and RC.9 records it. [DA Drive’s Trash checks](../src/DADrive.Core/DADriveService.Trash.cs) · [Upload wrapper](../src/DADrive.Core/Backend/ProtonAccount/ProtonDriveBrowser.cs) · [History restore](../src/DADrive.Core/DADriveService.Restore.cs)

## Running the checks yourself

To run the public tests on a prepared checkout, use `tests/run-all.sh here` on ext4 or btrfs; name other machines reachable over ssh after it to run the same build on them at the same time, and `--serial` to run one suite after another. The private keyring checks have their own runner, which also takes an ssh host. The mount tests run when their test classes are started inside `unshare -rm` (the whole suite there would run as the namespace's root, which other tests skip for). Some large-library tests are opt-in. The repo includes the source and build instructions for the stand-in, so testing daily sync behavior requires no Proton credentials. [Build and test instructions](../README.md#building-and-testing) · [Test runner](../tests/run-all.sh) · [Proton test harness](../tests/DADrive.Core.Tests/ProtonDriveHarness.cs)

## Index of the 199 scenarios

<details>
<summary>Show each scenario and its assessment on 6 December 2026</summary>

These are the original review decisions. For example, 191 and 192 were outside scope on 6 December because point-in-time restore was still being developed. The later restore checks appear above. A safeguard can also have a narrower scope than the scenario title.

### Choosing the folder and account

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 1 | Pairing a populated computer to an empty download mirror | Outside scope |
| 2 | Treating upload-only sync as a permanent archive | Outside scope |
| 3 | Matching existing files by pathname alone | Guarded |
| 4 | Pairing with the wrong same-named workspace | Guarded |
| 5 | Looking up a renamed root by its previous name | Guarded |
| 6 | Reading an empty mountpoint after its disk is unplugged | Guarded |
| 7 | Accepting a different disk at the same path | Change needed |
| 8 | Starting sync before an encrypted home is unlocked | Guarded |
| 9 | Overlapping folder pairs with competing rules | Change needed |
| 10 | Copying a source into its own descendant | Guarded |
| 11 | Two sync products managing the same folder | Limitation |
| 12 | Reinstalling and pairing a second similar-looking root | Guarded |
| 13 | Queued work surviving a change of sync direction | Outside scope |
| 14 | Cleanup on disconnect erasing pending local edits | Guarded |

### Seeing all changes

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 15 | Treating a failed directory read as empty | Guarded |
| 16 | Mistaking a short or first page for the end of a listing | Unresolved |
| 17 | Entries shifting between pages during listing | Change needed |
| 18 | A stale listing hiding a recent upload | Unresolved |
| 19 | Advancing past a failed change event | Change needed |
| 20 | Resuming too far ahead after a cursor expires | Guarded |
| 21 | A filesystem event queue overflowing during import | Guarded |
| 22 | New children appearing before a directory is watched | Guarded |
| 23 | Missing changes between initial scanning and watching | Guarded |
| 24 | An editor’s save-by-rename splitting file history | Change needed |
| 25 | Missing a replacement with unchanged size and time | Change needed |
| 26 | Ignoring a user’s save while suppressing the client’s own writes | Guarded |
| 27 | A same-size edit occurring within the clock’s resolution | Limitation |
| 28 | A sampled comparison missing changes in the middle | Guarded |
| 29 | Reuse of a previously deleted file identity | Change needed |
| 30 | An exclusion rule hiding ordinary project files | Limitation |
| 31 | Skipping hidden or extensionless files | Guarded |
| 32 | Treating unreadable, locked or large files as already handled | Guarded |
| 33 | Omitting items exposed through a different Drive listing | Outside scope |
| 34 | A linked or network root failing to deliver filesystem events | Guarded |
| 35 | Reusing a failed comparison after remote state changes | Guarded |

### Deletion and retention

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 36 | Replicating an accidental deletion before it can be undone | Limitation |
| 37 | Counting a whole deleted folder as one file | Guarded |
| 38 | Slow successive deletions slipping under a bulk limit | Limitation |
| 39 | Applying an old deletion to a newly recreated name | Guarded |
| 40 | A long-offline device missing an expired deletion record | Guarded |
| 41 | A deletion taking effect again after a restore | Guarded |
| 42 | Removing a shortcut and deleting its target | Limitation |
| 43 | Mistaking revoked access for deletion | Outside scope |
| 44 | Treating a new exclusion as a remote removal | Outside scope |
| 45 | Removing a source before a cross-volume copy is complete | Guarded |
| 46 | Recursive cleanup taking a child created after approval | Change needed |
| 47 | Treating partial batch failure as complete success | Guarded |
| 48 | No usable desktop Trash on the relevant filesystem | Guarded |
| 49 | Same-named items colliding in Trash | Guarded |
| 50 | Sensitive copies surviving a user’s deletion | Limitation |
| 51 | Retention policies expiring remote data | Limitation |

### Conflicts and stale decisions

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 52 | Two offline devices editing the same revision | Guarded |
| 53 | Choosing a winner using a skewed clock | Guarded |
| 54 | Different files created at the same path | Guarded |
| 55 | One device deleting while another edits | Limitation |
| 56 | A rename competing with an edit | Guarded |
| 57 | Concurrent moves to different parents | Guarded |
| 58 | Removing a folder while an offline device adds a child | Change needed |
| 59 | A file becoming a folder while another device edits the file | Guarded |
| 60 | A planned download becoming stale | Guarded |
| 61 | Uploads committing in reverse order | Guarded |
| 62 | Cloned devices sharing an identity and counters | Guarded |
| 63 | Treating agreement between peers as evidence of freshness | Guarded |
| 64 | An automatic text merge changing meaning | Outside scope |
| 65 | A generated conflict name already being taken | Guarded |
| 66 | Conflict copies generating more conflicts | Guarded |
| 67 | An offline peer undoing conflict resolution | Guarded |
| 68 | Treating another editor’s lock as global | Change needed |
| 69 | Applying a batch approval beyond its intended scope | Guarded |

### Names and folder structure

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 70 | Two names differing only in letter case | Change needed |
| 71 | Losing a case-only rename | Guarded |
| 72 | Different Unicode spellings collapsing on another filesystem | Guarded |
| 73 | Locale-dependent case matching | Guarded |
| 74 | A Linux filename containing invalid text bytes | Guarded |
| 75 | Distinct names becoming identical during sanitization | Guarded |
| 76 | Ambiguous or repeated filename escaping | Guarded |
| 77 | Reserved names and stripped trailing characters | Guarded |
| 78 | A generated or encrypted filename exceeding the byte limit | Change needed |
| 79 | A restore exceeding path or nesting limits | Guarded |
| 80 | Temporary names colliding during a rename or swap | Guarded |
| 81 | Same-named siblings on the provider | Guarded |
| 82 | Losing directory structure during download | Guarded |
| 83 | Stripping or duplicating the outer directory during import | Guarded |
| 84 | Treating a shared text prefix as a shared folder | Guarded |
| 85 | Rejecting a valid name that begins with two dots | Guarded |
| 86 | Mistaking a received name for local path syntax | Guarded |
| 87 | Misidentifying a move from equal size or checksum | Guarded |
| 88 | Parent and child moves arriving out of order | Guarded |
| 89 | Placing an item in the wrong folder when its parent is missing | Change needed |
| 90 | Empty directories disappearing | Guarded |
| 91 | Cycles or missing parents in a folder hierarchy | Guarded |
| 92 | A rename generating a new identity and breaking history | Guarded |
| 93 | Merging into an existing folder unexpectedly | Guarded |
| 94 | Visually confusing names obscuring a conflict | Guarded |

### Getting the right bytes

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 95 | Uploading an in-place edit halfway through | Change needed |
| 96 | Capturing an empty file between truncation and rewrite | Guarded |
| 97 | Accepting a short read or write as complete | Guarded |
| 98 | A shorter replacement inheriting trailing bytes | Unresolved |
| 99 | Size or offset handling failing only on large files | Guarded |
| 100 | Missing, duplicated or reordered transfer blocks | Guarded |
| 101 | Resuming a download against a different revision | Guarded |
| 102 | Applying a delta to the wrong base | Outside scope |
| 103 | Reusing the wrong file through deduplication | Guarded |
| 104 | Reclaiming a block still in use | Limitation |
| 105 | Verifying delivery without verifying file contents | Guarded |
| 106 | Receiving a preview instead of the original | Change needed |
| 107 | Text conversion altering binary contents | Outside scope |
| 108 | Accepting an incomplete compressed or encrypted stream | Guarded |
| 109 | Treating a multipart identifier as a content hash | Outside scope |
| 110 | Reusing cached bytes from a different account or revision | Guarded |
| 111 | Acknowledging an upload before it can be read back | Limitation |
| 112 | Duplicating an operation after its commit reply is lost | Limitation |
| 113 | Exposing an unfinished download at the final name | Guarded |
| 114 | An application continuing to write through an old open handle | Limitation |

### Crashes, retries, limits and upgrades

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 115 | Losing a rename despite flushing the file data | Change needed |
| 116 | Recording success before the work is committed | Guarded |
| 117 | Filesystem state advancing beyond the journal after a crash | Guarded |
| 118 | Recovering from damaged, stale or mismatched state databases | Unresolved |
| 119 | A worker continuing after pause, sign-out or unpairing | Change needed |
| 120 | Two daemons operating the same folder pair | Change needed |
| 121 | Cancellation removing someone else’s replacement at a staging name | Guarded |
| 122 | A user file matching the client’s temporary naming pattern | Guarded |
| 123 | Copying between filesystems and removing the only complete source | Unresolved |
| 124 | Exhausting blocks, inodes or quota during a write | Guarded |
| 125 | Missing an error reported only at flush or close | Change needed |
| 126 | Exhausting memory during a very large listing | Unresolved |
| 127 | A rate limit or persistent error starving other transfers | Guarded |
| 128 | Abandoning a whole retry pass after scattered failures | Guarded |
| 129 | Leaving too little disk space for other work | Change needed |
| 130 | An upgrade changing name, exclusion or identity rules | Change needed |
| 131 | An older client misreading newer state | Change needed |
| 132 | Queued operations and settings migrating inconsistently | Guarded |
| 133 | A restored VM resuming an old queue and clock | Limitation |

### Linux file types and metadata

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 134 | Following a symbolic link outside the intended tree | Guarded |
| 135 | A symbolic link changing between inspection and write | Guarded |
| 136 | Converting links to ordinary files or machine-specific targets | Guarded |
| 137 | Losing distinct names for a hard-linked file | Limitation |
| 138 | Changing hard-link relationships on restore | Guarded |
| 139 | Expanding sparse holes into allocated data | Limitation |
| 140 | Losing extended attributes, streams or resource forks | Change needed |
| 141 | Losing ownership, group or access-control lists | Change needed |
| 142 | Losing or granting execution rights and security flags | Limitation |
| 143 | Rounding or changing significant file times | Guarded |
| 144 | Reading a pipe, socket or device as an ordinary file | Guarded |
| 145 | Treating a junction or provider shortcut as a directory or file | Guarded |
| 146 | Applying only part of an update to a read-only tree | Limitation |
| 147 | Expanding compressed, deduplicated or shared storage | Limitation |
| 148 | Crossing a mount boundary during a recursive operation | Change needed |
| 149 | Setting directory restrictions before its children are restored | Guarded |

### Application data and online-only files

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 150 | Separating a live SQLite database from its journal | Limitation |
| 151 | Capturing a VM disk during guest writes | Limitation |
| 152 | Mixing generations of a media library or project bundle | Limitation |
| 153 | Publishing a manifest before all its files arrive | Limitation |
| 154 | Syncing lock or editor recovery files into another session | Limitation |
| 155 | Receiving Git references and objects out of order | Limitation |
| 156 | Losing cloud-document features through export | Guarded |
| 157 | Uploading an online-only placeholder as an empty file | Outside scope |
| 158 | Evicting a file before its edit is acknowledged | Outside scope |
| 159 | Confusing local space reclamation with deletion everywhere | Outside scope |
| 160 | Claiming a pinned folder is available offline too early | Outside scope |
| 161 | Backing up placeholder stubs as complete files | Outside scope |
| 162 | Hydrating an entire online-only tree during a scan | Outside scope |
| 163 | Changing a revision while its placeholder is hydrated | Outside scope |
| 164 | Deselection hiding pending edits | Outside scope |

### Sharing, keys and encrypted folders

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 165 | A move inheriting wider sharing permissions | Outside scope |
| 166 | Access surviving a move back to a private folder | Outside scope |
| 167 | Copying a reference when independent content was expected | Guarded |
| 168 | Moving content across accounts or encryption boundaries | Guarded |
| 169 | Treating a missing encryption header as a plain folder | Limitation |
| 170 | Attaching authenticated content to the wrong parent | Limitation |
| 171 | Accepting an authentic but stale revision as current | Limitation |
| 172 | Key rotation leaving devices or folders out of step | Outside scope |
| 173 | Losing the only recovery key or metadata | Limitation |
| 174 | Deleting plaintext before encrypted recovery is verified | Guarded |
| 175 | Leaving plaintext in local working files or diagnostics | Guarded |
| 176 | Exposing names, sizes or relationships outside encrypted content | Limitation |
| 177 | A disconnected device retaining access to its local copy | Outside scope |
| 178 | Refreshing a session under the wrong identity | Guarded |
| 179 | Uploading silent damage or ransomware changes as ordinary edits | Limitation |

### Recovery and misleading success

| No. | Scenario | Initial assessment |
| ---: | --- | --- |
| 180 | Reporting success while unreadable or excluded items are missing | Limitation |
| 181 | Showing completion before verification or commit | Guarded |
| 182 | Hiding one paused folder or expired share behind a global status | Guarded |
| 183 | Counting files while missing folders or contents in a download | Guarded |
| 184 | A preview becoming stale before confirmation | Change needed |
| 185 | Displaying too little path information to identify an item | Change needed |
| 186 | Confusing stop-sync, free-space and delete actions | Guarded |
| 187 | Starting version coverage too late or covering only one direction | Guarded |
| 188 | Expiring the last good revision while a device is offline | Limitation |
| 189 | Syncing the recovery store back into the live tree | Guarded |
| 190 | Restoring history over a newer unsynced edit | Guarded |
| 191 | Mixing different moments in a folder restore | Outside scope |
| 192 | Applying present-day names or locations to old content | Outside scope |
| 193 | Merging a restore into existing files and leaving unwanted extras | Guarded |
| 194 | Immediately propagating damage from a peer after restore | Limitation |
| 195 | Losing access to the service, reader or key needed for recovery | Guarded |
| 196 | Running out of space while resuming a nearly complete recovery | Limitation |
| 197 | Recovering bytes without enough history to reconstruct their paths | Guarded |
| 198 | Logging intended work as completed or losing the relevant log | Limitation |
| 199 | Treating a mounted backup as part of the live sync tree | Change needed |

</details>
