#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Opens a DA Drive encrypted folder without DA Drive.

Given your DA Drive code and an encrypted folder downloaded from Proton Drive (the zip file Proton's web app gives, or
that zip unpacked), this writes the plain files and folders to a new folder. It needs Python 3.8 or later and the
`cryptography` package (version 37 or later), which every Linux distribution carries; nothing of DA Drive's.

    python3 dadrive-decrypt.py DOWNLOAD OUTPUT [--header TEXT]

  DOWNLOAD   the zip file, or a folder, holding the encrypted folder
  OUTPUT     a folder that does not exist yet: the plain files are written there
  --header   the folder's header from your recovery sheet, if the download has no ".dadrive-encrypted" file

The code is asked for on the terminal and not shown (or read from standard input when that is not a terminal). It is
never given on the command line, where other users of the computer could read it.

The format is described in docs/encrypted-folders-format.md. This script is written from that description alone, and
DA Drive's own tests run it against what DA Drive encrypts: a user's files must never be readable by DA Drive only.
"""

import argparse
import base64
import getpass
import os
import stat
import struct
import sys
import unicodedata
import zipfile
import zlib

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM, AESSIV
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

HEADER_NAME = ".dadrive-encrypted"
HEADER_SIZE = 82
SEGMENT = 1 << 20
TAG = 16
FILE_HEADER = 40
CROCKFORD = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"


class NotOpened(Exception):
    pass


def hkdf(key, length, salt, info):
    return HKDF(hashes.SHA256(), length, salt, info).derive(key)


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


def open_header(code, header):
    """"DADRE" | version 1 | folder ID (16) | nonce (12) | AES-256-GCM(folder key) with its tag (48)."""
    if len(header) != HEADER_SIZE or header[:5] != b"DADRE":
        raise NotOpened("That is not the header of an encrypted folder.")
    if header[5] != 1:
        raise NotOpened("This encrypted folder was made by a newer version of DA Drive than this script knows.")
    wrapping_key = hkdf(code, 32, b"DA Drive", b"folder keys v1")
    try:
        folder_key = AESGCM(wrapping_key).decrypt(header[22:34], header[34:], header[:22])
    except InvalidTag:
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

    def __init__(self, parts, is_folder, opener=None, problem=None):
        self.parts, self.is_folder, self.opener, self.problem = parts, is_folder, opener, problem


def zip_items(path):
    """The zip as Proton's web app gives it. Read as it is: an encrypted name can be longer than a file system holds."""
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
            items.append(Item(parts, name.endswith("/"), lambda info=info: archive.open(info)))
    return items


def folder_items(path):
    """The zip unpacked. Links are not followed, and only plain files are read: an encrypted folder holds nothing else."""
    items = []

    def unreadable(error):
        relative = os.path.relpath(error.filename, path)
        items.append(Item(relative.split(os.sep), True, problem="it could not be read: nothing in it was opened"))

    for where, folders, names in os.walk(path, onerror=unreadable):
        relative = os.path.relpath(where, path)
        parts = [] if relative == "." else relative.split(os.sep)
        for name in folders + names:
            full = os.path.join(where, name)
            mode = os.lstat(full).st_mode
            if stat.S_ISLNK(mode):
                items.append(Item(parts + [name], False, problem="a link, which no encrypted folder holds"))
            elif stat.S_ISDIR(mode):
                items.append(Item(parts + [name], True))
            elif stat.S_ISREG(mode):
                items.append(Item(parts + [name], False, lambda full=full: open(full, "rb")))
            else:
                items.append(Item(parts + [name], False, problem="not a file"))
    return items


def printable(name):
    """A name from the download, for a message: nothing that could act on a terminal or change how the line reads."""
    name = name if len(name) <= 300 else name[:300] + "…"
    return "".join("?" if unicodedata.category(c) in ("Cc", "Cf", "Zl", "Zp") else c for c in name)


def read_header_text(text):
    compact = "".join(text.split())
    if len(compact) != 110 or not all(c.isascii() and (c.isalnum() or c in "-_") for c in compact):
        raise NotOpened("That is not a header from a recovery sheet.")
    return base64.urlsafe_b64decode(compact + "==")


def main():
    parser = argparse.ArgumentParser(description="Opens a DA Drive encrypted folder downloaded from Proton Drive.")
    parser.add_argument("download", help="the zip file, or a folder, holding the encrypted folder")
    parser.add_argument("output", help="a folder that does not exist yet, in one that does")
    parser.add_argument("--header", help="the folder's header from your recovery sheet")
    arguments = parser.parse_args()

    if os.path.lexists(arguments.output):
        sys.exit(f"{arguments.output} is already there: give a folder that does not exist yet.")

    try:
        try:
            listed = folder_items(arguments.download) if os.path.isdir(arguments.download) else zip_items(arguments.download)
        except (OSError, zipfile.BadZipFile) as problem:
            raise NotOpened(f"{arguments.download} could not be read: {problem}")

        typed = getpass.getpass("Your DA Drive code: ") if sys.stdin.isatty() else sys.stdin.readline()
        code = parse_code(typed)

        # The encrypted folder is the one holding the header file (a file, never a link to one); with a header from
        # the recovery sheet and none in the download, it is the download itself, or the one folder at its top.
        headers = [item for item in listed if item.parts[-1] == HEADER_NAME and item.opener and not item.is_folder]
        found = min(headers, key=lambda item: len(item.parts)) if headers else None
        if arguments.header:
            header = read_header_text(arguments.header)
        elif found:
            try:
                with found.opener() as stream:
                    header = stream.read(HEADER_SIZE + 1)
            except (OSError, zipfile.BadZipFile, zlib.error) as problem:
                raise NotOpened(f"The download's {HEADER_NAME} file could not be read. Give the folder's header from your recovery sheet with --header.")
        else:
            raise NotOpened(f"There is no {HEADER_NAME} file in the download. Give the folder's header from your recovery sheet with --header.")
        folder = Folder(*open_header(code, header))
    except NotOpened as problem:
        sys.exit(str(problem))

    if found:
        top = found.parts[:-1]
    else:
        tops = {item.parts[0] for item in listed}
        top = []
        if len(tops) == 1 and all(len(item.parts) > 1 or item.is_folder for item in listed):
            # One folder at the top: the encrypted folder itself, unless its name is one of the folder's own names.
            try:
                folder.name(next(iter(tops)))
            except NotOpened:
                top = [tops.pop()]

    # Private to the user, and only if nothing is there: what is written here is what the encryption was for.
    try:
        os.mkdir(arguments.output, 0o700)
    except OSError as problem:
        sys.exit(f"{arguments.output} cannot be made: {problem.strerror}.")

    # Each encrypted name met, once, by the folder it is in: (folder's number, name) to (its own number, plain name).
    names, opened, skipped = {}, 0, []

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
        if not inside or item is found:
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
            target = os.path.join(arguments.output, *plain)
            if item.is_folder:
                os.makedirs(target, exist_ok=True)
                continue
            os.makedirs(os.path.dirname(target), exist_ok=True)
            if os.path.lexists(target):
                raise NotOpened("another item of the download has the same name")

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
                os.rename(partial, target)
                made = False
                opened += 1
            finally:
                if made:
                    os.remove(partial)
        except NotOpened as problem:
            skipped.append((shown, str(problem)))
        except (OSError, zipfile.BadZipFile, zlib.error) as problem:
            skipped.append((shown, f"could not be read or written ({type(problem).__name__})"))

    print(f"{opened} file(s) written to {arguments.output}.")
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
