// SPDX-License-Identifier: GPL-3.0-or-later
//
// The list of background readers and the ways of telling them apart are those of kosidhar/proton-drive-linux
// (native-vfs/src/readers.rs, MIT, (c) 2026 Gautam Chauhan), found there on real desktops.

//! Who opens a file whose content is not here. A program the user started gets it fetched; a thumbnailer or a search
//! indexer, which opens files nobody asked to see, is refused at once and nothing is downloaded: else showing a folder
//! in a file manager would fetch every file in it.

/// Whose open it is.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Reader {
    /// A program of the user's: the file is fetched.
    Program,
    /// A thumbnailer or search indexer.
    Background,
    /// GIO finding out a file's type by reading its start, which it does with `O_NOATIME` (a file manager listing a
    /// folder does it for every file).
    Sniff,
}

/// Thumbnailers and indexers, by the start of their name as the kernel keeps it (15 bytes at most).
const BACKGROUND: [&str; 18] = [
    "glycin-thumbnai",
    "gdk-pixbuf-thum",
    "gst-video-thumb",
    "gst-audio-thumb",
    "papers-thumbnai",
    "evince-thumbnai",
    "totem-video-thu",
    "ffmpegthumbnail",
    "gnome-thumbnail",
    "heif-thumbnail",
    "gnome-epub-thum",
    "localsearch-3",
    "localsearch-ext",
    "tracker-miner-f",
    "tracker-extract",
    // KDE: baloo_file, baloo_file_extractor, baloo_filemetadata_temp_extractor; kio_thumbnail run on its own.
    "baloo_file",
    "kio_thumbnail",
    // Xfce and LXQt.
    "tumblerd",
];

/// KDE's workers run thumbnailers and the user's own file operations alike (Dolphin's copies): only one running the
/// thumbnail protocol is a background reader.
const KDE_WORKERS: [&str; 2] = ["kioworker", "kioslave5"];

/// What an open is, by the program's name, its command line (looked at for KDE's workers only) and the open's flags.
pub fn classify(program: &str, command_line: Option<&[u8]>, flags: i32) -> Reader {
    if flags & libc::O_NOATIME != 0 {
        Reader::Sniff
    } else if BACKGROUND.iter().any(|start| program.starts_with(start))
        || (KDE_WORKERS.contains(&program) && command_line.is_some_and(runs_thumbnails))
    {
        Reader::Background
    } else {
        Reader::Program
    }
}

fn runs_thumbnails(command_line: &[u8]) -> bool {
    command_line.split(|b| *b == 0).skip(1).any(|argument| {
        argument == b"thumbnail"
            || argument == b"thumbnail.so"
            || argument == b"kio_thumbnail.so"
            || argument.ends_with(b"/thumbnail.so")
            || argument.ends_with(b"/kio_thumbnail.so")
    })
}

/// What an open by a thread is. A program that cannot be looked at counts as the user's.
pub fn classify_thread(thread: u32, flags: i32) -> Reader {
    if flags & libc::O_NOATIME != 0 {
        return Reader::Sniff;
    }
    let Some(process) = process_of(thread) else {
        return Reader::Program;
    };
    let name = name_of(process);
    let command_line = if KDE_WORKERS.contains(&name.as_str()) { std::fs::read(format!("/proc/{process}/cmdline")).ok() } else { None };
    classify(&name, command_line.as_deref(), flags)
}

/// The process a thread is of: the kernel says which thread opened a file, and a thread's own name can be anything
/// (a program's worker threads are named after their work).
pub fn process_of(thread: u32) -> Option<u32> {
    let status = std::fs::read_to_string(format!("/proc/{thread}/status")).ok()?;
    status.lines().find_map(|line| line.strip_prefix("Tgid:"))?.trim().parse().ok()
}

/// A process's name as the kernel keeps it; empty if it cannot be read.
pub fn name_of(process: u32) -> String {
    std::fs::read_to_string(format!("/proc/{process}/comm")).map(|name| name.trim_end_matches('\n').to_string()).unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn thumbnailers_and_indexers_are_known_by_name() {
        assert_eq!(classify("glycin-thumbnai", None, libc::O_RDONLY), Reader::Background);
        assert_eq!(classify("baloo_file_extr", None, libc::O_RDONLY), Reader::Background);
        assert_eq!(classify("tracker-extract", None, libc::O_RDONLY), Reader::Background);
        assert_eq!(classify("vlc", None, libc::O_RDONLY), Reader::Program);
        assert_eq!(classify("nautilus", None, libc::O_RDONLY), Reader::Program);
    }

    #[test]
    fn a_kde_worker_is_a_thumbnailer_only_when_it_runs_thumbnails() {
        let thumbnails = b"/usr/lib/kf6/kioworker\0/usr/lib/qt6/plugins/kf6/kio/thumbnail.so\0thumbnail\0";
        let copies = b"/usr/lib/kf6/kioworker\0/usr/lib/qt6/plugins/kf6/kio/file.so\0file\0";
        assert_eq!(classify("kioworker", Some(thumbnails), libc::O_RDONLY), Reader::Background);
        assert_eq!(classify("kioworker", Some(copies), libc::O_RDONLY), Reader::Program);
        assert_eq!(classify("kioworker", None, libc::O_RDONLY), Reader::Program);
    }

    #[test]
    fn an_open_without_access_time_is_a_sniff() {
        assert_eq!(classify("nautilus", None, libc::O_RDONLY | libc::O_NOATIME), Reader::Sniff);
    }

    #[test]
    fn a_thread_is_known_by_its_process() {
        assert_eq!(process_of(std::process::id()), Some(std::process::id()));
        assert!(!name_of(std::process::id()).is_empty());
    }
}
