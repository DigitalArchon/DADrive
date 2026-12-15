// SPDX-License-Identifier: GPL-3.0-or-later

//! dadrive-mount: shows DA Drive's store of an on-demand folder at the place the user chose, through FUSE, without
//! privileges (the distribution's fusermount3 mounts it). Started and watched by DA Drive's service, which it talks to
//! over its standard input and output (see `link`); it ends, and unmounts, when the service says so or ends itself.
//!
//! Usage: `dadrive-mount <store> <mount point>`
//!
//! Ends with 0 when told to (by the service, or a signal), 10 when the mount was ended from outside (ejected in a file
//! manager, or `fusermount3 -u`): the service does not mount it again by itself then. Anything else is a failure.

mod fs;
mod announce;
mod link;
mod readers;
mod sys;
mod video;

use std::io::Write;
use std::os::unix::fs::MetadataExt;
use std::path::PathBuf;
use std::sync::mpsc;
use std::sync::Arc;
use std::time::Duration;

use fuser::{Config, MountOption, SessionACL};

/// How many kernel requests are answered at once. A fetch never holds one: it waits on a thread of its own.
const REQUEST_THREADS: usize = 4;

/// The exit code when the mount was ended from outside.
const EJECTED: i32 = 10;

/// Says something on standard error, for the service's log. Never fails: a full disk under the log must not end the
/// mount (a write that fails would make `eprintln!` panic).
pub fn say(what: &str) {
    let _ = writeln!(std::io::stderr(), "dadrive-mount: {what}");
}

/// Whether something is mounted at the place already (another mount stacked on it would hide the first), or a mount
/// there is dead: either way, nothing is mounted on top.
fn taken(mount_point: &std::path::Path) -> Option<String> {
    let place = match std::fs::symlink_metadata(mount_point) {
        Ok(place) if place.is_dir() => place,
        Ok(_) => return Some("the place is not a folder".into()),
        Err(error) => return Some(format!("the place cannot be looked at ({error})")),
    };
    let parent = mount_point.parent().and_then(|p| std::fs::metadata(p).ok());
    match parent {
        Some(parent) if parent.dev() != place.dev() || parent.ino() == place.ino() => Some("something is mounted there already".into()),
        Some(_) => None,
        None => Some("the place's folder cannot be looked at".into()),
    }
}

fn main() {
    let arguments: Vec<PathBuf> = std::env::args_os().skip(1).map(PathBuf::from).collect();
    if let [subcommand, mount_point] = arguments.as_slice() {
        if subcommand.as_os_str() == announce::SUBCOMMAND {
            announce::child_main(mount_point.clone());
        }
    }
    let [store, mount_point] = arguments.as_slice() else {
        say("usage: dadrive-mount <store> <mount point>");
        std::process::exit(2);
    };

    // Signals that end the helper are taken on one thread, by waiting for them, so that none interrupts a request.
    let mut ending: libc::sigset_t = unsafe { std::mem::zeroed() };
    unsafe {
        libc::sigemptyset(&mut ending);
        for signal in [libc::SIGTERM, libc::SIGINT, libc::SIGHUP] {
            libc::sigaddset(&mut ending, signal);
        }
        libc::pthread_sigmask(libc::SIG_BLOCK, &ending, std::ptr::null_mut());
        // A service that closed its end is seen by reading, not by being killed while writing.
        libc::signal(libc::SIGPIPE, libc::SIG_IGN);
    }

    let budget = fs::Budget::of_limit(sys::raise_descriptor_limit());

    // Descriptors kept for the unmount, given up only for it: unmounting starts fusermount3, which takes some, and
    // with every one in use (a program opening files without end) it could not be started, and the mount was left
    // dead at the place until DA Drive cleared it.
    let spare: Vec<std::fs::File> = (0..8).filter_map(|_| std::fs::File::open("/dev/null").ok()).collect();

    // The kernel gives each new item the mode the program asked for and its umask apart: this process's own umask must
    // not narrow it again.
    unsafe { libc::umask(0) };

    if let Some(why) = taken(mount_point) {
        say(&format!("not mounted: {why}"));
        std::process::exit(2);
    }

    let link = link::Link::new();
    let store = match fs::Store::open(store, link.clone(), budget) {
        Ok(store) => Arc::new(store),
        Err(error) => {
            say(&format!("the store cannot be opened: {error}"));
            std::process::exit(3);
        }
    };

    let mut config = Config::default();
    config.mount_options = vec![
        MountOption::FSName("dadrive".into()),
        MountOption::Subtype("dadrive".into()),
        MountOption::DefaultPermissions,
        MountOption::NoSuid,
        MountOption::NoDev,
        MountOption::NoAtime,
        MountOption::RW,
    ];
    config.acl = SessionACL::Owner;
    config.n_threads = Some(REQUEST_THREADS);
    config.clone_fd = true;

    let (end, ended) = mpsc::channel::<&'static str>();

    // Started before the mount opens /dev/fuse, so that the child never holds it (see announce).
    let announcer = match announce::Announcer::start(mount_point) {
        Ok(announcer) => Some(announcer),
        Err(error) => {
            say(&format!("changes behind the mount will not be announced: {error}"));
            None
        }
    };

    let session = match fuser::Session::new(fs::Mount(store.clone(), end.clone()), mount_point, &config) {
        Ok(session) => session,
        Err(error) => {
            say(&format!("the folder cannot be mounted: {error}"));
            std::process::exit(4);
        }
    };

    let background = match session.spawn() {
        Ok(background) => background,
        Err(error) => {
            say(&format!("the mount cannot be served: {error}"));
            std::process::exit(5);
        }
    };
    let notifier = background.notifier();
    store.set_notifier(background.notifier());
    store.keep_to_budget();

    {
        let end = end.clone();
        let link = link.clone();
        let store = store.clone();
        std::thread::Builder::new()
            .name("service".into())
            .spawn(move || {
                let changed = |change: link::Change| store.forget_changed(&notifier, change.parent, &change.name, change.inode, change.gone);
                let why = match link.read(&changed, &|| store.forget_all(&notifier)) {
                    link::Ending::Asked => "asked",
                    link::Ending::LineClosed => "service gone",
                };
                let _ = end.send(why);
            })
            .expect("a thread can be started");
    }

    std::thread::Builder::new()
        .name("signals".into())
        .spawn(move || {
            let mut signal = 0;
            unsafe { libc::sigwait(&ending, &mut signal) };
            let _ = end.send("signal");
        })
        .expect("a thread can be started");

    if let Some(mut announcer) = announcer {
        let queue = Arc::new(announce::Queue::default());
        store.set_announcer(announcer.pid(), queue.clone());
        let store = store.clone();
        let mount_point = mount_point.clone();
        std::thread::Builder::new()
            .name("announce".into())
            .spawn(move || {
                loop {
                    let change = queue.next();
                    if !announcer.is_alive() {
                        match announce::Announcer::start(&mount_point) {
                            Ok(fresh) => {
                                announcer = fresh;
                                // A new child, another process: the mount knows it by its number.
                                store.set_announcer_pid(announcer.pid());
                            }
                            Err(_) => continue,
                        }
                    }
                    let Ok(name) = String::from_utf8(change.name.clone()) else { continue };
                    store.expect(change.folder_kernel, &change.name, Some(change.op));
                    let _ = announcer.announce(change.op, &change.dir, change.folder_inode, &name);
                    store.expect(change.folder_kernel, &change.name, None);
                }
            })
            .expect("a thread can be started");
    }

    link.mounted();

    let why = ended.recv().unwrap_or("unknown");
    if why == "unmounted" {
        say("the mount was ended from outside");
        drop(background);
        std::process::exit(EJECTED);
    }
    say(&format!("unmounting ({why})"));
    drop(spare);

    // Unmounted lazily: a program still in the folder keeps it until it leaves, but nothing new reaches it. The
    // session is waited for a few seconds at most.
    let (done, finished) = mpsc::channel();
    std::thread::spawn(move || {
        let _ = done.send(background.umount_and_join());
    });
    match finished.recv_timeout(Duration::from_secs(8)) {
        Ok(Ok(())) => std::process::exit(0),
        Ok(Err(error)) => {
            say(&format!("unmounted, not ended cleanly: {error}"));
            std::process::exit(0);
        }
        Err(_) => {
            say("the mount did not end in time");
            std::process::exit(6);
        }
    }
}
