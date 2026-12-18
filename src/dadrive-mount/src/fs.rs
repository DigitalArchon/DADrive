// SPDX-License-Identifier: GPL-3.0-or-later

//! The mount: DA Drive's store of an on-demand folder, passed through as it is, with one exception. A file whose
//! content is not here yet (a placeholder: an empty file in the store, its Drive size in an extended attribute) shows
//! its Drive size, and waits for the checked file, or reads verified video ranges on a separate handle. Nothing reads a
//! placeholder as a file full of zeros, and nothing sees a file while it is being fetched.
//!
//! Every item the kernel knows is held by an `O_PATH` descriptor, so a rename in the store (DA Drive's, or one made
//! through the mount) never makes the mount act on another item than the one it was given. Each item is known by the
//! inode number it has in the store, so a file ID on the mount is the file's ID in the store too.
//!
//! A process may hold only so many descriptors (524,288 where systemd sets the limit, as on Mint, Ubuntu and Fedora),
//! and the kernel forgets the items it knows only when it needs the memory: a walk through a large Drive (`find`, a
//! backup, a search) made the kernel know more items than that, and each lookup past the limit failed for the program
//! with "too many open files" (500,000 files under a limit of 300,000: 16,405 failures). Past half the limit, the
//! kernel is asked to forget the items used longest ago (see `forget_oldest`), down to three eighths of it; it asks
//! again for any it needs.

use std::collections::HashMap;
use std::ffi::{CStr, CString, OsStr};
use std::io;
use std::os::fd::{AsRawFd, OwnedFd, RawFd};
use std::os::unix::ffi::OsStrExt;
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::mpsc::RecvTimeoutError;
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use std::sync::OnceLock;

use fuser::{
    AccessFlags, Errno, FileAttr, FileHandle, FileType, Filesystem, FopenFlags, Generation, INodeNo, InitFlags, KernelConfig,
    LockOwner, OpenFlags, RenameFlags, ReplyAttr, ReplyCreate, ReplyData, ReplyDirectory, ReplyEmpty, ReplyEntry,
    ReplyLseek, ReplyOpen, ReplyStatfs, ReplyWrite, ReplyXattr, Request, TimeOrNow, WriteFlags,
};

use crate::announce::Op;
use crate::link::{Answer, Link};
use crate::readers::{self, Reader};
use crate::sys;
use crate::video::Video;

/// What DA Drive knows of an item (DADrive.Sync.Linux's OnDemandState): `v1`, then words; `p=SIZE:TICKS` while the
/// content is not here, SIZE and the time (in .NET ticks) being the Drive's.
pub const STATE: &CStr = c"user.dadrive.state";

/// The mark of a download in progress (the engine's temporary files, and DA Drive's own): such a file is not shown.
pub const DOWNLOADING: &CStr = c"user.dadrive.download-in-progress";

/// DA Drive's own attributes: never shown through the mount, never set through it.
const OWN_PREFIX: &[u8] = b"user.dadrive.";

/// How long the kernel may keep what it was told of an item before asking again. Short: DA Drive changes the store
/// behind the mount, and says so, but a word that is lost must not leave the mount wrong for long.
const TTL: Duration = Duration::from_secs(1);

/// How long a fetch may go without word from the service before the program waiting for it is told it failed.
const NO_WORD_LIMIT: Duration = Duration::from_secs(60);

/// How often a program waiting for a fetch is looked at, to learn whether it gave up.
const LOOK_EVERY: Duration = Duration::from_millis(250);

/// The most programs that may wait for fetches at once; more are told to try again.
const MOST_WAITING: usize = 256;

struct Node {
    fd: Arc<OwnedFd>,
    lookups: u64,
    /// When the kernel last asked for the item (a tick of `Store::tick`): the oldest are asked to be forgotten first.
    used: u64,
    /// The kernel was asked to forget it, and has not yet: not asked again until it is used again.
    asked: bool,
    /// Where the kernel last looked it up: its folder, as the kernel knows it, and its name there. What the kernel is
    /// asked to forget it by (found again from the descriptor, each took longer than a lookup, and a walk outran it).
    /// Not kept up to date through renames: asked by an old place, the kernel forgets nothing, and it is asked again
    /// by its new one once it is looked up there.
    parent: u64,
    name: Box<[u8]>,
}

/// How many items the kernel may know through the mount before it is asked to forget the oldest, and how many it is
/// asked to come down to.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Budget {
    pub high: usize,
    pub low: usize,
}

impl Budget {
    /// Half the descriptors the process may hold, coming down to three eighths. Asking the kernel to forget an item
    /// takes about as long as a lookup (both wait on the folder's lock), so a walk goes on at about its pace while the
    /// kernel is asked: the other half is left for that, and for open files, listings and the mount's own. (With three
    /// quarters, a walk under a limit of 4,096 ran into it 43,481 times in 500,000 lookups.)
    pub fn of_limit(limit: u64) -> Budget {
        let limit = usize::try_from(limit).unwrap_or(usize::MAX).min(1 << 24);
        Budget { high: (limit / 2).max(64), low: (limit / 8 * 3).max(32) }
    }
}

/// How many items the kernel is asked to forget at once, before how many are still too many is looked at again.
const FORGET_AT_ONCE: usize = 1024;

struct Handle {
    video: Option<Video>,
    fd: OwnedFd,
    /// The store inode of a file open for writing through this handle.
    writing: Option<u64>,
}

pub struct Store {
    root: Arc<OwnedFd>,
    root_inode: u64,
    device: u64,
    root_path: Vec<u8>,
    nodes: Mutex<HashMap<u64, Node>>,
    /// Counts the kernel's requests for items, for `Node::used`.
    tick: AtomicU64,
    budget: Budget,
    /// Set when the kernel knows more items than `budget.high`; the thread that has it forget some waits for it.
    over_budget: (Mutex<bool>, Condvar),
    handles: Mutex<HashMap<u64, Arc<Handle>>>,
    directories: Mutex<HashMap<u64, Arc<Vec<(Vec<u8>, FileType, u64)>>>>,
    next_handle: AtomicU64,
    waiting: Arc<AtomicUsize>,
    link: Arc<Link>,
    uid: u32,
    gid: u32,
    /// Tells the kernel to drop what it knows of an item; set once the mount is served.
    notifier: OnceLock<fuser::Notifier>,
    /// The process that makes DA Drive's changes again through the mount (see `announce`), 0 if none.
    announcer: AtomicU32,
    /// What that process is about to do, by folder (as the kernel knows it) and name.
    expected: Mutex<HashMap<(u64, Vec<u8>), Op>>,
    /// Where announcements go, to the thread that has the child make them.
    announcements: OnceLock<Arc<crate::announce::Queue>>,
    next_fake: AtomicU64,
    /// Files open for writing through the mount, by store inode: how many handles.
    writers: Mutex<HashMap<u64, u32>>,
    /// Thumbnailers refused files not here, a few seconds back.
    refusals: readers::Refusals,
    /// Whether an open may be answered with a stream: only where the kernel lets a stream's handle be mapped (see
    /// `Mount::init`). Without that, every open waits for the whole file, as before there were streams.
    streams: AtomicBool,
}

/// A change to announce: the folder's place below the top and its inode number, the name, what is done.
pub struct Announcement {
    pub dir: String,
    pub folder_inode: u64,
    pub folder_kernel: u64,
    pub name: Vec<u8>,
    pub op: Op,
}

/// The numbers given to names the announcing child removes, which have no item behind them any more.
const FAKE_INODES: u64 = 1 << 62;

fn errno(error: io::Error) -> Errno {
    Errno::from_i32(error.raw_os_error().unwrap_or(libc::EIO))
}

fn to_time(seconds: i64, nanoseconds: i64) -> SystemTime {
    if seconds >= 0 {
        UNIX_EPOCH + Duration::new(seconds as u64, nanoseconds as u32)
    } else {
        UNIX_EPOCH - Duration::from_secs(seconds.unsigned_abs()) + Duration::from_nanos(nanoseconds as u64)
    }
}

fn to_timespec(time: Option<TimeOrNow>) -> libc::timespec {
    match time {
        None => libc::timespec { tv_sec: 0, tv_nsec: libc::UTIME_OMIT },
        Some(TimeOrNow::Now) => libc::timespec { tv_sec: 0, tv_nsec: libc::UTIME_NOW },
        Some(TimeOrNow::SpecificTime(time)) => match time.duration_since(UNIX_EPOCH) {
            Ok(since) => libc::timespec { tv_sec: since.as_secs() as libc::time_t, tv_nsec: since.subsec_nanos() as libc::c_long },
            Err(before) => {
                let before = before.duration();
                let mut seconds = -(before.as_secs() as i64);
                let mut nanoseconds = -(before.subsec_nanos() as i64);
                if nanoseconds < 0 {
                    seconds -= 1;
                    nanoseconds += 1_000_000_000;
                }
                libc::timespec { tv_sec: seconds as libc::time_t, tv_nsec: nanoseconds as libc::c_long }
            }
        },
    }
}

fn kind_of(mode: libc::mode_t) -> FileType {
    match mode & libc::S_IFMT {
        libc::S_IFDIR => FileType::Directory,
        libc::S_IFREG => FileType::RegularFile,
        libc::S_IFLNK => FileType::Symlink,
        libc::S_IFIFO => FileType::NamedPipe,
        libc::S_IFSOCK => FileType::Socket,
        libc::S_IFCHR => FileType::CharDevice,
        _ => FileType::BlockDevice,
    }
}

fn kind_of_entry(kind: u8) -> FileType {
    match kind {
        libc::DT_DIR => FileType::Directory,
        libc::DT_LNK => FileType::Symlink,
        libc::DT_FIFO => FileType::NamedPipe,
        libc::DT_SOCK => FileType::Socket,
        libc::DT_CHR => FileType::CharDevice,
        libc::DT_BLK => FileType::BlockDevice,
        _ => FileType::RegularFile,
    }
}

/// Whether a name is one the engine (or DA Drive) gives a download while it is written: `.~name-Temp-ab12cd.tmp`.
pub fn named_as_download(name: &[u8]) -> bool {
    if name.len() < 16 || !name.starts_with(b".~") || !name.ends_with(b".tmp") {
        return false;
    }
    let stem = &name[..name.len() - 4];
    let Some(at) = stem.windows(6).rposition(|w| w == b"-Temp-") else {
        return false;
    };
    let suffix = &stem[at + 6..];
    (6..=12).contains(&suffix.len()) && suffix.iter().all(u8::is_ascii_alphanumeric)
}

/// Whether a name at the mount's top is a desktop Trash (`.Trash`, `.Trash-1000`): the mount has none. A file manager
/// trashing an item of the mount would move it there, into DA Drive's store but outside what is synced, from where a
/// file not fetched would come back as an empty file. Without one, the file manager offers to delete instead, and the
/// item goes to the Drive's trash, from where it can be put back.
fn desktop_trash(parent: INodeNo, name: &OsStr) -> bool {
    let name = name.as_bytes();
    parent == INodeNo::ROOT && (name == b".Trash" || name.starts_with(b".Trash-"))
}

/// The Drive size a placeholder carries, if `fd` holds one. A state that cannot be read is taken for a placeholder
/// of no size: opening it asks DA Drive, which refuses, rather than showing an empty file as the Drive's.
pub fn placeholder_size(fd: RawFd) -> Option<u64> {
    let value = match sys::get_xattr(fd, STATE) {
        Ok(Some(value)) => value,
        Ok(None) => return None,
        Err(_) => return Some(0),
    };
    parse_state(&value).unwrap_or(Some(0))
}

/// The Drive size in a state (None if the content is here), or None if the state cannot be read.
fn parse_state(value: &[u8]) -> Option<Option<u64>> {
    // Match OnDemandState.TryParse. An invalid attribute must never turn a placeholder into a local file.
    fn pair(text: &str) -> Option<u64> {
        let (number, ticks) = text.split_once(':')?;
        if !number.bytes().all(|b| b.is_ascii_digit()) || !ticks.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        let size = number.parse::<u64>().ok()?;
        let time = ticks.parse::<u64>().ok()?;
        (size <= i64::MAX as u64 && time <= 3_155_378_975_999_999_999).then_some(size)
    }

    if value.len() > 256 {
        return None;
    }
    let text = std::str::from_utf8(value).ok()?;
    let mut words = text.split(' ');
    if words.next()? != "v1" {
        return None;
    }
    let mut size = None;
    let (mut keep, mut free, mut synced) = (false, false, false);
    for word in words {
        match word {
            "k" if !keep => keep = true,
            "f" if !free => free = true,
            _ if size.is_none() && word.starts_with("p=") => size = Some(pair(&word[2..])?),
            _ if !synced && word.starts_with("s=") => {
                pair(&word[2..])?;
                synced = true;
            }
            _ => return None,
        }
    }
    Some(size)
}

/// Takes the shared lock a program's open holds on a file while it is open, waiting a little for DA Drive to be done
/// with the file (it holds the lock alone only for as long as emptying a file takes); busy past that.
fn lock_shared(fd: RawFd) -> Result<(), Errno> {
    let deadline = Instant::now() + Duration::from_secs(2);
    loop {
        match sys::flock(fd, libc::LOCK_SH | libc::LOCK_NB) {
            Ok(()) => return Ok(()),
            Err(e) if e.raw_os_error() == Some(libc::EWOULDBLOCK) && Instant::now() < deadline => {
                std::thread::sleep(Duration::from_millis(20));
            }
            Err(e) if e.raw_os_error() == Some(libc::EWOULDBLOCK) => return Err(Errno::EBUSY),
            Err(e) => return Err(errno(e)),
        }
    }
}

/// What O_TRUNC asks of an open, done on the file once it is locked. An open for reading only cuts the file too, as
/// the kernel has it (and checks that the program may write the file): through a descriptor of its own.
fn cut_to_nothing(fd: &OwnedFd, flags: i32) -> Result<(), Errno> {
    if flags & libc::O_ACCMODE == libc::O_RDONLY {
        let writable = sys::reopen(fd.as_raw_fd(), libc::O_WRONLY).map_err(errno)?;
        return sys::truncate(writable.as_raw_fd(), 0).map_err(errno);
    }
    sys::truncate(fd.as_raw_fd(), 0).map_err(errno)
}

/// Whether the program (a thread of it) that waits for a fetch has ended, or been told to end: killed, or sent a
/// signal that ends it, which it neither blocks nor catches. A signal it catches is no reason to give up: the
/// fetch goes on, and the program gets its file.
fn gave_up(pid: u32) -> bool {
    let Ok(status) = std::fs::read_to_string(format!("/proc/{pid}/status")) else {
        return true;
    };

    let field = |name: &str| -> u64 {
        status
            .lines()
            .find_map(|line| line.strip_prefix(name))
            .and_then(|value| u64::from_str_radix(value.trim(), 16).ok())
            .unwrap_or(0)
    };

    if status.lines().any(|line| line.starts_with("State:") && (line.contains("zombie") || line.contains("dead"))) {
        return true;
    }

    let pending = (field("SigPnd:") | field("ShdPnd:")) & !field("SigBlk:");
    let bit = |signal: i32| 1u64 << (signal - 1);
    if pending & bit(libc::SIGKILL) != 0 {
        return true;
    }

    let ending = [libc::SIGINT, libc::SIGTERM, libc::SIGHUP, libc::SIGQUIT, libc::SIGPIPE, libc::SIGALRM, libc::SIGUSR1, libc::SIGUSR2]
        .iter()
        .fold(0u64, |all, signal| all | bit(*signal));
    pending & ending & !field("SigCgt:") & !field("SigIgn:") != 0
}


impl Store {
    pub fn open(store: &Path, link: Arc<Link>, budget: Budget) -> io::Result<Store> {
        let path = sys::cstr(store.as_os_str())?;
        let root = sys::open_at(libc::AT_FDCWD, &path, libc::O_PATH | libc::O_DIRECTORY | libc::O_NOFOLLOW, 0)?;
        let stat = sys::stat_fd(root.as_raw_fd())?;
        let root_path = sys::path_of(root.as_raw_fd())?;
        let root = Arc::new(root);

        let mut nodes = HashMap::new();
        nodes.insert(INodeNo::ROOT.0, Node { fd: root.clone(), lookups: u64::MAX / 2, used: u64::MAX, asked: false, parent: INodeNo::ROOT.0, name: Box::default() });

        Ok(Store {
            root,
            root_inode: stat.st_ino,
            device: stat.st_dev,
            root_path,
            nodes: Mutex::new(nodes),
            tick: AtomicU64::new(1),
            budget,
            over_budget: (Mutex::new(false), Condvar::new()),
            handles: Mutex::new(HashMap::new()),
            directories: Mutex::new(HashMap::new()),
            next_handle: AtomicU64::new(1),
            waiting: Arc::new(AtomicUsize::new(0)),
            streams: AtomicBool::new(false),
            link,
            uid: unsafe { libc::geteuid() },
            gid: unsafe { libc::getegid() },
            notifier: OnceLock::new(),
            announcer: AtomicU32::new(0),
            expected: Mutex::new(HashMap::new()),
            announcements: OnceLock::new(),
            next_fake: AtomicU64::new(FAKE_INODES),
            writers: Mutex::new(HashMap::new()),
            refusals: readers::Refusals::default(),
        })
    }

    /// Counts a handle that writes a file; the service is told of the first and of the end of the last.
    fn note_writer(&self, inode: u64, open: bool) {
        let mut writers = self.writers.lock().unwrap_or_else(|e| e.into_inner());
        let count = writers.entry(inode).or_insert(0);
        let tell = if open {
            *count += 1;
            *count == 1
        } else {
            *count = count.saturating_sub(1);
            *count == 0
        };
        if *count == 0 {
            writers.remove(&inode);
        }
        drop(writers);
        if tell {
            self.link.writing(inode, open);
        }
    }

    pub fn set_announcer_pid(&self, pid: u32) {
        self.announcer.store(pid, Ordering::Release);
    }

    pub fn set_announcer(&self, pid: u32, announcements: Arc<crate::announce::Queue>) {
        self.announcer.store(pid, Ordering::Release);
        let _ = self.announcements.set(announcements);
    }

    /// What the announcing child is about to do with a name, if the request is the child's.
    fn expected_of(&self, req: &Request, parent: INodeNo, name: &OsStr) -> Option<Op> {
        let announcer = self.announcer.load(Ordering::Acquire);
        if announcer == 0 || req.pid() != announcer {
            return None;
        }
        self.expected.lock().unwrap_or_else(|e| e.into_inner()).get(&(parent.0, name.as_bytes().to_vec())).copied()
    }

    pub fn expect(&self, folder_kernel: u64, name: &[u8], op: Option<Op>) {
        let mut expected = self.expected.lock().unwrap_or_else(|e| e.into_inner());
        match op {
            Some(op) => expected.insert((folder_kernel, name.to_vec()), op),
            None => expected.remove(&(folder_kernel, name.to_vec())),
        };
    }

    /// A made-up entry for a name the announcing child removes: the item is gone from the store already.
    fn fake_entry(&self, folder: bool) -> FileAttr {
        let now = SystemTime::now();
        FileAttr {
            ino: INodeNo(self.next_fake.fetch_add(1, Ordering::Relaxed)),
            size: 0,
            blocks: 0,
            atime: now,
            mtime: now,
            ctime: now,
            crtime: UNIX_EPOCH,
            kind: if folder { FileType::Directory } else { FileType::RegularFile },
            perm: if folder { 0o755 } else { 0o644 },
            nlink: 1,
            uid: self.uid,
            gid: self.gid,
            rdev: 0,
            blksize: 4096,
            flags: 0,
        }
    }

    pub fn set_notifier(&self, notifier: fuser::Notifier) {
        let _ = self.notifier.set(notifier);
    }

    /// The number the kernel knows a store inode by: its own, but the store's top is always 1, and an item whose
    /// number is 1 (no file system DA Drive takes gives one) takes the top's.
    fn to_kernel(&self, inode: u64) -> u64 {
        if inode == self.root_inode {
            INodeNo::ROOT.0
        } else if inode == INodeNo::ROOT.0 {
            self.root_inode
        } else {
            inode
        }
    }

    pub fn known(&self, store_inode: u64) -> Option<INodeNo> {
        let inode = self.to_kernel(store_inode);
        self.nodes.lock().unwrap_or_else(|e| e.into_inner()).contains_key(&inode).then_some(INodeNo(inode))
    }

    fn node(&self, inode: INodeNo) -> Result<Arc<OwnedFd>, Errno> {
        let used = self.tick.fetch_add(1, Ordering::Relaxed);
        let mut nodes = self.nodes.lock().unwrap_or_else(|e| e.into_inner());
        let node = nodes.get_mut(&inode.0).ok_or(Errno::ENOENT)?;
        if inode != INodeNo::ROOT {
            node.used = used;
            node.asked = false;
        }
        Ok(node.fd.clone())
    }

    fn handle(&self, fh: FileHandle) -> Result<Arc<Handle>, Errno> {
        self.handles.lock().unwrap_or_else(|e| e.into_inner()).get(&fh.0).cloned().ok_or(Errno::EBADF)
    }

    fn add_handle(&self, fd: OwnedFd, flags: i32, video: Option<Video>) -> FileHandle {
        let id = self.next_handle.fetch_add(1, Ordering::Relaxed);
        let writing = (flags & libc::O_ACCMODE != libc::O_RDONLY).then(|| sys::stat_fd(fd.as_raw_fd()).map(|st| st.st_ino).ok()).flatten();
        if let Some(inode) = writing {
            self.note_writer(inode, true);
        }
        self.handles.lock().unwrap_or_else(|e| e.into_inner()).insert(id, Arc::new(Handle { fd, writing, video }));
        FileHandle(id)
    }

    /// What the kernel is told of an item. The store's top is item 1 to the kernel, but shows its own inode number, as
    /// every other item does: a file ID read on the mount is the one read in the store.
    fn attr(&self, st: &libc::stat, fd: RawFd) -> FileAttr {
        let kind = kind_of(st.st_mode);
        let (size, blocks) = match (kind, placeholder_size_of(kind, fd)) {
            (FileType::RegularFile, Some(size)) => (size, 0),
            _ => (st.st_size as u64, st.st_blocks as u64),
        };

        FileAttr {
            ino: INodeNo(self.to_kernel(st.st_ino)),
            size,
            blocks,
            atime: to_time(st.st_atime, st.st_atime_nsec),
            mtime: to_time(st.st_mtime, st.st_mtime_nsec),
            ctime: to_time(st.st_ctime, st.st_ctime_nsec),
            crtime: UNIX_EPOCH,
            kind,
            perm: (st.st_mode & 0o7777) as u16,
            nlink: st.st_nlink as u32,
            uid: st.st_uid,
            gid: st.st_gid,
            rdev: st.st_rdev as u32,
            blksize: st.st_blksize as u32,
            flags: 0,
        }
    }

    /// Whether an entry of a folder is left out of its listing: a download still being written. It can still be
    /// looked up by its name, which only DA Drive knows: DA Drive renames a file it made in the store into its place
    /// through the mount, so that programs watching the folder see it arrive.
    fn hidden(&self, dir: RawFd, name: &[u8]) -> bool {
        if !named_as_download(name) {
            return false;
        }
        let Ok(name) = CString::new(name) else {
            return true;
        };
        match sys::open_at(dir, &name, libc::O_PATH | libc::O_NOFOLLOW, 0) {
            Ok(fd) => matches!(sys::get_xattr(fd.as_raw_fd(), DOWNLOADING), Ok(Some(_))),
            Err(_) => true,
        }
    }

    /// Looks up a name in a folder (`parent`, the kernel's `folder`) and makes the kernel know it (one more lookup to
    /// forget).
    fn enter(&self, folder: INodeNo, parent: &OwnedFd, name: &OsStr) -> Result<FileAttr, Errno> {
        let cname = sys::cstr(name).map_err(errno)?;
        let fd = sys::open_at(parent.as_raw_fd(), &cname, libc::O_PATH | libc::O_NOFOLLOW, 0).map_err(errno)?;
        let st = sys::stat_fd(fd.as_raw_fd()).map_err(errno)?;
        if st.st_dev != self.device {
            // Another file system mounted inside the store: never DA Drive's, never shown.
            return Err(Errno::ENOENT);
        }

        let attr = self.attr(&st, fd.as_raw_fd());
        let used = self.tick.fetch_add(1, Ordering::Relaxed);
        let mut nodes = self.nodes.lock().unwrap_or_else(|e| e.into_inner());
        nodes
            .entry(attr.ino.0)
            .and_modify(|node| {
                node.lookups += 1;
                if attr.ino != INodeNo::ROOT {
                    node.used = used;
                    node.asked = false;
                    if node.parent != folder.0 || *node.name != *name.as_bytes() {
                        node.parent = folder.0;
                        node.name = name.as_bytes().into();
                    }
                }
            })
            .or_insert_with(|| Node { fd: Arc::new(fd), lookups: 1, used, asked: false, parent: folder.0, name: name.as_bytes().into() });
        let over = nodes.len() > self.budget.high;
        drop(nodes);
        if over {
            self.wake_forgetting();
        }
        Ok(attr)
    }

    fn wake_forgetting(&self) {
        let (pending, wake) = &self.over_budget;
        let mut pending = pending.lock().unwrap_or_else(|e| e.into_inner());
        if !*pending {
            *pending = true;
            wake.notify_one();
        }
    }

    /// Has the kernel forget items whenever it knows more than the budget: started once the mount is served. The
    /// kernel is asked on this thread, never on one that answers it (asking it to drop a name waits on the folder's
    /// lock, which a lookup it is making in that folder holds until it is answered).
    pub fn keep_to_budget(self: &Arc<Self>) {
        let store = self.clone();
        std::thread::Builder::new()
            .name("forget".into())
            .spawn(move || loop {
                {
                    let (pending, wake) = &store.over_budget;
                    let mut pending = pending.lock().unwrap_or_else(|e| e.into_inner());
                    while !*pending {
                        pending = wake.wait(pending).unwrap_or_else(|e| e.into_inner());
                    }
                    *pending = false;
                }
                // Asked in batches, each looked at anew, until no more are too many (those asked and not yet
                // forgotten counted as gone): the kernel forgets while the batches go on.
                if let Some(notifier) = store.notifier.get() {
                    while store.forget_oldest(notifier, FORGET_AT_ONCE) > 0 {}
                }
            })
            .expect("a thread can be started");
    }

    /// Asks the kernel to forget, at most `at_once` of them, the items it has not asked for for the longest, as many as
    /// it knows past `budget.low`: it drops their names, and forgets each item no program holds (which closes its
    /// descriptor here). An item it is already asked to forget is counted as gone, and not asked again until it is used
    /// again; one asked by a place it has left, or that a program holds, is forgotten when the kernel lets it go.
    /// Says how many it asked to forget: none once no more are too many.
    fn forget_oldest(&self, notifier: &fuser::Notifier, at_once: usize) -> usize {
        let candidates: Vec<(INodeNo, Box<[u8]>)> = {
            let mut nodes = self.nodes.lock().unwrap_or_else(|e| e.into_inner());
            let asked = nodes.values().filter(|n| n.asked).count();
            let excess = nodes.len().saturating_sub(self.budget.low).saturating_sub(asked).min(at_once);
            if excess == 0 {
                return 0;
            }
            let mut oldest: Vec<(u64, u64)> = nodes.iter().filter(|(inode, n)| **inode != INodeNo::ROOT.0 && !n.asked).map(|(inode, n)| (n.used, *inode)).collect();
            let excess = excess.min(oldest.len());
            if excess == 0 {
                return 0;
            }
            if excess < oldest.len() {
                oldest.select_nth_unstable(excess - 1);
            }
            oldest.truncate(excess);
            oldest
                .into_iter()
                .filter_map(|(_, inode)| {
                    let node = nodes.get_mut(&inode)?;
                    node.asked = true;
                    Some((INodeNo(node.parent), node.name.clone()))
                })
                .collect()
        };

        let asked = candidates.len();
        for (parent, name) in candidates {
            let _ = notifier.inval_entry(parent, OsStr::from_bytes(&name));
        }
        asked
    }

    /// The path of an item below the store's top, for the service: None if it is not there any more.
    fn relative_path(&self, fd: RawFd) -> Option<String> {
        self.sync_path(fd).ok().flatten()
    }

    /// The path of an item below the store's top, as sync knows it, for a move's check: none if a name on the way is
    /// not valid text, which sync never holds. An error if it cannot be told: it is not there any more.
    fn sync_path(&self, fd: RawFd) -> Result<Option<String>, Errno> {
        let path = sys::path_of(fd).map_err(|_| Errno::ENOENT)?;
        let rest = path.strip_prefix(self.root_path.as_slice()).and_then(|rest| rest.strip_prefix(b"/")).ok_or(Errno::ENOENT)?;
        // procfs appends this to a removed name, but it can also be the literal end of a live
        // name. Check the name against the descriptor. A link count alone cannot tell which
        // name was removed from a file with several hard links.
        if rest.ends_with(b" (deleted)") {
            let held = sys::stat_fd(fd).map_err(errno)?;
            let mut here = self.root.clone();
            for part in rest.split(|byte| *byte == b'/') {
                let name = sys::cstr(OsStr::from_bytes(part)).map_err(errno)?;
                here = Arc::new(sys::open_at(here.as_raw_fd(), &name, libc::O_PATH | libc::O_NOFOLLOW, 0).map_err(errno)?);
            }
            let named = sys::stat_fd(here.as_raw_fd()).map_err(errno)?;
            if (held.st_dev, held.st_ino) != (named.st_dev, named.st_ino) {
                return Err(Errno::ENOENT);
            }
        }
        Ok(String::from_utf8(rest.to_vec()).ok())
    }

    /// A name in a folder, as sync knows it: as [`Self::sync_path`].
    fn child_path(&self, parent: INodeNo, fd: RawFd, name: &OsStr) -> Result<Option<String>, Errno> {
        let Some(name) = name.to_str() else { return Ok(None) };
        if parent == INodeNo::ROOT {
            return Ok(Some(name.to_owned()));
        }
        Ok(self.sync_path(fd)?.map(|dir| format!("{dir}/{name}")))
    }

    fn check_rename(&self, parent: RawFd, name: &std::ffi::CStr, from: Option<&str>, to: Option<&str>) -> Result<(), Errno> {
        // From a name that is not valid text, nothing leaves sync: it never held it, nor anything below it, and the
        // rules say nothing of it. The check refused such a rename, which DA Drive itself tells the user to make to have
        // the item synced, and every save in a folder so named (review of 16 December).
        let Some(from) = from else { return Ok(()) };
        // Without rules, only a name that is not valid text, or one the engine leaves out, takes an item out of sync.
        if to.is_some_and(|to| !path_leaves_out(to)) && !checks_by_rules() {
            return Ok(());
        }
        let fd = sys::open_at(parent, name, libc::O_PATH | libc::O_NOFOLLOW, 0).map_err(errno)?;
        let st = sys::stat_fd(fd.as_raw_fd()).map_err(errno)?;
        self.check_move(from, to, st.st_mode & libc::S_IFMT == libc::S_IFDIR, false)
    }

    /// Asks the service whether `from` may go to `to` (or have `to` as a second name, a hard link). One that takes an
    /// item out of sync, to a name the rules leave out or one that is not valid text (none), may go only if all of its
    /// content is on this computer: out of sync, a file on the Drive only could no longer be fetched.
    fn check_move(&self, from: &str, to: Option<&str>, directory: bool, link: bool) -> Result<(), Errno> {
        let (id, answers) = self.link.check_move(from, to, directory, link).ok_or(Errno::EAGAIN)?;
        match answers.recv_timeout(Duration::from_secs(3)) {
            Ok(Answer::Done) => Ok(()),
            Ok(Answer::Failed(code)) => Err(Errno::from_i32(code)),
            _ => {
                self.link.give_up(id);
                Err(Errno::EIO)
            }
        }
    }

    /// Opens a file of the store for a program, once its content is here: what `then` is given is the open file.
    /// A placeholder is fetched first, on a thread of its own; the kernel thread that asked is free meanwhile.
    fn when_here<F>(self: &Arc<Self>, req: &Request, node: Arc<OwnedFd>, flags: i32, then: F)
    where
        F: FnOnce(Result<(OwnedFd, Option<Video>), Errno>) + Send + 'static,
    {
        // Opened only to be replaced: made an empty file of the user's, with nothing downloaded.
        let replaced = flags & libc::O_TRUNC != 0 && flags & libc::O_ACCMODE != libc::O_RDONLY;
        let can_stream = self.streams.load(Ordering::Relaxed) && flags & (libc::O_ACCMODE | libc::O_TRUNC | libc::O_CREAT) == libc::O_RDONLY;
        self.when_here_or_emptied(req, node, flags, replaced, can_stream, then);
    }

    fn when_here_or_emptied<F>(self: &Arc<Self>, req: &Request, node: Arc<OwnedFd>, flags: i32, replaced: bool, can_stream: bool, then: F)
    where
        F: FnOnce(Result<(OwnedFd, Option<Video>), Errno>) + Send + 'static,
    {
        match self.open_present(&node, flags) {
            Ok(Some(fd)) => return then(Ok((fd, None))),
            Ok(None) => {}
            Err(e) => return then(Err(e)),
        }

        // Only a program of the user's has a file fetched: a thumbnailer, an indexer or a file manager finding out a
        // file's type is refused at once, and nothing is downloaded; and so is a file manager making the thumbnail
        // itself once its thumbnailer was refused (see `readers::Refusals`).
        if !replaced {
            let reader = readers::classify_thread(req.pid(), flags);
            let inode = sys::stat_fd(node.as_raw_fd()).map(|st| st.st_ino).unwrap_or(0);
            let process = readers::process_of(req.pid()).unwrap_or(req.pid());
            let now = Instant::now();
            if reader == Reader::Background {
                self.refusals.refused(inode, readers::ancestors_of(process, 8), now);
            }
            if reader != Reader::Program || self.refusals.is_fallback(inode, process, now) {
                return then(Err(Errno::EACCES));
            }
        }

        if self.waiting.fetch_add(1, Ordering::AcqRel) >= MOST_WAITING {
            self.waiting.fetch_sub(1, Ordering::AcqRel);
            return then(Err(Errno::EAGAIN));
        }

        let store = self.clone();
        let pid = req.pid();
        let spawned = std::thread::Builder::new().name("fetch".into()).spawn(move || {
            let fetched = if replaced { store.empty(&node).map(|_| None) } else { store.fetch(&node, pid, can_stream) };
            if matches!(fetched, Ok(None)) {
                // What the kernel holds of the file's attributes is dropped: should the Drive's file have turned out longer
                // or shorter than it said, the first read is not cut to the size shown before.
                if let (Some(notifier), Ok(st)) = (store.notifier.get(), sys::stat_fd(node.as_raw_fd())) {
                    let _ = notifier.inval_inode(INodeNo(store.to_kernel(st.st_ino)), -1, 0);
                }
            }
            let result = fetched.and_then(|video| {
                if let Some(video) = video {
                    let fd = sys::reopen(node.as_raw_fd(), libc::O_RDONLY).map_err(errno)?;
                    if placeholder_size(node.as_raw_fd()) != Some(video.size) {
                        return Err(Errno::EAGAIN);
                    }
                    return Ok((fd, Some(video)));
                }
                // Emptied again at once (space freed): the program is told, rather than waiting on.
                store.open_present(&node, flags)?.map(|fd| (fd, None)).ok_or(Errno::EAGAIN)
            });
            store.waiting.fetch_sub(1, Ordering::AcqRel);
            then(result);
        });
        if spawned.is_err() {
            self.waiting.fetch_sub(1, Ordering::AcqRel);
        }
    }

    /// Opens a file whose content is here, holding a shared lock on it while it is open (DA Drive frees no space a
    /// program is using). None if it is a placeholder.
    ///
    /// The file is cut to nothing (O_TRUNC) only once the lock is held and it is still not a placeholder: it was cut
    /// by the open itself, before the lock, so an open that then failed (the file busy) had emptied the file all the
    /// same, and one that came while DA Drive was freeing the file's space cut it under that.
    fn open_present(&self, node: &OwnedFd, flags: i32) -> Result<Option<OwnedFd>, Errno> {
        if placeholder_size(node.as_raw_fd()).is_some() {
            return Ok(None);
        }

        let fd = sys::reopen(node.as_raw_fd(), flags & !libc::O_TRUNC).map_err(errno)?;
        lock_shared(fd.as_raw_fd())?;

        // Emptied while the lock was waited for: fetched again.
        if placeholder_size(node.as_raw_fd()).is_some() {
            return Ok(None);
        }
        if flags & libc::O_TRUNC != 0 {
            cut_to_nothing(&fd, flags)?;
        }
        Ok(Some(fd))
    }

    /// Asks the service for a placeholder's content and waits for it: while the service says it is on its way, and
    /// while the program waiting still wants it.
    fn fetch(&self, node: &OwnedFd, pid: u32, can_stream: bool) -> Result<Option<Video>, Errno> {
        let Some(path) = self.relative_path(node.as_raw_fd()) else {
            return Err(Errno::ENOENT);
        };
        let st = sys::stat_fd(node.as_raw_fd()).map_err(errno)?;
        // The service is told the program's process (a thread's own name can be anything), for its brake and block list.
        let process = readers::process_of(pid).unwrap_or(pid);
        // The service has not read what was asked of it before: the program is told to try again, as when too many wait.
        let Some((id, answers)) = self.link.fetch(st.st_ino, &path, process, &readers::name_of(process), can_stream) else {
            return Err(Errno::EAGAIN);
        };
        let mut last_word = Instant::now();
        loop {
            match answers.recv_timeout(LOOK_EVERY) {
                Ok(Answer::Done) => return Ok(None),
                Ok(Answer::Video(size)) if can_stream && size <= i64::MAX as u64 => return Ok(Some(Video::new(self.link.clone(), id, size))),
                Ok(Answer::Data(_) | Answer::Video(_)) => {
                    self.link.give_up(id);
                    return Err(Errno::EIO);
                }
                Ok(Answer::Failed(code)) => return Err(Errno::from_i32(code)),
                Ok(Answer::Progress) => last_word = Instant::now(),
                Err(RecvTimeoutError::Disconnected) => return Err(Errno::EIO),
                Err(RecvTimeoutError::Timeout) => {
                    if gave_up(pid) {
                        self.link.give_up(id);
                        return Err(Errno::EINTR);
                    }
                    if last_word.elapsed() > NO_WORD_LIMIT {
                        self.link.give_up(id);
                        return Err(Errno::ETIMEDOUT);
                    }
                }
            }
        }
    }

    /// Asks the service to make a placeholder an empty file of the user's, and waits for it (within a limit: nothing is
    /// downloaded, so it is quick).
    fn empty(&self, node: &OwnedFd) -> Result<(), Errno> {
        let Some(path) = self.relative_path(node.as_raw_fd()) else {
            return Err(Errno::ENOENT);
        };
        let st = sys::stat_fd(node.as_raw_fd()).map_err(errno)?;
        let Some((id, answers)) = self.link.empty(st.st_ino, &path) else {
            return Err(Errno::EAGAIN);
        };
        match answers.recv_timeout(Duration::from_secs(30)) {
            Ok(Answer::Done) => Ok(()),
            Ok(Answer::Failed(code)) => Err(Errno::from_i32(code)),
            Ok(_) | Err(_) => {
                self.link.give_up(id);
                Err(Errno::EIO)
            }
        }
    }

    /// The kernel's knowledge of an item DA Drive changed in the store is dropped, so that it is asked anew.
    /// `name` empty: only the item itself changed (its content was let go of), not its place.
    pub fn forget_changed(&self, notifier: &fuser::Notifier, parent: u64, name: &[u8], inode: u64, gone: bool) {
        let name = OsStr::from_bytes(name);
        let parent = if name.is_empty() { None } else if parent == 0 { Some(INodeNo::ROOT) } else { self.known(parent) };
        let child = if inode == 0 { None } else { self.known(inode) };
        if let Some(parent) = parent {
            match (gone, child) {
                // Tells programs watching the folder that the item is gone, as a removal through the mount would.
                (true, Some(child)) => {
                    let _ = notifier.delete(parent, child, name);
                }
                _ => {
                    let _ = notifier.inval_entry(parent, name);
                }
            }
        }
        if let Some(child) = child {
            let _ = notifier.inval_inode(child, 0, 0);
        }

        // Programs watching the folder are told by the kernel only if the change goes through the mount: it is
        // announced, if anything of the folder is known to the kernel (a program watching it holds it).
        let Some(parent) = parent else { return };
        let Ok(folder) = self.node(parent) else { return };
        let Some(dir) = self.relative_path(folder.as_raw_fd()).or_else(|| (parent == INodeNo::ROOT).then(String::new)) else { return };
        let Ok(folder_stat) = sys::stat_fd(folder.as_raw_fd()) else { return };
        let op = if gone {
            let is_folder = child.and_then(|c| self.node(c).ok()).and_then(|fd| sys::stat_fd(fd.as_raw_fd()).ok()).is_some_and(|st| kind_of(st.st_mode) == FileType::Directory);
            Op::Gone { folder: is_folder }
        } else {
            let Ok(cname) = sys::cstr(name) else { return };
            let mut st: libc::stat = unsafe { std::mem::zeroed() };
            if unsafe { libc::fstatat(folder.as_raw_fd(), cname.as_ptr(), &mut st, libc::AT_SYMLINK_NOFOLLOW) } != 0 {
                return;
            }
            match kind_of(st.st_mode) {
                FileType::Directory => Op::Folder,
                FileType::RegularFile => Op::File,
                _ => return,
            }
        };
        if let Some(queue) = self.announcements.get() {
            queue.add(Announcement { dir, folder_inode: folder_stat.st_ino, folder_kernel: parent.0, name: name.as_bytes().to_vec(), op });
        }
    }

    /// DA Drive changed more in the store than it held word of: the kernel's knowledge of every item it knows is
    /// dropped. Names are asked anew by themselves within `TTL`; programs watching a folder are not told of what
    /// changed in it (there is no word of what did), and see it when they next read the folder.
    pub fn forget_all(&self, notifier: &fuser::Notifier) {
        let known: Vec<u64> = self.nodes.lock().unwrap_or_else(|e| e.into_inner()).keys().copied().collect();
        for inode in &known {
            let _ = notifier.inval_inode(INodeNo(*inode), 0, 0);
        }
        crate::say(&format!("more changed behind the mount than was said one by one: {} items are asked about anew", known.len()));
    }
}

fn placeholder_size_of(kind: FileType, fd: RawFd) -> Option<u64> {
    if kind == FileType::RegularFile {
        placeholder_size(fd)
    } else {
        None
    }
}

fn own_name(name: &OsStr) -> bool {
    name.as_bytes().starts_with(OWN_PREFIX)
}

/// Only a program's own attributes in the user namespace go through: the store's own are DA Drive's, and others
/// (access lists, security labels) mean nothing on the mount.
fn passed_name(name: &OsStr) -> bool {
    name.as_bytes().starts_with(b"user.") && !own_name(name)
}

/// The filesystem the kernel is given: the store, shared by every request thread; and who is told when the kernel
/// ends the mount (an unmount from outside: the user ejected it).
pub struct Mount(pub Arc<Store>, pub std::sync::mpsc::Sender<&'static str>);

impl Filesystem for Mount {
    fn init(&mut self, _req: &Request, config: &mut KernelConfig) -> io::Result<()> {
        let _ = config.set_max_write(1024 * 1024);
        let _ = config.set_max_readahead(1024 * 1024);
        // Lookups and listings in one folder at once: a program reading a folder does not wait on another's.
        let _ = config.add_capabilities(InitFlags::FUSE_PARALLEL_DIROPS);
        // O_TRUNC comes with the open (else the kernel opens plainly and truncates after): a file not here that is opened
        // only to be replaced is then emptied, not fetched first. The open into the store truncates it.
        let _ = config.add_capabilities(InitFlags::FUSE_ATOMIC_O_TRUNC);
        // A stream's handle is direct I/O, so that no part of a file reaches the page cache as if it were the file. The
        // kernel then refuses a shared mapping of it (ENODEV) unless this is agreed, and a program that maps the file it
        // opened (mmap in Python, memmap2, Java's FileChannel.map) could not read it at all: opening it again got another
        // stream. A kernel that does not know this (before 6.6) gets no streams: every open downloads the file.
        let can_map = config.add_capabilities(InitFlags::FUSE_DIRECT_IO_ALLOW_MMAP).is_ok();
        self.0.streams.store(can_map, Ordering::Relaxed);
        Ok(())
    }

    fn destroy(&mut self) {
        let _ = self.1.send("unmounted");
    }

    fn lookup(&self, req: &Request, parent: INodeNo, name: &OsStr, reply: ReplyEntry) {
        let store = &self.0;
        // The announcing child is answered as if the change it is to make were not made yet.
        match store.expected_of(req, parent, name) {
            Some(Op::File | Op::Folder) => return reply.error(Errno::ENOENT),
            Some(Op::Gone { folder }) => return reply.entry(&Duration::ZERO, &store.fake_entry(folder), Generation(0)),
            None => {}
        }
        if desktop_trash(parent, name) {
            return reply.error(Errno::ENOENT);
        }
        match store.node(parent).and_then(|p| store.enter(parent, &p, name)) {
            Ok(attr) => reply.entry(&TTL, &attr, Generation(0)),
            Err(e) => reply.error(e),
        }
    }

    fn forget(&self, _req: &Request, ino: INodeNo, nlookup: u64) {
        if ino == INodeNo::ROOT {
            return;
        }
        let mut nodes = self.0.nodes.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(node) = nodes.get_mut(&ino.0) {
            node.lookups = node.lookups.saturating_sub(nlookup);
            if node.lookups == 0 {
                nodes.remove(&ino.0);
            }
        }
    }

    fn getattr(&self, _req: &Request, ino: INodeNo, _fh: Option<FileHandle>, reply: ReplyAttr) {
        let store = &self.0;
        match store.node(ino).and_then(|fd| sys::stat_fd(fd.as_raw_fd()).map(|st| store.attr(&st, fd.as_raw_fd())).map_err(errno)) {
            Ok(mut attr) => {
                if ino == INodeNo::ROOT {
                    attr.ino = INodeNo(store.root_inode);
                }
                reply.attr(&TTL, &attr)
            }
            Err(e) => reply.error(e),
        }
    }

    fn setattr(
        &self,
        req: &Request,
        ino: INodeNo,
        mode: Option<u32>,
        uid: Option<u32>,
        gid: Option<u32>,
        size: Option<u64>,
        atime: Option<TimeOrNow>,
        mtime: Option<TimeOrNow>,
        _ctime: Option<SystemTime>,
        fh: Option<FileHandle>,
        _crtime: Option<SystemTime>,
        _chgtime: Option<SystemTime>,
        _bkuptime: Option<SystemTime>,
        _flags: Option<fuser::BsdFileFlags>,
        _kill_suid_gid: bool,
        reply: ReplyAttr,
    ) {
        let store = self.0.clone();
        let node = match store.node(ino) {
            Ok(node) => node,
            Err(e) => return reply.error(e),
        };

        if uid.is_some_and(|u| u != store.uid) || gid.is_some_and(|g| g != store.gid) {
            return reply.error(Errno::EPERM);
        }

        if let Some(mode) = mode {
            if let Err(e) = sys::chmod(node.as_raw_fd(), mode & 0o7777) {
                return reply.error(errno(e));
            }
        }

        let finish = {
            let store = store.clone();
            let node = node.clone();
            move |opened: Option<&OwnedFd>| -> Result<FileAttr, Errno> {
                if let Some(size) = size {
                    match (opened, fh.and_then(|fh| store.handle(fh).ok())) {
                        (_, Some(handle)) => sys::truncate(handle.fd.as_raw_fd(), size).map_err(errno)?,
                        (Some(fd), None) => sys::truncate(fd.as_raw_fd(), size).map_err(errno)?,
                        (None, None) => {
                            // Under the lock a program's open holds, and only if the content is still here: DA Drive
                            // may be freeing the file's space just now, and a length set under that was lost.
                            let fd = sys::reopen(node.as_raw_fd(), libc::O_WRONLY).map_err(errno)?;
                            lock_shared(fd.as_raw_fd())?;
                            if placeholder_size(node.as_raw_fd()).is_some() {
                                return Err(Errno::EAGAIN);
                            }
                            sys::truncate(fd.as_raw_fd(), size).map_err(errno)?;
                        }
                    }
                }
                if atime.is_some() || mtime.is_some() {
                    sys::set_times(node.as_raw_fd(), to_timespec(atime), to_timespec(mtime)).map_err(errno)?;
                }
                let st = sys::stat_fd(node.as_raw_fd()).map_err(errno)?;
                Ok(store.attr(&st, node.as_raw_fd()))
            }
        };

        // A file's length or times are its content's: a placeholder's is fetched before either is changed.
        let changes_content = size.is_some() || atime.is_some() || mtime.is_some();
        let st = match sys::stat_fd(node.as_raw_fd()) {
            Ok(st) => st,
            Err(e) => return reply.error(errno(e)),
        };
        if changes_content && kind_of(st.st_mode) == FileType::RegularFile && placeholder_size(node.as_raw_fd()).is_some() {
            let flags = if size.is_some() { libc::O_WRONLY } else { libc::O_RDONLY };
            // Cut to nothing: emptied, not fetched (truncate(1), a program that saves in place).
            let emptied = size == Some(0);
            store.when_here_or_emptied(req, node, flags, emptied, false, move |opened| match opened.and_then(|(fd, _)| finish(Some(&fd))) {
                Ok(attr) => reply.attr(&TTL, &attr),
                Err(e) => reply.error(e),
            });
            return;
        }

        match finish(None) {
            Ok(attr) => reply.attr(&TTL, &attr),
            Err(e) => reply.error(e),
        }
    }

    fn readlink(&self, _req: &Request, ino: INodeNo, reply: ReplyData) {
        match self.0.node(ino).and_then(|fd| sys::read_link(fd.as_raw_fd()).map_err(errno)) {
            Ok(target) => reply.data(&target),
            Err(e) => reply.error(e),
        }
    }

    fn mknod(&self, req: &Request, parent: INodeNo, name: &OsStr, mode: u32, umask: u32, _rdev: u32, _owner: fuser::Owner, reply: ReplyEntry) {
        if self.0.expected_of(req, parent, name) == Some(Op::File) {
            // Made already, in the store: the child's making it through the mount is only for the kernel to tell watchers.
            return match self.0.node(parent).and_then(|p| self.0.enter(parent, &p, name)) {
                Ok(attr) => reply.entry(&TTL, &attr, Generation(0)),
                Err(e) => reply.error(e),
            };
        }
        // Only plain files: pipes, sockets and devices are never synced, and have no place on a drive.
        if mode & libc::S_IFMT != libc::S_IFREG || desktop_trash(parent, name) {
            return reply.error(Errno::EPERM);
        }
        let store = &self.0;
        let result = store.node(parent).and_then(|p| {
            let cname = sys::cstr(name).map_err(errno)?;
            sys::open_at(p.as_raw_fd(), &cname, libc::O_WRONLY | libc::O_CREAT | libc::O_EXCL | libc::O_NOFOLLOW, (mode & !umask & 0o7777) as libc::mode_t).map_err(errno)?;
            store.enter(parent, &p, name)
        });
        match result {
            Ok(attr) => reply.entry(&TTL, &attr, Generation(0)),
            Err(e) => reply.error(e),
        }
    }

    fn mkdir(&self, req: &Request, parent: INodeNo, name: &OsStr, mode: u32, umask: u32, _owner: fuser::Owner, reply: ReplyEntry) {
        let store = &self.0;
        if desktop_trash(parent, name) {
            return reply.error(Errno::EPERM);
        }
        if store.expected_of(req, parent, name) == Some(Op::Folder) {
            return match store.node(parent).and_then(|p| store.enter(parent, &p, name)) {
                Ok(attr) => reply.entry(&TTL, &attr, Generation(0)),
                Err(e) => reply.error(e),
            };
        }
        let result = store.node(parent).and_then(|p| {
            let cname = sys::cstr(name).map_err(errno)?;
            sys::mkdir_at(p.as_raw_fd(), &cname, (mode & !umask & 0o7777) as libc::mode_t).map_err(errno)?;
            store.enter(parent, &p, name)
        });
        match result {
            Ok(attr) => reply.entry(&TTL, &attr, Generation(0)),
            Err(e) => reply.error(e),
        }
    }

    fn unlink(&self, req: &Request, parent: INodeNo, name: &OsStr, reply: ReplyEmpty) {
        if matches!(self.0.expected_of(req, parent, name), Some(Op::Gone { .. })) {
            // Gone already from the store: removed through the mount only for the kernel to tell watchers.
            return reply.ok();
        }
        self.remove(parent, name, 0, reply);
    }

    fn rmdir(&self, req: &Request, parent: INodeNo, name: &OsStr, reply: ReplyEmpty) {
        if matches!(self.0.expected_of(req, parent, name), Some(Op::Gone { .. })) {
            return reply.ok();
        }
        self.remove(parent, name, libc::AT_REMOVEDIR, reply);
    }

    fn symlink(&self, _req: &Request, parent: INodeNo, link_name: &OsStr, target: &Path, _owner: fuser::Owner, reply: ReplyEntry) {
        let store = &self.0;
        let result = store.node(parent).and_then(|p| {
            let cname = sys::cstr(link_name).map_err(errno)?;
            let ctarget = sys::cstr(target.as_os_str()).map_err(errno)?;
            sys::symlink_at(&ctarget, p.as_raw_fd(), &cname).map_err(errno)?;
            store.enter(parent, &p, link_name)
        });
        match result {
            Ok(attr) => reply.entry(&TTL, &attr, Generation(0)),
            Err(e) => reply.error(e),
        }
    }

    fn rename(&self, _req: &Request, parent: INodeNo, name: &OsStr, newparent: INodeNo, newname: &OsStr, flags: RenameFlags, _owner: Option<fuser::Owner>, reply: ReplyEmpty) {
        if flags.contains(RenameFlags::RENAME_WHITEOUT) {
            return reply.error(Errno::EINVAL);
        }
        if desktop_trash(newparent, newname) {
            return reply.error(Errno::EPERM);
        }
        let store = &self.0;
        let result = (|| {
            let from = store.node(parent)?;
            let to = store.node(newparent)?;
            // Nothing is put in the place of a download in progress.
            if store.hidden(to.as_raw_fd(), newname.as_bytes()) {
                return Err(Errno::EEXIST);
            }
            let cname = sys::cstr(name).map_err(errno)?;
            let cnew = sys::cstr(newname).map_err(errno)?;
            // An ordinary save within one directory cannot cross a sync boundary without
            // rules. Keep it independent of the length or spelling of the parent path.
            // Nor without rules to a name Proton's engine leaves out (a temporary file's, as "x.tmp"): that takes the item
            // out of sync as a rule would (live-readiness review of 16 December, finding 2).
            // Nor a swap of two names (RENAME_EXCHANGE): the item at the new name takes the old one, which may be a name
            // Proton's engine leaves out, so both directions are checked (security review of 18 December).
            let same_scope = parent == newparent
                && !flags.contains(RenameFlags::RENAME_EXCHANGE)
                && name.to_str().is_some()
                && newname.to_str().is_some_and(|new| !engine_leaves_out(new))
                && !checks_by_rules();
            if !same_scope && std::env::var_os("DADRIVE_CHECK_MOVES").is_some() {
                let old = store.child_path(parent, from.as_raw_fd(), name)?;
                let new = store.child_path(newparent, to.as_raw_fd(), newname)?;
                store.check_rename(from.as_raw_fd(), &cname, old.as_deref(), new.as_deref())?;
                if flags.contains(RenameFlags::RENAME_EXCHANGE) {
                    store.check_rename(to.as_raw_fd(), &cnew, new.as_deref(), old.as_deref())?;
                }
            }
            sys::rename_at(from.as_raw_fd(), &cname, to.as_raw_fd(), &cnew, flags.bits()).map_err(errno)
        })();
        match result {
            Ok(()) => reply.ok(),
            Err(e) => reply.error(e),
        }
    }

    fn link(&self, _req: &Request, ino: INodeNo, newparent: INodeNo, newname: &OsStr, reply: ReplyEntry) {
        let store = &self.0;
        let result = (|| {
            let fd = store.node(ino)?;
            let parent = store.node(newparent)?;
            let cname = sys::cstr(newname).map_err(errno)?;
            // A no-overwrite move can also be implemented as link followed by unlink.
            if std::env::var_os("DADRIVE_CHECK_MOVES").is_some() {
                // As for a rename: from a name that is not valid text, nothing leaves sync.
                if let Some(old) = store.sync_path(fd.as_raw_fd())? {
                    let new = store.child_path(newparent, parent.as_raw_fd(), newname)?;
                    if new.as_deref().is_none_or(path_leaves_out) || checks_by_rules() {
                        store.check_move(&old, new.as_deref(), false, true)?;
                    }
                }
            }
            sys::link_at(fd.as_raw_fd(), parent.as_raw_fd(), &cname).map_err(errno)?;
            store.enter(newparent, &parent, newname)
        })();
        match result {
            Ok(attr) => reply.entry(&TTL, &attr, Generation(0)),
            Err(e) => reply.error(e),
        }
    }

    fn open(&self, req: &Request, ino: INodeNo, flags: OpenFlags, _kill_suid_gid: bool, reply: ReplyOpen) {
        let store = self.0.clone();
        let node = match store.node(ino) {
            Ok(node) => node,
            Err(e) => return reply.error(e),
        };
        let registered = store.clone();
        store.when_here(req, node, flags.0, move |opened| match opened {
            Ok((fd, video)) => {
                // A stream must never populate the inode's shared page cache with a partial revision.
                let mode = if video.is_some() { FopenFlags::FOPEN_DIRECT_IO } else { FopenFlags::empty() };
                reply.opened(registered.add_handle(fd, flags.0, video), mode);
            }
            Err(e) => reply.error(e),
        });
    }

    fn read(&self, _req: &Request, _ino: INodeNo, fh: FileHandle, offset: u64, size: u32, _flags: OpenFlags, _lock_owner: Option<LockOwner>, reply: ReplyData) {
        let handle = match self.0.handle(fh) {
            Ok(handle) => handle,
            Err(e) => return reply.error(e),
        };
        if let Some(video) = &handle.video {
            return video.read(offset, size, reply);
        }
        let mut buffer = vec![0u8; size as usize];
        match sys::pread(handle.fd.as_raw_fd(), &mut buffer, offset) {
            Ok(length) => reply.data(&buffer[..length]),
            Err(e) => reply.error(errno(e)),
        }
    }

    fn write(&self, _req: &Request, _ino: INodeNo, fh: FileHandle, offset: u64, data: &[u8], _write_flags: WriteFlags, _flags: OpenFlags, _lock_owner: Option<LockOwner>, reply: ReplyWrite) {
        match self.0.handle(fh).and_then(|handle| sys::pwrite(handle.fd.as_raw_fd(), data, offset).map_err(errno)) {
            Ok(written) => reply.written(written as u32),
            Err(e) => reply.error(e),
        }
    }

    fn flush(&self, _req: &Request, _ino: INodeNo, _fh: FileHandle, _lock_owner: LockOwner, reply: ReplyEmpty) {
        reply.ok();
    }

    fn release(&self, _req: &Request, _ino: INodeNo, fh: FileHandle, _flags: OpenFlags, _lock_owner: Option<LockOwner>, _flush: bool, reply: ReplyEmpty) {
        let handle = self.0.handles.lock().unwrap_or_else(|e| e.into_inner()).remove(&fh.0);
        // Closed (the kernel releases a file only once the program's close has returned): the service is told once
        // nothing writes it any more, and it goes up.
        if let Some(inode) = handle.and_then(|h| h.writing) {
            self.0.note_writer(inode, false);
        }
        reply.ok();
    }

    fn fsync(&self, _req: &Request, _ino: INodeNo, fh: FileHandle, datasync: bool, reply: ReplyEmpty) {
        match self.0.handle(fh).and_then(|handle| sys::fsync(handle.fd.as_raw_fd(), datasync).map_err(errno)) {
            Ok(()) => reply.ok(),
            Err(e) => reply.error(e),
        }
    }

    fn opendir(&self, _req: &Request, ino: INodeNo, _flags: OpenFlags, reply: ReplyOpen) {
        let store = &self.0;
        let result = store.node(ino).and_then(|fd| {
            let entries = sys::read_dir(fd.as_raw_fd()).map_err(errno)?;
            let shown: Vec<(Vec<u8>, FileType, u64)> = entries
                .into_iter()
                .filter(|(name, _, _)| !store.hidden(fd.as_raw_fd(), name) && !desktop_trash(ino, OsStr::from_bytes(name)))
                .map(|(name, kind, inode)| (name, kind_of_entry(kind), store.to_kernel(inode)))
                .collect();
            let id = store.next_handle.fetch_add(1, Ordering::Relaxed);
            store.directories.lock().unwrap_or_else(|e| e.into_inner()).insert(id, Arc::new(shown));
            Ok(FileHandle(id))
        });
        match result {
            Ok(fh) => reply.opened(fh, FopenFlags::empty()),
            Err(e) => reply.error(e),
        }
    }

    fn readdir(&self, _req: &Request, ino: INodeNo, fh: FileHandle, offset: u64, mut reply: ReplyDirectory) {
        let Some(entries) = self.0.directories.lock().unwrap_or_else(|e| e.into_inner()).get(&fh.0).cloned() else {
            return reply.error(Errno::EBADF);
        };

        let mut at = offset;
        if at == 0 {
            if reply.add(ino, 1, FileType::Directory, ".") {
                return reply.ok();
            }
            at = 1;
        }
        if at == 1 {
            if reply.add(INodeNo::ROOT, 2, FileType::Directory, "..") {
                return reply.ok();
            }
            at = 2;
        }
        for (index, (name, kind, inode)) in entries.iter().enumerate().skip((at - 2) as usize) {
            if reply.add(INodeNo(*inode), index as u64 + 3, *kind, OsStr::from_bytes(name)) {
                break;
            }
        }
        reply.ok();
    }

    fn releasedir(&self, _req: &Request, _ino: INodeNo, fh: FileHandle, _flags: OpenFlags, reply: ReplyEmpty) {
        self.0.directories.lock().unwrap_or_else(|e| e.into_inner()).remove(&fh.0);
        reply.ok();
    }

    fn fsyncdir(&self, _req: &Request, ino: INodeNo, _fh: FileHandle, datasync: bool, reply: ReplyEmpty) {
        let result = self.0.node(ino).and_then(|fd| {
            let dir = sys::reopen(fd.as_raw_fd(), libc::O_RDONLY | libc::O_DIRECTORY).map_err(errno)?;
            sys::fsync(dir.as_raw_fd(), datasync).map_err(errno)
        });
        match result {
            Ok(()) => reply.ok(),
            Err(e) => reply.error(e),
        }
    }

    fn statfs(&self, _req: &Request, _ino: INodeNo, reply: ReplyStatfs) {
        match sys::statvfs(self.0.root.as_raw_fd()) {
            Ok(st) => reply.statfs(st.f_blocks, st.f_bfree, st.f_bavail, st.f_files, st.f_ffree, st.f_bsize as u32, st.f_namemax as u32, st.f_frsize as u32),
            Err(e) => reply.error(errno(e)),
        }
    }

    fn setxattr(&self, _req: &Request, ino: INodeNo, name: &OsStr, value: &[u8], flags: i32, _position: u32, reply: ReplyEmpty) {
        if !passed_name(name) {
            return reply.error(if own_name(name) { Errno::EPERM } else { Errno::ENOTSUP });
        }
        let result = self.0.node(ino).and_then(|fd| {
            let cname = sys::cstr(name).map_err(errno)?;
            sys::set_xattr(fd.as_raw_fd(), &cname, value, flags).map_err(errno)
        });
        match result {
            Ok(()) => reply.ok(),
            Err(e) => reply.error(e),
        }
    }

    fn getxattr(&self, _req: &Request, ino: INodeNo, name: &OsStr, size: u32, reply: ReplyXattr) {
        if !passed_name(name) {
            return reply.error(Errno::NO_XATTR);
        }
        let result = self.0.node(ino).and_then(|fd| {
            let cname = sys::cstr(name).map_err(errno)?;
            let mut buffer = vec![0u8; size as usize];
            let length = sys::get_xattr_raw(fd.as_raw_fd(), &cname, &mut buffer).map_err(errno)?;
            buffer.truncate(length);
            Ok((length, buffer))
        });
        match result {
            Ok((length, _)) if size == 0 => reply.size(length as u32),
            Ok((_, data)) => reply.data(&data),
            Err(e) => reply.error(e),
        }
    }

    fn listxattr(&self, _req: &Request, ino: INodeNo, size: u32, reply: ReplyXattr) {
        let result = self.0.node(ino).and_then(|fd| {
            let mut buffer = vec![0u8; 64 * 1024];
            let length = sys::list_xattr_raw(fd.as_raw_fd(), &mut buffer).map_err(errno)?;
            let shown: Vec<u8> = buffer[..length]
                .split(|b| *b == 0)
                .filter(|name| !name.is_empty() && passed_name(OsStr::from_bytes(name)))
                .flat_map(|name| name.iter().copied().chain(std::iter::once(0)))
                .collect();
            Ok(shown)
        });
        match result {
            Ok(list) if size == 0 => reply.size(list.len() as u32),
            Ok(list) if list.len() > size as usize => reply.error(Errno::ERANGE),
            Ok(list) => reply.data(&list),
            Err(e) => reply.error(e),
        }
    }

    fn removexattr(&self, _req: &Request, ino: INodeNo, name: &OsStr, reply: ReplyEmpty) {
        if !passed_name(name) {
            return reply.error(if own_name(name) { Errno::EPERM } else { Errno::NO_XATTR });
        }
        let result = self.0.node(ino).and_then(|fd| {
            let cname = sys::cstr(name).map_err(errno)?;
            sys::remove_xattr(fd.as_raw_fd(), &cname).map_err(errno)
        });
        match result {
            Ok(()) => reply.ok(),
            Err(e) => reply.error(e),
        }
    }

    fn access(&self, _req: &Request, _ino: INodeNo, _mask: AccessFlags, reply: ReplyEmpty) {
        // The kernel checks permissions itself (default_permissions).
        reply.ok();
    }

    fn create(&self, _req: &Request, parent: INodeNo, name: &OsStr, mode: u32, umask: u32, flags: i32, _kill_suid_gid: bool, _owner: fuser::Owner, reply: ReplyCreate) {
        let store = &self.0;
        if desktop_trash(parent, name) {
            return reply.error(Errno::EPERM);
        }
        let result = (|| {
            let p = store.node(parent)?;
            let cname = sys::cstr(name).map_err(errno)?;
            // Not cut by the open itself: the file may be there already, and is cut only once it is locked and known
            // to be one whose content is here (see `open_present`).
            let fd = sys::open_at(p.as_raw_fd(), &cname, (flags & !libc::O_TRUNC) | libc::O_CREAT | libc::O_NOFOLLOW, (mode & !umask & 0o7777) as libc::mode_t).map_err(errno)?;
            // Created now, or there already: either way the program holds it open from here, as any program would.
            let attr = store.enter(parent, &p, name)?;
            if placeholder_size(fd.as_raw_fd()).is_some() {
                // A placeholder opened by its name with O_CREAT: as a plain open, it waits for its content.
                return Err(Errno::EAGAIN);
            }
            lock_shared(fd.as_raw_fd())?;
            if placeholder_size(fd.as_raw_fd()).is_some() {
                // Emptied while the lock was waited for.
                return Err(Errno::EAGAIN);
            }
            if flags & libc::O_TRUNC != 0 {
                cut_to_nothing(&fd, flags)?;
            }
            Ok((attr, store.add_handle(fd, flags, None)))
        })();
        match result {
            Ok((attr, fh)) => reply.created(&TTL, &attr, Generation(0), fh, FopenFlags::empty()),
            Err(e) => reply.error(e),
        }
    }

    fn fallocate(&self, _req: &Request, _ino: INodeNo, fh: FileHandle, offset: u64, length: u64, mode: i32, reply: ReplyEmpty) {
        match self.0.handle(fh).and_then(|handle| sys::fallocate(handle.fd.as_raw_fd(), mode, offset, length).map_err(errno)) {
            Ok(()) => reply.ok(),
            Err(e) => reply.error(e),
        }
    }

    fn lseek(&self, _req: &Request, _ino: INodeNo, fh: FileHandle, offset: i64, whence: i32, reply: ReplyLseek) {
        match self.0.handle(fh).and_then(|handle| match &handle.video {
            Some(video) => video.seek(offset, whence),
            None => sys::lseek(handle.fd.as_raw_fd(), offset, whence).map_err(errno),
        }) {
            Ok(at) => reply.offset(at),
            Err(e) => reply.error(e),
        }
    }
}

impl Mount {
    fn remove(&self, parent: INodeNo, name: &OsStr, flags: i32, reply: ReplyEmpty) {
        let store = &self.0;
        let result = store.node(parent).and_then(|p| {
            if store.hidden(p.as_raw_fd(), name.as_bytes()) {
                return Err(Errno::ENOENT);
            }
            let cname = sys::cstr(name).map_err(errno)?;
            sys::unlink_at(p.as_raw_fd(), &cname, flags).map_err(errno)
        });
        match result {
            Ok(()) => reply.ok(),
            Err(e) => reply.error(e),
        }
    }
}

/// Whether the service has rules for the folder (DADRIVE_CHECK_MOVES=rules): every rename and link is asked about
/// then. Otherwise ("names") only one to a name that is not valid text, or one Proton's engine leaves out, which sync
/// leaves out whatever the rules.
fn checks_by_rules() -> bool {
    std::env::var_os("DADRIVE_CHECK_MOVES").is_some_and(|mode| mode != "names")
}

/// Whether Proton's engine may leave out an item of this name, as a file's or a folder's: the service's
/// NeverSynced.IsLeftOutByTheEngine (EngineRuleTests there and a test here hold the same cases). Taken widely, as for either kind:
/// a rename to such a name is only asked about, and the service, which knows the kind, decides.
fn engine_leaves_out(name: &str) -> bool {
    let lower = name.to_lowercase();
    if lower == ".tmp.driveupload" || lower == ".tmp.drivedownload" {
        return true;
    }
    let extension = match lower.rfind('.') {
        Some(at) if at + 1 < lower.len() => &lower[at..],
        _ => "",
    };
    (name.starts_with('~') && lower.ends_with(".tmp"))
        || name.starts_with("~$")
        || name.starts_with(".~")
        || matches!(extension, ".crdownload" | ".download" | ".partial" | ".part" | ".temp" | ".tmp" | ".~tmp")
}

/// Whether any name on a path below the folder is one the engine may leave out (see `engine_leaves_out`).
fn path_leaves_out(path: &str) -> bool {
    path.split('/').any(engine_leaves_out)
}

#[cfg(test)]
mod tests {
    /// The cases of the service's EngineRuleTests, as a file's names: a rename to one is asked about.
    #[test]
    fn names_the_engine_leaves_out_are_asked_about() {
        for name in ["a.tmp", "A.TMP", "~report.tmp", "~$budget.xlsx", ".~lock.notes.odt#", "film.part", "x.partial", "x.crdownload", "x.download", "x.temp", "x.~tmp", ".tmp.driveupload", ".TMP.DriveDownload", ".tmp"] {
            assert!(engine_leaves_out(name), "{name}");
        }
        for name in ["a.txt", "tmp", "a.tmp.txt", "notes~", "a.", "part", "report.tmpl", "~report.txt"] {
            assert!(!engine_leaves_out(name), "{name}");
        }
        assert!(path_leaves_out("docs/a.tmp"));
        assert!(path_leaves_out(".tmp.driveupload/a.txt"));
        assert!(!path_leaves_out("docs/a.txt"));
    }

    use super::*;

    #[test]
    fn downloads_are_told_by_their_names() {
        assert!(named_as_download(b".~photo.jpg-Temp-ab12CD.tmp"));
        assert!(named_as_download(b".~a-Temp-abcdef123456.tmp"));
        assert!(!named_as_download(b".~a-Temp-abc.tmp"));
        assert!(!named_as_download(b"photo.jpg"));
        assert!(!named_as_download(b".~a-Temp-ab_2cd.tmp"));
        assert!(!named_as_download(b"~a-Temp-ab12cd.tmp"));
    }

    #[test]
    fn states_are_read_as_dadrive_writes_them() {
        assert_eq!(parse_state(b"v1"), Some(None));
        assert_eq!(parse_state(b"v1 p=12345:638000000000000000 k s=12345:638000000000000000"), Some(Some(12345)));
        assert_eq!(parse_state(b"v1 p=12345"), None);
        assert_eq!(parse_state(b"v1 k f"), Some(None));
        assert_eq!(parse_state(b"v2 p=1"), None);
        assert_eq!(parse_state(b"v1 p="), None);
        assert_eq!(parse_state(b"v1 p=-1"), None);
        assert_eq!(parse_state(b"v1 p=1:0 p=2:0"), None);
        assert_eq!(parse_state(b"v1 s=0:3155378975999999999"), Some(None));
        for invalid in ["v1 ", "v1 k k", "v1 f f", "v1 x", "v1 s=1:0 s=1:0", "v1 s=1:3155378976000000000",
                        "v1 p=9223372036854775808:0", "v1 s=+1:0", "v1 s=:0", "v1 p=2:"] {
            assert_eq!(parse_state(invalid.as_bytes()), None, "{invalid}");
        }
    }

    #[test]
    fn the_kernel_is_asked_to_forget_past_half_the_descriptors_down_to_three_eighths() {
        assert_eq!(Budget::of_limit(524_288), Budget { high: 262_144, low: 196_608 });
        assert_eq!(Budget::of_limit(1024), Budget { high: 512, low: 384 });
        // No limit to speak of: still a budget, far past any Drive.
        assert_eq!(Budget::of_limit(u64::MAX), Budget { high: 1 << 23, low: (1 << 24) / 8 * 3 });
        // A limit too small to work with still leaves room for some.
        assert_eq!(Budget::of_limit(10), Budget { high: 64, low: 32 });
    }

    #[test]
    fn a_reader_that_ended_gave_up() {
        assert!(gave_up(u32::MAX - 1));
        assert!(!gave_up(std::process::id()));
    }
}
