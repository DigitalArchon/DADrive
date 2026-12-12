// SPDX-License-Identifier: GPL-3.0-or-later
//
// The way of telling programs that watch the mount of changes made behind it (a child process that makes the change
// again through the mount, which the mount answers without doing anything) is that of kosidhar/proton-drive-linux
// (native-vfs/src/unlinker.rs, MIT, (c) 2026 Gautam Chauhan).

//! Programs that watch a folder of the mount (a file manager showing it) are told by the kernel only of what goes
//! through the mount: what DA Drive changes in the store behind it (a file that came from the Drive, one removed there)
//! they would never hear of. So each such change is announced: a child process makes it again through the mount (makes
//! the name, or removes it), and the mount, which knows the child, answers it as done without touching the store. The
//! kernel then tells the watchers, as of any change.
//!
//! The child is started before the mount opens /dev/fuse, and never holds it: whatever it waits on in the kernel ends
//! when the mount ends. It ends with the helper (its parent's death is a signal to it) or at the end of its input.

use std::io::{self, BufRead, BufReader, Write};
use std::os::fd::AsRawFd;
use std::os::unix::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, ChildStdout, Command, Stdio};
use std::time::Duration;

use serde_json::{json, Value};

/// How the helper runs as the child: `dadrive-mount --announce <mount point>`.
pub const SUBCOMMAND: &str = "--announce";

/// How long an announcement may take; one that does not end in time is let go of (the change is real all the same).
const LIMIT: Duration = Duration::from_secs(5);

/// What the child does.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Op {
    /// A file made: the name is made through the mount (mknod).
    File,
    /// A folder made (mkdir).
    Folder,
    /// A name gone: removed through the mount (unlink, or rmdir for a folder).
    Gone { folder: bool },
}

/// The helper's end of the child.
pub struct Announcer {
    child: Child,
    input: ChildStdin,
    output: BufReader<ChildStdout>,
}

impl Announcer {
    /// Starts the child: this same program, as it is running.
    pub fn start(mount_point: &Path) -> io::Result<Announcer> {
        let mut child = Command::new("/proc/self/exe")
            .arg(SUBCOMMAND)
            .arg(mount_point)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::inherit())
            .spawn()?;
        let input = child.stdin.take().expect("piped");
        let output = BufReader::new(child.stdout.take().expect("piped"));
        Ok(Announcer { child, input, output })
    }

    pub fn pid(&self) -> u32 {
        self.child.id()
    }

    /// Has the child make the change through the mount, in the folder `dir` (below the mount's top) whose inode number
    /// is `folder`. Whether it was made; never longer than the limit.
    pub fn announce(&mut self, op: Op, dir: &str, folder: u64, name: &str) -> bool {
        let (op, is_folder) = match op {
            Op::File => ("file", false),
            Op::Folder => ("folder", true),
            Op::Gone { folder } => ("gone", folder),
        };
        let mut line = json!({ "op": op, "dir": dir, "folderInode": folder, "name": name, "isFolder": is_folder }).to_string();
        line.push('\n');
        if self.input.write_all(line.as_bytes()).and_then(|()| self.input.flush()).is_err() {
            return false;
        }

        let mut ready = libc::pollfd { fd: self.output.get_ref().as_raw_fd(), events: libc::POLLIN, revents: 0 };
        if self.output.buffer().is_empty() && unsafe { libc::poll(&mut ready, 1, LIMIT.as_millis() as libc::c_int) } <= 0 {
            // Not answered in time: the child is ended, and a new one started for the next.
            let _ = self.child.kill();
            return false;
        }

        let mut answer = String::new();
        matches!(self.output.read_line(&mut answer), Ok(n) if n > 0) && answer.trim() == "1"
    }

    pub fn is_alive(&mut self) -> bool {
        matches!(self.child.try_wait(), Ok(None))
    }
}

impl Drop for Announcer {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

/// The child: takes one change at a time from its input, makes it through the mount, says 1 or 0.
pub fn child_main(mount_point: PathBuf) -> ! {
    unsafe {
        // Ends when the helper ends, however it ends.
        libc::prctl(libc::PR_SET_PDEATHSIG, libc::SIGKILL);
        libc::umask(0);
    }

    let stdin = io::stdin();
    let mut out = io::stdout();
    for line in stdin.lock().lines() {
        let Ok(line) = line else { break };
        let done = serde_json::from_str::<Value>(&line).ok().is_some_and(|request| make(&mount_point, &request));
        if out.write_all(if done { b"1\n" } else { b"0\n" }).and_then(|()| out.flush()).is_err() {
            break;
        }
    }
    std::process::exit(0);
}

fn make(mount_point: &Path, request: &Value) -> bool {
    let (Some(op), Some(dir), Some(folder), Some(name)) = (
        request.get("op").and_then(Value::as_str),
        request.get("dir").and_then(Value::as_str),
        request.get("folderInode").and_then(Value::as_u64),
        request.get("name").and_then(Value::as_str),
    ) else {
        return false;
    };
    if name.is_empty() || name.contains('/') || name == "." || name == ".." || dir.split('/').any(|part| part == "..") {
        return false;
    }

    let path = if dir.is_empty() { mount_point.to_path_buf() } else { mount_point.join(dir) };
    let Ok(cpath) = std::ffi::CString::new(path.as_os_str().as_bytes()) else { return false };
    let Ok(cname) = std::ffi::CString::new(name) else { return false };
    let fd = unsafe { libc::open(cpath.as_ptr(), libc::O_PATH | libc::O_DIRECTORY | libc::O_CLOEXEC) };
    if fd < 0 {
        return false;
    }

    // Only in the folder meant: one put in its place meanwhile is left alone.
    let mut st: libc::stat = unsafe { std::mem::zeroed() };
    let same = unsafe { libc::fstat(fd, &mut st) } == 0 && st.st_ino == folder;
    let result = same
        && match op {
            "file" => (unsafe { libc::mknodat(fd, cname.as_ptr(), libc::S_IFREG | 0o644, 0) }) == 0,
            "folder" => (unsafe { libc::mkdirat(fd, cname.as_ptr(), 0o755) }) == 0,
            "gone" => {
                let is_folder = request.get("isFolder").and_then(Value::as_bool) == Some(true);
                (unsafe { libc::unlinkat(fd, cname.as_ptr(), if is_folder { libc::AT_REMOVEDIR } else { 0 }) }) == 0
            }
            _ => false,
        };
    unsafe { libc::close(fd) };
    result
}
