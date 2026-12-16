// SPDX-License-Identifier: GPL-3.0-or-later

//! The helper's line to DA Drive's service: its standard input and output, one JSON object per line,
//! followed by exactly N raw bytes for a range reply with "bytes":N. Only the service
//! that started the helper holds the other ends, so nothing else can ask anything of it, or be asked.
//!
//! Sent to the service:
//! - `{"fetch":ID,"inode":N,"path":"a/b","pid":P,"program":"name","video":true}`: a program opens a file whose content is not here.
//! - `{"read":ID,"video":OPEN,"offset":N,"size":COUNT}`: read a range from a streaming open.
//! - `{"empty":ID,"inode":N,"path":"a/b"}`: a program opens such a file only to replace it.
//! - `{"givenUp":ID}`: the program that asked no longer waits (it was killed, or ended).
//! - `{"writing":N,"open":true}`: a program has a file open for writing (false: the last one closed it).
//! - `{"mounted":true}` once the mount answers.
//!
//! Sent by the service:
//! - `{"id":ID,"done":true}`: the file's content is here, and checked.
//! - `{"id":ID,"video":SIZE}`: read by range until givenUp for this open.
//! - `{"id":ID,"bytes":N}`: the next N bytes answer a read.
//! - `{"id":ID,"errno":E}`: it is not, and the program is told E.
//! - `{"id":ID,"progress":true}`: the fetch goes on (the helper's limit on waiting starts again).
//! - `{"changed":{"parent":N,"name":"x","inode":M,"gone":false}}`: DA Drive changed the store behind the mount.
//! - `{"refresh":true}`: it changed more than it holds word of: everything the kernel knows may have changed.
//! - `{"quit":true}`: unmount and end.

use std::collections::{HashMap, VecDeque};
use std::io::{self, BufRead, Read, Write};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Condvar, Mutex};

use serde_json::{json, Value};

/// What the service says of one fetch.
pub enum Answer {
    Done,
    Video(u64),
    Data(Vec<u8>),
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

/// The most requests (a fetch, a file to empty) held for a service that is not reading them; more are refused, and
/// the program that opened the file is told to try again.
const MOST_LINES: usize = 1024;

/// The most bytes of lines held for the service (a request carries the file's path).
const MOST_BYTES: usize = 1024 * 1024;

/// The most files whose writing began or ended that are held for the service at once.
const MOST_WRITING: usize = 16 * 1024;

/// What is still to be written to the service. Bounded, whatever the service does: it is another process, and one
/// that has stopped reading must not make this one grow.
#[derive(Default)]
struct Outbox {
    lines: VecDeque<String>,
    bytes: usize,
    /// Files whose writing began or ended, by inode: the last word for each (the service wants to know how a file is
    /// now, not each time it changed).
    writing: HashMap<u64, bool>,
    /// A file's writing could not be held: said once, until there is room again.
    writing_lost: bool,
}

impl Outbox {
    /// A request, which can be refused: false when no more is held.
    fn request(&mut self, line: String) -> bool {
        if self.lines.len() >= MOST_LINES || self.bytes + line.len() > MOST_BYTES {
            return false;
        }
        self.must(line);
        true
    }

    /// A line that is never refused: there is at most one for each request taken (the program gave it up), and one
    /// for the mount.
    fn must(&mut self, line: String) {
        self.bytes += line.len();
        self.lines.push_back(line);
    }

    /// Whether the word was kept. One not kept leaves the service as it is with a file still held from upload for a
    /// while (it lets go of it by itself), or one that goes up while it is written, as before the service knew of writers.
    fn writing(&mut self, inode: u64, open: bool) -> bool {
        if let Some(last) = self.writing.get_mut(&inode) {
            *last = open;
            return true;
        }
        if self.writing.len() >= MOST_WRITING {
            let first = !self.writing_lost;
            self.writing_lost = true;
            if first {
                crate::say("the service is not reading: which files are being written is no longer all kept for it");
            }
            return false;
        }
        self.writing.insert(inode, open);
        true
    }

    fn is_empty(&self) -> bool {
        self.lines.is_empty() && self.writing.is_empty()
    }

    /// Everything held, as the bytes to write: the lines in their order, then how each file is being written.
    fn take(&mut self) -> Vec<u8> {
        let mut bytes = Vec::with_capacity(self.bytes + self.writing.len() * 48);
        for line in self.lines.drain(..) {
            bytes.extend_from_slice(line.as_bytes());
        }
        for (inode, open) in self.writing.drain() {
            bytes.extend_from_slice(json!({ "writing": inode, "open": open }).to_string().as_bytes());
            bytes.push(b'\n');
        }
        self.bytes = 0;
        self.writing_lost = false;
        bytes
    }
}

pub struct Link {
    /// What is to be said to the service, written by a thread of its own: nothing that answers the kernel ever waits
    /// on the service reading it (a service that stops reading fills the pipe, and a write into a full pipe waits).
    out: Arc<(Mutex<Outbox>, Condvar)>,
    next: AtomicU64,
    waiting: Mutex<HashMap<u64, Sender<Answer>>>,
}

/// The longest line taken from the service: a change notice is a few hundred bytes.
const MOST_LINE: usize = 64 * 1024;

impl Link {
    pub fn new() -> Arc<Link> {
        let out = Arc::new((Mutex::new(Outbox::default()), Condvar::new()));
        let held = out.clone();
        std::thread::Builder::new()
            .name("to-service".into())
            .spawn(move || {
                let mut stdout = io::stdout();
                loop {
                    let bytes = {
                        let mut outbox = held.0.lock().unwrap_or_else(|e| e.into_inner());
                        while outbox.is_empty() {
                            outbox = held.1.wait(outbox).unwrap_or_else(|e| e.into_inner());
                        }
                        outbox.take()
                    };
                    // A service that no longer reads is ending: the line closing ends the helper too.
                    if stdout.write_all(&bytes).and_then(|()| stdout.flush()).is_err() {
                        break;
                    }
                }
            })
            .expect("a thread can be started");
        Arc::new(Link { out, next: AtomicU64::new(1), waiting: Mutex::new(HashMap::new()) })
    }

    fn with_outbox<T>(&self, then: impl FnOnce(&mut Outbox) -> T) -> T {
        let result = then(&mut self.out.0.lock().unwrap_or_else(|e| e.into_inner()));
        self.out.1.notify_one();
        result
    }

    fn line(message: Value) -> String {
        let mut line = message.to_string();
        line.push('\n');
        line
    }

    pub fn mounted(&self) {
        self.with_outbox(|out| out.must(Self::line(json!({ "mounted": true }))));
    }

    /// Asks the service for something of a file; the answers come on the receiver, until one that is not progress.
    /// None when the service has not read what was asked of it before: nothing more is held for it.
    fn ask(&self, message: impl FnOnce(u64) -> Value) -> Option<(u64, Receiver<Answer>)> {
        let id = self.next.fetch_add(1, Ordering::Relaxed);
        let (sender, receiver) = mpsc::channel();
        self.waiting.lock().unwrap_or_else(|e| e.into_inner()).insert(id, sender);
        let line = Self::line(message(id));
        if !self.with_outbox(|out| out.request(line)) {
            self.waiting.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
            return None;
        }
        Some((id, receiver))
    }

    /// Asks for a file's content.
    pub fn fetch(&self, inode: u64, path: &str, pid: u32, program: &str, video: bool) -> Option<(u64, Receiver<Answer>)> {
        self.ask(|id| json!({ "fetch": id, "inode": inode, "path": path, "pid": pid, "program": program, "video": video }))
    }

    /// `to` is none for a name that is not valid text: one sync never holds. `link`: a second name for the file.
    pub fn check_move(&self, from: &str, to: Option<&str>, directory: bool, link: bool) -> Option<(u64, Receiver<Answer>)> {
        self.ask(|id| json!({ "moveCheck": id, "from": from, "to": to, "directory": directory, "link": link }))
    }

    pub fn range(&self, video: u64, offset: u64, size: u32) -> Option<(u64, Receiver<Answer>)> {
        self.ask(|id| json!({ "read": id, "video": video, "offset": offset, "size": size }))
    }

    /// Asks for a file whose content is not here to be made an empty file of the user's (a program replaces it).
    pub fn empty(&self, inode: u64, path: &str) -> Option<(u64, Receiver<Answer>)> {
        self.ask(|id| json!({ "empty": id, "inode": inode, "path": path }))
    }

    /// A program opened a file for writing (the first), or closed the last such: it is not uploaded meanwhile.
    pub fn writing(&self, inode: u64, open: bool) {
        self.with_outbox(|out| out.writing(inode, open));
    }

    /// The program no longer waits: the service may stop, unless another waits for the same file.
    pub fn give_up(&self, id: u64) {
        self.waiting.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
        self.with_outbox(|out| out.must(Self::line(json!({ "givenUp": id }))));
    }

    /// Fails every fetch still waiting: the service is gone.
    fn fail_all(&self) {
        let waiting: Vec<Sender<Answer>> = self.waiting.lock().unwrap_or_else(|e| e.into_inner()).drain().map(|(_, s)| s).collect();
        for sender in waiting {
            let _ = sender.send(Answer::Failed(libc::EIO));
        }
    }

    /// Reads the service's lines until it says to end, or its line closes. Run on a thread of its own.
    pub fn read(&self, changed: &dyn Fn(Change), refresh: &dyn Fn()) -> Ending {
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

            if message.get("refresh").and_then(Value::as_bool) == Some(true) {
                refresh();
                continue;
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

            // Consume the entire payload even if the request has since been given up.
            let answer = if let Some(length) = message.get("bytes") {
                let Ok(bytes) = read_bytes(&mut input, length) else {
                    self.fail_all();
                    return Ending::LineClosed;
                };
                Answer::Data(bytes)
            } else if let Some(size) = message.get("video").and_then(Value::as_u64) {
                Answer::Video(size)
            } else if message.get("done").and_then(Value::as_bool) == Some(true) {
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

fn read_bytes(input: &mut impl Read, length: &Value) -> io::Result<Vec<u8>> {
    let count = length.as_u64().filter(|n| *n > 0 && *n <= u64::from(crate::video::MAX_READ))
        .ok_or(io::ErrorKind::InvalidData)?;
    let mut bytes = vec![0; count as usize];
    input.read_exact(&mut bytes)?;
    Ok(bytes)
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn read_payload_is_bounded_and_leaves_the_next_header_intact() {
        let mut input = &b"\x00\n\xff{}\n"[..];
        assert_eq!(read_bytes(&mut input, &json!(3)).unwrap(), b"\x00\n\xff");
        assert_eq!(input, b"{}\n");
        for bad in [json!(-1), json!(0), json!(crate::video::MAX_READ + 1), json!("1")] {
            assert!(read_bytes(&mut input, &bad).is_err());
        }
        assert!(read_bytes(&mut input, &json!(4)).is_err());
    }

    #[test]
    fn requests_are_refused_past_what_is_held_and_a_given_up_one_is_still_said() {
        let mut out = Outbox::default();
        for i in 0..MOST_LINES {
            assert!(out.request(format!("{i}\n")));
        }
        assert!(!out.request("one too many\n".into()));
        out.must("given up\n".into());
        assert_eq!(out.lines.len(), MOST_LINES + 1);

        // Taken (written), there is room again.
        let bytes = out.take();
        assert!(bytes.starts_with(b"0\n1\n"));
        assert!(bytes.ends_with(b"given up\n"));
        assert!(out.is_empty());
        assert!(out.request("again\n".into()));
    }

    #[test]
    fn requests_are_refused_past_the_bytes_held() {
        let mut out = Outbox::default();
        let path = "p".repeat(4096);
        let mut taken = 0;
        while out.request(path.clone()) {
            taken += 1;
        }
        assert_eq!(taken, MOST_BYTES / 4096);
        assert!(out.bytes <= MOST_BYTES);
    }

    #[test]
    fn a_files_writing_is_held_as_its_last_word_and_no_more_files_than_the_limit() {
        let mut out = Outbox::default();
        assert!(out.writing(7, true));
        assert!(out.writing(7, false));
        assert!(out.writing(8, true));
        assert_eq!(out.writing.len(), 2);
        let text = String::from_utf8(out.take()).unwrap();
        let mut lines: Vec<&str> = text.lines().collect();
        lines.sort_unstable();
        assert_eq!(lines, [r#"{"open":false,"writing":7}"#, r#"{"open":true,"writing":8}"#]);

        for inode in 0..MOST_WRITING as u64 {
            assert!(out.writing(inode, true));
        }
        assert!(!out.writing(u64::MAX, true));
        // One already held still takes its last word.
        assert!(out.writing(3, false));
        assert_eq!(out.writing.len(), MOST_WRITING);
    }
}
