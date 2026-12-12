// SPDX-License-Identifier: GPL-3.0-or-later
//
//! `dadrive-docs-reader`: merges the opened updates of one Proton Doc into the document's tree, for DA Drive.
//!
//! The updates come on standard input (each a 4-byte big-endian length and then its bytes, as DA Drive frames them),
//! the tree goes to standard output as JSON, and the exit status is the answer (0, or one of the library's: see
//! src/lib.rs). It reads nothing else, and writes nothing else: no file, no network.
//!
//! It is a program of its own so that a document can end nothing but it. yrs reads what a document's authors wrote as
//! deep and as large as they wrote it, and some of that cannot be refused before it is read: a value nested deep
//! enough runs the stack out, and one made of very many small values takes many times its size in memory. So this
//! process limits itself before it reads a byte (its memory, its processor time, no core file), and DA Drive ends it
//! if it has not answered in time. Whatever ends it, DA Drive says the document could not be read.

use std::io::{Read, Write};

/// The most memory the reader may map. Measured (12 December 2026): a document read in full takes some tens of
/// megabytes; yrs takes about 48 bytes for a value an update writes in one, so updates within the size DA Drive hands
/// over can ask for over ten gigabytes. Past this limit the reader ends, and DA Drive says the document is too large.
const MOST_MEMORY_BYTES: u64 = 1536 * 1024 * 1024;

/// The most processor time it may use, in seconds: a real document takes well under one.
const MOST_SECONDS: u64 = 120;

#[repr(C)]
struct Limit {
    now: u64,
    most: u64,
}

// As on x86-64 Linux, the only target this is built for.
const RLIMIT_CPU: i32 = 0;
const RLIMIT_CORE: i32 = 4;
const RLIMIT_AS: i32 = 9;

extern "C" {
    fn setrlimit(resource: i32, limit: *const Limit) -> i32;
}

fn limit(resource: i32, most: u64) -> bool {
    unsafe { setrlimit(resource, &Limit { now: most, most }) == 0 }
}

fn main() {
    // Without its limits it does not read anything: they are what makes it safe to run.
    if !(limit(RLIMIT_CORE, 0) && limit(RLIMIT_AS, MOST_MEMORY_BYTES) && limit(RLIMIT_CPU, MOST_SECONDS)) {
        std::process::exit(5);
    }

    let mut framed = Vec::new();
    let read = std::io::stdin().lock().take(dadrive_docs::MOST_FRAMED_BYTES as u64 + 1).read_to_end(&mut framed);
    if read.is_err() {
        std::process::exit(1);
    }

    match dadrive_docs::tree_of_framed(&framed) {
        Ok(tree) => {
            let mut out = std::io::stdout().lock();
            if out.write_all(&tree).and_then(|()| out.flush()).is_err() {
                std::process::exit(5);
            }
        }
        Err(code) => std::process::exit(code),
    }
}
