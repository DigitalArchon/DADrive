#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Opens a DA Drive encrypted folder without DA Drive.

Given your DA Drive code and an encrypted folder downloaded from Proton Drive (the zip file Proton's web app gives, or
that zip unpacked), this writes the plain files and folders to a new folder. It needs Python 3.8 or later and the
`cryptography` package (version 37 or later), which every Linux distribution carries; nothing of DA Drive's.

    python3 dadrive-decrypt.py DOWNLOAD OUTPUT [--header TEXT] [--no-limits]

  DOWNLOAD     the zip file, or a folder, holding the encrypted folder
  OUTPUT       a folder that does not exist yet: the plain files are written there
  --header     the folder's header from your recovery sheet, if the download has no ".dadrive-encrypted" file
  --no-limits  for a download of more than a million items (by default one that lists more, or would open to more
               than its own size, is stopped: a download made to fill your disk looks like that)

The code is asked for on the terminal and not shown (or read from standard input when that is not a terminal). It is
never given on the command line, where other users of the computer could read it.

The format is described in docs/encrypted-folders-format.md. This script is written from that description alone, and
DA Drive's own tests run it against what DA Drive encrypts: a user's files must never be readable by DA Drive only.
"""

import argparse
import base64
import ctypes
import errno
import getpass
import os
import stat
import struct
import sys
import unicodedata
import zipfile
import zlib

from cryptography.exceptions import InvalidTag, UnsupportedAlgorithm
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM, AESSIV
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

HEADER_NAME = ".dadrive-encrypted"
HEADER_SIZE = 82
PASSPHRASE_HEADER_SIZE = 91
SEGMENT = 1 << 20
TAG = 16
FILE_HEADER = 40
CROCKFORD = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"
MOST_ITEMS = 1_000_000
HEADERS_TRIED = 64
PASSPHRASE_HEADERS_TRIED = 8  # each one is stretched with Argon2id, a second or more
WHAT_OPENED_MEANS = (
    "Every name and every content written is one DA Drive encrypted for this folder with your code. "
    "What this cannot tell: whether each content was the one under that name (whoever made the download could have "
    "swapped two files' contents), whether a file is its newest version, and whether anything is missing. "
    "Check what matters against what you remember.")


class NotOpened(Exception):
    pass


def hkdf(key, length, salt, info):
    return HKDF(hashes.SHA256(), length, salt, info).derive(key)


def first_line(stream, limit=16384):
    """The code from standard input: its first line without its end (\\n or \\r\\n). What follows is not read.

    At most 16,384 UTF-8 bytes, as DA Drive's own recovery command reads (Passphrase.MostBytesRead)."""
    line = stream.readline(limit + 2).removesuffix(b"\n").removesuffix(b"\r")
    if len(line) > limit:
        raise NotOpened("The first line of standard input is longer than any code or passphrase.")
    return line.decode("utf-8")


def parse_code(typed):
    """Eight groups of four letters and digits (Crockford's base 32): 160 bits."""
    value, bits, out = 0, 0, bytearray()
    for raw in typed.upper():
        if raw in " -\t\r\n":
            continue
        c = {"O": "0", "I": "1", "L": "1"}.get(raw, raw)
        digit = CROCKFORD.find(c)
        if digit < 0:
            raise NotOpened("That is not a DA Drive code: it has eight groups of four letters and digits.")
        value = (value << 5) | digit
        bits += 5
        if bits >= 8:
            bits -= 8
            out.append(value >> bits)
            value &= (1 << bits) - 1
    if len(out) != 20 or bits != 0:
        raise NotOpened("That is not a DA Drive code: it has eight groups of four letters and digits.")
    return bytes(out)


def passphrase_key(typed, salt, as_typed=False):
    # NFC, as DA Drive takes a passphrase. as_typed: the text as given, for a header DA Drive 1.0.0-rc.11 wrote (its
    # service could not normalize, and stretched a passphrase typed in decomposed form as it was typed).
    password = (typed if as_typed else unicodedata.normalize("NFC", typed)).encode("utf-8")
    try:
        from cryptography.hazmat.primitives.kdf.argon2 import Argon2id
        return Argon2id(salt=salt, length=32, iterations=3, lanes=1, memory_cost=262144).derive(password)
    except (ImportError, UnsupportedAlgorithm):
        # Older distributions provide the same algorithm through the system's libargon2.
        import ctypes
        import ctypes.util
        library = ctypes.util.find_library("argon2")
        if not library:
            raise NotOpened("This passphrase needs Argon2id support from Python cryptography or the system libargon2.")
        derive = ctypes.CDLL(library).argon2id_hash_raw
        derive.argtypes = [ctypes.c_uint32] * 3 + [ctypes.c_void_p, ctypes.c_size_t] * 3
        derive.restype = ctypes.c_int
        result = ctypes.create_string_buffer(32)
        if derive(3, 262144, 1, password, len(password), salt, len(salt), result, 32):
            raise NotOpened("Argon2id could not derive the folder key.")
        return result.raw


def open_header(typed, header):
    if len(header) < 6 or header[:5] != b"DADRE":
        raise NotOpened("That is not the header of an encrypted folder.")
    version = header[5]
    if version == 1 and len(header) == HEADER_SIZE:
        wrapping_key = hkdf(parse_code(typed), 32, b"DA Drive", b"folder keys v1")
        bound = 22
    elif version == 2 and len(header) == PASSPHRASE_HEADER_SIZE:
        if header[22:31] != struct.pack("<IIB", 262144, 3, 1):
            raise NotOpened("This encrypted folder was made by a newer version of DA Drive than this script knows.")
        wrapping_key = passphrase_key(typed, header[6:22])
        bound = 31
    elif version not in (1, 2):
        raise NotOpened("This encrypted folder was made by a newer version of DA Drive than this script knows.")
    else:
        raise NotOpened("That is not the header of an encrypted folder.")
    try:
        folder_key = AESGCM(wrapping_key).decrypt(header[bound:bound+12], header[bound+12:], header[:bound])
    except InvalidTag:
        folder_key = None
        if version == 2 and unicodedata.normalize("NFC", typed) != typed:
            try:
                folder_key = AESGCM(passphrase_key(typed, header[6:22], as_typed=True)).decrypt(
                    header[bound:bound+12], header[bound+12:], header[:bound])
            except InvalidTag:
                pass
        if folder_key is None:
            raise NotOpened("The code does not open this folder: it was made with another code, or its header was changed.")
    return folder_key, header[6:22]


class Folder:
    def __init__(self, folder_key, folder_id):
        self.content_key = hkdf(folder_key, 32, folder_id, b"content v1")
        self.siv = AESSIV(hkdf(folder_key, 64, folder_id, b"names v1"))
        self.content_associated = b"DA Drive content v1" + folder_id
        self.name_associated = b"DA Drive name v1" + folder_id

    def name(self, encrypted):
        """A name: AES-SIV, written as base64url (plain names up to 175 bytes) or in the denser form (longer ones)."""
        if not encrypted:
            raise NotOpened("no name")
        if 0x4E00 <= ord(encrypted[0]) <= 0x8DFF:
            sealed = undense(encrypted)
            long_form = True
        else:
            try:
                sealed = base64.urlsafe_b64decode(encrypted + "=" * (-len(encrypted) % 4))
            except (ValueError, UnicodeEncodeError):
                raise NotOpened("not an encrypted name")
            if base64.urlsafe_b64encode(sealed).rstrip(b"=").decode() != encrypted:
                raise NotOpened("not an encrypted name")
            long_form = False
        length = len(sealed) - 16
        if length < 1 or length > 255 or long_form != (length > 175):
            raise NotOpened("not an encrypted name")
        try:
            plain = self.siv.decrypt(sealed, [self.name_associated]).decode("utf-8")
        except (InvalidTag, UnicodeDecodeError):
            raise NotOpened("not a name encrypted for this folder")
        if plain in (".", "..") or "/" in plain or "\0" in plain:
            raise NotOpened("not a name a folder can hold")
        return plain

    def content(self, read, write):
        """Content: a 40-byte header, then segments of 1 MiB (the header is part of the first), each AES-256-GCM."""
        first = read(SEGMENT)
        if len(first) < FILE_HEADER + TAG or first[0] != FILE_HEADER:
            raise NotOpened("not an encrypted file")
        salt, prefix = first[1:33], first[33:40]
        gcm = AESGCM(hkdf(self.content_key, 32, salt, self.content_associated))
        segment, index = first[FILE_HEADER:], 0
        while True:
            following = read(SEGMENT)
            last = not following
            if index > 0 and last and len(segment) <= TAG:
                raise NotOpened("cut short")
            nonce = prefix + struct.pack(">I", index) + (b"\x01" if last else b"\x00")
            try:
                write(gcm.decrypt(nonce, segment, None))
            except InvalidTag:
                raise NotOpened("changed, cut short, or not encrypted for this folder")
            if last:
                return
            segment, index = following, index + 1


def undense(text):
    """14 bits to the character (U+4E00 plus the bits); after the last byte a 1 bit, then zeros."""
    bits = ""
    for c in text:
        value = ord(c) - 0x4E00
        if not 0 <= value < 1 << 14:
            raise NotOpened("not an encrypted name")
        bits += f"{value:014b}"
    bits = bits.rstrip("0")
    if not bits.endswith("1") or (len(bits) - 1) % 8 or len(text) * 14 - len(bits) >= 14:
        raise NotOpened("not an encrypted name")
    bits = bits[:-1]
    return bytes(int(bits[i:i + 8], 2) for i in range(0, len(bits), 8))


_libc = ctypes.CDLL(None, use_errno=True)
_renameat2 = getattr(_libc, "renameat2", None)
if _renameat2 is not None:
    _renameat2.argtypes = (ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint)
    _renameat2.restype = ctypes.c_int
AT_FDCWD = -100
RENAME_NOREPLACE = 1
TAKEN = "something else made a file of that name in the output folder meanwhile: it was left as it is"


def move_into_place(partial, target):
    """Gives a finished file its name, never in place of anything that has it: a file another program made there
    meanwhile stays as it is, and this one is not written (as the C# command does)."""
    if _renameat2 is not None:
        if _renameat2(AT_FDCWD, os.fsencode(partial), AT_FDCWD, os.fsencode(target), RENAME_NOREPLACE) == 0:
            return
        error = ctypes.get_errno()
        if error == errno.EEXIST:
            raise NotOpened(TAKEN)
        if error not in (errno.EINVAL, errno.ENOSYS):
            raise OSError(error, os.strerror(error), target)
    # A disk or system that cannot rename without replacing: a second name, which is never given in place of another.
    try:
        os.link(partial, target)
    except FileExistsError:
        raise NotOpened(TAKEN) from None
    except OSError as problem:
        if problem.errno in (errno.EPERM, errno.EOPNOTSUPP, errno.ENOTSUP, errno.EMLINK):
            raise NotOpened("the disk it goes to cannot put a file in place without the risk of replacing one of the "
                            "same name: open the download onto a Linux file system (ext4, btrfs)") from None
        raise
    os.remove(partial)


def read_fully(stream):
    def read(size):
        parts, left = [], size
        while left:
            part = stream.read(left)
            if not part:
                break
            parts.append(part)
            left -= len(part)
        return b"".join(parts)
    return read


class Item:
    """One entry of the download: its path as the download has it, and how to read it."""

    def __init__(self, parts, is_folder, opener=None, problem=None, size=0):
        self.parts, self.is_folder, self.opener, self.problem, self.size = parts, is_folder, opener, problem, size


MOST_DIRECTORY_BYTES = 256 * 1024 * 1024


def zip_directory_size(path):
    """How many entries a zip says it holds, and how large its list of them is, read from its end before the list is.

    zipfile reads the whole list into memory when it opens a zip: one made to hold millions of entries used up the
    memory before the limit on them was asked (review of rc.12). ZIP64's larger fields are read where the zip has them.
    """
    with open(path, "rb") as f:
        f.seek(0, os.SEEK_END)
        end = f.tell()
        f.seek(max(0, end - 65557))
        tail = f.read()
        at = tail.rfind(b"PK\x05\x06")
        if at < 0 or len(tail) - at < 22:
            raise zipfile.BadZipFile("no end of central directory")
        entries, size = struct.unpack("<HI", tail[at + 10:at + 16])
        if entries == 0xFFFF or size == 0xFFFFFFFF:
            locator = tail.rfind(b"PK\x06\x07", 0, at)
            if locator < 0:
                raise zipfile.BadZipFile("no ZIP64 end of central directory locator")
            (record,) = struct.unpack("<Q", tail[locator + 8:locator + 16])
            f.seek(record)
            head = f.read(56)
            if len(head) < 56 or head[:4] != b"PK\x06\x06":
                raise zipfile.BadZipFile("no ZIP64 end of central directory")
            entries, size = struct.unpack("<QQ", head[32:48])
        return entries, size


def zip_items(path, most_items=None):
    """The zip as Proton's web app gives it. Read as it is: an encrypted name can be longer than a file system holds."""
    if most_items is not None:
        entries, size = zip_directory_size(path)
        if entries > most_items or size > MOST_DIRECTORY_BYTES:
            raise TooMany()
    archive = zipfile.ZipFile(path)
    items = []
    for info in archive.infolist():
        name = info.filename
        if not info.flag_bits & 0x800:
            # Without the zip's own "this is UTF-8" mark, Python reads names as an old code page. They are UTF-8.
            try:
                name = name.encode("cp437").decode("utf-8")
            except (UnicodeEncodeError, UnicodeDecodeError):
                pass
        parts = [part for part in name.split("/") if part]
        if parts:
            items.append(Item(parts, name.endswith("/"), lambda info=info: archive.open(info), size=info.file_size))
    return items


class TooMany(Exception):
    """The download lists more than the limit allows."""


def folder_items(path, most_items=None):
    """The zip unpacked. Links are not followed, and only plain files are read: an encrypted folder holds nothing else.

    The limit is held to as the folder is read, not after (review of rc.12: the whole listing was made first)."""
    items = []

    def unreadable(error):
        relative = os.path.relpath(error.filename, path)
        items.append(Item(relative.split(os.sep), True, problem="it could not be read: nothing in it was opened"))

    for where, folders, names in os.walk(path, onerror=unreadable):
        relative = os.path.relpath(where, path)
        parts = [] if relative == "." else relative.split(os.sep)
        if most_items is not None and len(items) + len(folders) + len(names) > most_items:
            raise TooMany()
        for name in folders + names:
            full = os.path.join(where, name)
            mode = os.lstat(full).st_mode
            if stat.S_ISLNK(mode):
                items.append(Item(parts + [name], False, problem="a link, which no encrypted folder holds"))
            elif stat.S_ISDIR(mode):
                items.append(Item(parts + [name], True))
            elif stat.S_ISREG(mode):
                items.append(Item(parts + [name], False, lambda full=full: open(full, "rb"), size=os.lstat(full).st_size))
            else:
                items.append(Item(parts + [name], False, problem="not a file"))
    return items


def printable(name):
    """A name from the download, for a message: nothing that could act on a terminal or change how the line reads."""
    name = name if len(name) <= 300 else name[:300] + "…"
    return "".join("?" if unicodedata.category(c) in ("Cc", "Cf", "Zl", "Zp") else c for c in name)


def read_header_text(text):
    compact = "".join(text.split())
    if len(compact) not in (110, 122) or not all(c.isascii() and (c.isalnum() or c in "-_") for c in compact):
        raise NotOpened("That is not a header from a recovery sheet.")
    return base64.urlsafe_b64decode(compact + "==")


def disable_core_dumps():
    """Exclude recovery keys and plaintext from Linux core files and piped crash collectors."""
    prctl = getattr(_libc, "prctl", None)
    if prctl is not None:
        prctl.argtypes = [ctypes.c_int] + [ctypes.c_ulong] * 4
        prctl.restype = ctypes.c_int
        if prctl(4, 0, 0, 0, 0) == 0:  # PR_SET_DUMPABLE
            return
    sys.exit("Could not disable crash dumps. Stopping before opening your data.")


def main():
    disable_core_dumps()
    parser = argparse.ArgumentParser(description="Opens a DA Drive encrypted folder downloaded from Proton Drive.")
    parser.add_argument("download", help="the zip file, or a folder, holding the encrypted folder")
    parser.add_argument("output", help="a folder that does not exist yet, in one that does")
    parser.add_argument("--header", help="the folder's header from your recovery sheet")
    parser.add_argument("--no-limits", action="store_true",
                        help="for a download of more than a million items: by default one that lists more, or that "
                             "would open to more than its own size, is stopped")
    arguments = parser.parse_args()

    if os.path.lexists(arguments.output):
        sys.exit(f"{arguments.output} is already there: give a folder that does not exist yet.")

    try:
        # A download is what whoever made it says it is. One that lists millions of entries, or says of its files that
        # they add up to more than the download itself takes (what DA Drive encrypted does not shrink), was made to.
        most_items = None if arguments.no_limits else MOST_ITEMS
        too_many = False
        try:
            listed = (folder_items(arguments.download, most_items) if os.path.isdir(arguments.download)
                      else zip_items(arguments.download, most_items))
        except TooMany:
            too_many, listed = True, []
        except (OSError, zipfile.BadZipFile, struct.error) as problem:
            raise NotOpened(f"{arguments.download} could not be read: {problem}")

        if too_many or (most_items is not None and len(listed) > MOST_ITEMS):
            raise NotOpened(f"The download lists more than {MOST_ITEMS:,} files and folders, which no folder DA Drive syncs "
                            "comes near. Nothing was opened. If the download really is yours, run this again with --no-limits.")
        most_bytes = (float("inf") if arguments.no_limits
                      else sum(item.size for item in listed) if os.path.isdir(arguments.download)
                      else os.path.getsize(arguments.download))

        typed = getpass.getpass("Your DA Drive code: ") if sys.stdin.isatty() else first_line(sys.stdin.buffer)

        # The header: the one given (from the recovery sheet), or else a file of the header's name in the download
        # that this code opens. Each such file is tried, the nearest the top first: one put above the real folder,
        # or beside it, is passed over and does not stand in the way of the real one.
        headers = sorted((item for item in listed if item.parts[-1] == HEADER_NAME and item.opener and not item.is_folder),
                         key=lambda item: len(item.parts))[:HEADERS_TRIED]
        found, folder, first_problem = None, None, None
        if arguments.header:
            folder = Folder(*open_header(typed, read_header_text(arguments.header)))
        elif not headers:
            raise NotOpened(f"There is no {HEADER_NAME} file in the download. Give the folder's header from your recovery sheet with --header.")
        else:
            stretched = 0
            for candidate in headers:
                try:
                    with candidate.opener() as stream:
                        header = stream.read(PASSPHRASE_HEADER_SIZE + 1)
                    if len(header) == PASSPHRASE_HEADER_SIZE and header[:6] == b"DADRE\x02":
                        stretched += 1
                        if stretched > PASSPHRASE_HEADERS_TRIED:
                            continue
                    folder, found = Folder(*open_header(typed, header)), candidate
                    break
                except NotOpened as problem:
                    first_problem = first_problem or str(problem)
                except (OSError, zipfile.BadZipFile, zlib.error):
                    first_problem = first_problem or (f"The download's {HEADER_NAME} file could not be read. "
                                                      "Give the folder's header from your recovery sheet with --header.")
            if folder is None:
                raise NotOpened(first_problem if len(headers) == 1 else
                                f"The download holds {len(headers)} files called {HEADER_NAME}, and this code opens none of them. "
                                f"Of the first: {first_problem}")
    except NotOpened as problem:
        sys.exit(str(problem))

    # The encrypted folder's top is where the names are its own: the folder whose items' names this key opens, by
    # most items (the nearest the top if two tie). Not where a header file happens to lie: a header put somewhere else
    # in the download would otherwise move the top, and nothing would open. Where no name opens at all, it is the folder
    # the header was in, or with a header from the recovery sheet the download itself, or the one folder at its top.
    ours, places = {}, {}
    for item in listed:
        for i, part in enumerate(item.parts[:256]):
            if len(part) > 255:
                break
            if part not in ours:
                try:
                    folder.name(part)
                    ours[part] = True
                except NotOpened:
                    ours[part] = False
            if ours[part]:
                place = tuple(item.parts[:i])
                places[place] = places.get(place, 0) + 1
                break
    if places:
        top = list(min(places, key=lambda place: (-places[place], len(place))))
    elif found:
        top = found.parts[:-1]
    else:
        tops = {item.parts[0] for item in listed}
        top = [tops.pop()] if len(tops) == 1 and all(len(item.parts) > 1 or item.is_folder for item in listed) else []

    # Private to the user, and only if nothing is there: what is written here is what the encryption was for.
    try:
        os.mkdir(arguments.output, 0o700)
    except OSError as problem:
        sys.exit(f"{arguments.output} cannot be made: {problem.strerror}.")

    # Each encrypted name met, once, by the folder it is in: (folder's number, name) to (its own number, plain name).
    names, opened, skipped, taken = {}, 0, [], 0

    # The folders this run made, by their exact names. The output folder is new, so a folder there that this run did not
    # make under that name is one it made under another: on a disk that does not tell upper and lower case apart (a vfat
    # or exFAT stick), "Photos" and "photos" would be one folder, and what is in both would go into it. As the C# command.
    made_folders = set()

    def make_folders(parts):
        """Makes the folders of a path's plain parts under the output folder; refuses one this run did not make."""
        target = arguments.output
        for part in parts:
            target = os.path.join(target, part)
            if target in made_folders:
                continue
            if os.path.lexists(target):
                raise NotOpened("a folder of the same name, but for upper and lower case, is there already: "
                                "the disk it goes to does not tell such names apart")
            os.mkdir(target)
            made_folders.add(target)
        return target

    def plain_parts(parts):
        """The plain names of a path's parts, up to (not including) the first that is not a name of this folder's."""
        plain, parent = [], 0
        for part in parts:
            if len(part) > 255:
                break
            if (parent, part) not in names:
                try:
                    names[(parent, part)] = (len(names) + 1, folder.name(part))
                except NotOpened:
                    names[(parent, part)] = (len(names) + 1, None)
            parent, name = names[(parent, part)]
            if name is None:
                break
            plain.append(name)
        return plain

    for item in sorted(listed, key=lambda item: len(item.parts)):
        parts = item.parts
        if parts[:len(top)] != top:
            # The folders the encrypted folder is in are no items of it; everything else outside it is said.
            if not (item.is_folder and top[:len(parts)] == parts):
                skipped.append((printable("/".join(parts)), "it is outside the encrypted folder that was opened (the one holding the header file)"))
            continue
        inside = parts[len(top):]
        if not inside or (inside == [HEADER_NAME] and not item.is_folder and item.opener):
            # The folder itself, and the header file at its top.
            continue
        plain = plain_parts(inside) if len(inside) <= 255 else []
        shown = printable("/".join(plain + inside[len(plain):]))
        try:
            if len(inside) > 255:
                raise NotOpened("it is nested deeper than any folder DA Drive syncs")
            if len(plain) < len(inside):
                raise NotOpened("its name is not one DA Drive encrypted for this folder" if len(plain) == len(inside) - 1
                                else "it is in a folder whose name is not one DA Drive encrypted for this folder")
            if item.problem:
                raise NotOpened(item.problem)
            if item.is_folder:
                make_folders(plain)
                continue
            target = os.path.join(make_folders(plain[:-1]), plain[-1])
            if os.path.lexists(target):
                raise NotOpened("another item of the download has the same name")
            if item.size > most_bytes - taken:
                skipped.append((shown, "it and everything after it were left out: the download says it holds more than it can "
                                       "(more than its own size). If the download really is yours, run this again with --no-limits"))
                break

            # Written under another name until it has opened to its end and is on the disk: a file cut short is never
            # left as if whole. (A short name of its own: the file's may already be as long as a name can be.)
            partial = os.path.join(os.path.dirname(target), f".dadrive-partial-{os.getpid()}")
            made = False
            try:
                with item.opener() as stream, open(partial, "xb") as out:
                    made = True
                    folder.content(read_fully(stream), out.write)
                    out.flush()
                    os.fsync(out.fileno())
                move_into_place(partial, target)
                made = False
                opened += 1
                taken += item.size
            finally:
                if made:
                    os.remove(partial)
        except NotOpened as problem:
            skipped.append((shown, str(problem)))
        except (OSError, zipfile.BadZipFile, zlib.error) as problem:
            skipped.append((shown, f"could not be read or written ({type(problem).__name__})"))

    print(f"{opened} file(s) written to {arguments.output}.")
    if opened:
        print(WHAT_OPENED_MEANS)
    if skipped:
        print(f"{len(skipped)} item(s) were not opened:", file=sys.stderr)
        for name, problem in skipped:
            print(f"  {name}: {problem}", file=sys.stderr)
        sys.exit(2)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit("\nStopped. What was written so far is whole; the rest was not written.")
