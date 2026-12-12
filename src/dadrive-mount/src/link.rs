// SPDX-License-Identifier: GPL-3.0-or-later

//! The helper's line to DA Drive's service: its standard input and output, one JSON object per line. Only the service
//! that started the helper holds the other ends, so nothing else can ask anything of it, or be asked.
//!
//! Sent to the service:
//! - `{"fetch":ID,"inode":N,"path":"a/b","pid":P,"program":"name"}`: a program opens a file whose content is not here.
//! - `{"givenUp":ID}`: the program that asked no longer waits (it was killed, or ended).
//! - `{"mounted":true}` once the mount answers.
//!
//! Sent by the service:
//! - `{"id":ID,"done":true}`: the file's content is here, and checked.
//! - `{"id":ID,"errno":E}`: it is not, and the program is told E.
//! - `{"id":ID,"progress":true}`: the fetch goes on (the helper's limit on waiting starts again).
//! - `{"changed":{"parent":N,"name":"x","inode":M,"gone":false}}`: DA Drive changed the store behind the mount.
//! - `{"quit":true}`: unmount and end.

use std::collections::HashMap;
use std::io::{self, BufRead, Write};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex};

use serde_json::{json, Value};

/// What the service says of one fetch.
pub enum Answer {
    Done,
    Failed(i32),
    Progress,
}

/// A change DA Drive made in the store, not through the mount: the kernel's knowledge of it is to be dropped.
pub struct Change {
    pub parent: u64,
    pub name: Vec<u8>,
    pub inode: u64,
    pub gone: bool,
}

/// What ends the helper: the service said so, or its line closed (it ended).
pub enum Ending {
    Asked,
    LineClosed,
}

pub struct Link {
    /// Lines for the service, written by a thread of their own: nothing that answers the kernel ever waits on the
    /// service reading them (a service that stops reading fills the pipe, and a write into a full pipe waits).
    out: Mutex<Sender<String>>,
    next: AtomicU64,
    waiting: Mutex<HashMap<u64, Sender<Answer>>>,
}

/// The longest line taken from the service: a change notice is a few hundred bytes.
const MOST_LINE: usize = 64 * 1024;

impl Link {
    pub fn new() -> Arc<Link> {
        let (sender, lines) = mpsc::channel::<String>();
        std::thread::Builder::new()
            .name("to-service".into())
            .spawn(move || {
                let mut out = io::stdout();
                for line in lines {
                    // A service that no longer reads is ending: the line closing ends the helper too.
                    if out.write_all(line.as_bytes()).and_then(|()| out.flush()).is_err() {
                        break;
                    }
                }
            })
            .expect("a thread can be started");
        Arc::new(Link { out: Mutex::new(sender), next: AtomicU64::new(1), waiting: Mutex::new(HashMap::new()) })
    }

    fn send(&self, message: Value) {
        let mut line = message.to_string();
        line.push('\n');
        let _ = self.out.lock().unwrap_or_else(|e| e.into_inner()).send(line);
    }

    pub fn mounted(&self) {
        self.send(json!({ "mounted": true }));
    }

    /// Asks for a file's content; the answers come on the receiver, until one that is not progress.
    pub fn fetch(&self, inode: u64, path: &str, pid: u32, program: &str) -> (u64, Receiver<Answer>) {
        let id = self.next.fetch_add(1, Ordering::Relaxed);
        let (sender, receiver) = mpsc::channel();
        self.waiting.lock().unwrap_or_else(|e| e.into_inner()).insert(id, sender);
        self.send(json!({ "fetch": id, "inode": inode, "path": path, "pid": pid, "program": program }));
        (id, receiver)
    }

    /// Asks for a file whose content is not here to be made an empty file of the user's (a program replaces it).
    pub fn empty(&self, inode: u64, path: &str) -> (u64, Receiver<Answer>) {
        let id = self.next.fetch_add(1, Ordering::Relaxed);
        let (sender, receiver) = mpsc::channel();
        self.waiting.lock().unwrap_or_else(|e| e.into_inner()).insert(id, sender);
        self.send(json!({ "empty": id, "inode": inode, "path": path }));
        (id, receiver)
    }

    /// A program opened a file for writing (the first), or closed the last such: it is not uploaded meanwhile.
    pub fn writing(&self, inode: u64, open: bool) {
        self.send(json!({ "writing": inode, "open": open }));
    }

    /// The program no longer waits: the service may stop, unless another waits for the same file.
    pub fn give_up(&self, id: u64) {
        self.waiting.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
        self.send(json!({ "givenUp": id }));
    }

    /// Fails every fetch still waiting: the service is gone.
    fn fail_all(&self) {
        let waiting: Vec<Sender<Answer>> = self.waiting.lock().unwrap_or_else(|e| e.into_inner()).drain().map(|(_, s)| s).collect();
        for sender in waiting {
            let _ = sender.send(Answer::Failed(libc::EIO));
        }
    }

    /// Reads the service's lines until it says to end, or its line closes. Run on a thread of its own.
    pub fn read(&self, changed: &dyn Fn(Change)) -> Ending {
        let stdin = io::stdin();
        let mut input = stdin.lock();
        let mut line = Vec::new();
        loop {
            line.clear();
            match read_line(&mut input, &mut line) {
                Ok(true) => {}
                Ok(false) | Err(_) => {
                    self.fail_all();
                    return Ending::LineClosed;
                }
            }

            let Ok(message) = serde_json::from_slice::<Value>(&line) else {
                crate::say("a line from the service was not understood");
                continue;
            };

            if message.get("quit").and_then(Value::as_bool) == Some(true) {
                self.fail_all();
                return Ending::Asked;
            }

            if let Some(change) = message.get("changed") {
                let parent = change.get("parent").and_then(Value::as_u64).unwrap_or(0);
                let inode = change.get("inode").and_then(Value::as_u64).unwrap_or(0);
                let gone = change.get("gone").and_then(Value::as_bool).unwrap_or(false);
                if let Some(name) = change.get("name").and_then(Value::as_str) {
                    changed(Change { parent, name: name.as_bytes().to_vec(), inode, gone });
                }
                continue;
            }

            let Some(id) = message.get("id").and_then(Value::as_u64) else {
                continue;
            };

            let answer = if message.get("done").and_then(Value::as_bool) == Some(true) {
                Answer::Done
            } else if message.get("progress").and_then(Value::as_bool) == Some(true) {
                Answer::Progress
            } else {
                let errno = message.get("errno").and_then(Value::as_i64).unwrap_or(libc::EIO as i64);
                Answer::Failed(i32::try_from(errno).ok().filter(|e| *e > 0 && *e < 4096).unwrap_or(libc::EIO))
            };

            let mut waiting = self.waiting.lock().unwrap_or_else(|e| e.into_inner());
            if matches!(answer, Answer::Progress) {
                if let Some(sender) = waiting.get(&id) {
                    let _ = sender.send(answer);
                }
            } else if let Some(sender) = waiting.remove(&id) {
                let _ = sender.send(answer);
            }
        }
    }
}

/// One line, without its line break, refused when longer than `MOST_LINE`. False at the end of the input.
fn read_line(input: &mut impl BufRead, line: &mut Vec<u8>) -> io::Result<bool> {
    loop {
        let available = input.fill_buf()?;
        if available.is_empty() {
            return Ok(false);
        }

        match available.iter().position(|b| *b == b'\n') {
            Some(at) => {
                line.extend_from_slice(&available[..at]);
                input.consume(at + 1);
                if line.len() > MOST_LINE {
                    return Err(io::Error::from_raw_os_error(libc::E2BIG));
                }
                return Ok(true);
            }
            None => {
                let length = available.len();
                line.extend_from_slice(available);
                input.consume(length);
                if line.len() > MOST_LINE {
                    return Err(io::Error::from_raw_os_error(libc::E2BIG));
                }
            }
        }
    }
}
