// SPDX-License-Identifier: GPL-3.0-or-later

//! dadrive-mount: shows DA Drive's store of an on-demand folder at the place the user chose, through FUSE, without
//! privileges (the distribution's fusermount3 mounts it). Started and watched by DA Drive's service, which it talks to
//! over its standard input and output (see `link`); it ends, and unmounts, when the service says so or ends itself.
//!
//! Usage: `dadrive-mount <store> <mount point>`

mod fs;
mod link;
mod sys;

use std::path::PathBuf;
use std::sync::mpsc;
use std::sync::Arc;
use std::time::Duration;

use fuser::{Config, MountOption, SessionACL};

/// How many kernel requests are answered at once. A fetch never holds one: it waits on a thread of its own.
const REQUEST_THREADS: usize = 4;

fn main() {
    let arguments: Vec<PathBuf> = std::env::args_os().skip(1).map(PathBuf::from).collect();
    let [store, mount_point] = arguments.as_slice() else {
        eprintln!("usage: dadrive-mount <store> <mount point>");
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

    sys::raise_descriptor_limit();

    let link = link::Link::new();
    let store = match fs::Store::open(store, link.clone()) {
        Ok(store) => Arc::new(store),
        Err(error) => {
            eprintln!("dadrive-mount: the store cannot be opened: {error}");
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

    let session = match fuser::Session::new(fs::Mount(store.clone()), mount_point, &config) {
        Ok(session) => session,
        Err(error) => {
            eprintln!("dadrive-mount: the folder cannot be mounted: {error}");
            std::process::exit(4);
        }
    };

    let background = match session.spawn() {
        Ok(background) => background,
        Err(error) => {
            eprintln!("dadrive-mount: the mount cannot be served: {error}");
            std::process::exit(5);
        }
    };
    let notifier = background.notifier();

    let (end, ended) = mpsc::channel::<&'static str>();

    {
        let end = end.clone();
        let link = link.clone();
        let store = store.clone();
        std::thread::Builder::new()
            .name("service".into())
            .spawn(move || {
                let why = match link.read(&|change| store.forget_changed(&notifier, change.parent, &change.name, change.inode, change.gone)) {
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

    link.mounted();

    let why = ended.recv().unwrap_or("unknown");
    eprintln!("dadrive-mount: unmounting ({why})");

    // Unmounted lazily: a program still in the folder keeps it until it leaves, but nothing new reaches it. The
    // session is waited for a few seconds at most.
    let (done, finished) = mpsc::channel();
    std::thread::spawn(move || {
        let _ = done.send(background.umount_and_join());
    });
    match finished.recv_timeout(Duration::from_secs(8)) {
        Ok(Ok(())) => std::process::exit(0),
        Ok(Err(error)) => {
            eprintln!("dadrive-mount: unmounted, not ended cleanly: {error}");
            std::process::exit(0);
        }
        Err(_) => {
            eprintln!("dadrive-mount: the mount did not end in time");
            std::process::exit(6);
        }
    }
}
