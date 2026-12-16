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

/// What an open is, by the program's name, its command line and the open's flags. A program named for thumbnails is
/// taken for a thumbnailer: the desktops have more than any list holds (Mint's `xreader-thumbnailer` and
/// `xapp-*-thumbnailer`s were on none, and browsing a folder fetched every PDF in it). Named for thumbnails is
/// "thumbnail" in the name it was started by, or in the kernel's 15 bytes of it, or cut short at their end (see
/// [`named_for_thumbnails`]); "thumb" alone was taken for it once, which made gThumb, an image viewer, a thumbnailer:
/// a picture opened in it on purpose was refused (review of 16 December, A5).
pub fn classify(program: &str, command_line: Option<&[u8]>, flags: i32) -> Reader {
    if flags & libc::O_NOATIME != 0 {
        Reader::Sniff
    } else if BACKGROUND.iter().any(|start| program.starts_with(start))
        || named_for_thumbnails(program, command_line.and_then(|line| line.split(|b| *b == 0).next()).map(|started| started.rsplit(|b| *b == b'/').next().unwrap_or(started)))
        || (KDE_WORKERS.contains(&program) && command_line.is_some_and(runs_thumbnails))
    {
        Reader::Background
    } else {
        Reader::Program
    }
}

/// Whether a program is named for thumbnails: by the name it was started by (`started`, in full, when the command line
/// could be read), or else by the kernel's name for it (`program`, at most 15 bytes). In full, a thumbnailer's says
/// "thumbnail" (`gsf-office-thumbnailer`, `vipsthumbnail`, `ThumbnailMaker`); a viewer's that only says "thumb" (gThumb)
/// is the user's program. In the kernel's 15 bytes the end may be cut off: `xapp-epub-thumb` is
/// `xapp-epub-thumbnailer`, while a name shorter than 15 bytes is whole, and `gthumb` is gThumb.
fn named_for_thumbnails(program: &str, started: Option<&[u8]>) -> bool {
    const THUMBNAIL: &[u8] = b"thumbnail";
    const CUT_AT: usize = 15;
    let has = |name: &[u8]| name.windows(THUMBNAIL.len()).any(|w| w.eq_ignore_ascii_case(THUMBNAIL));
    match started {
        Some(full) if !full.is_empty() => has(full),
        _ => {
            let name = program.as_bytes();
            has(name)
                || (name.len() == CUT_AT
                    && (5..THUMBNAIL.len()).any(|kept| name.len() >= kept && name[name.len() - kept..].eq_ignore_ascii_case(&THUMBNAIL[..kept])))
        }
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
    let command_line = std::fs::read(format!("/proc/{process}/cmdline")).ok();
    classify(&name, command_line.as_deref(), flags)
}

/// The process a thread is of: the kernel says which thread opened a file, and a thread's own name can be anything
/// (a program's worker threads are named after their work).
pub fn process_of(thread: u32) -> Option<u32> {
    let status = std::fs::read_to_string(format!("/proc/{thread}/status")).ok()?;
    status.lines().find_map(|line| line.strip_prefix("Tgid:"))?.trim().parse().ok()
}

/// The processes that started a process, its parent first, up to `most` of them (not the system's first process).
pub fn ancestors_of(process: u32, most: usize) -> Vec<u32> {
    let mut found = Vec::new();
    let mut current = process;
    while found.len() < most {
        let Some(parent) = std::fs::read_to_string(format!("/proc/{current}/status"))
            .ok()
            .and_then(|status| status.lines().find_map(|line| line.strip_prefix("PPid:")).and_then(|value| value.trim().parse::<u32>().ok()))
        else {
            break;
        };
        if parent <= 1 {
            break;
        }
        found.push(parent);
        current = parent;
    }
    found
}

/// How long after a thumbnailer is refused a file, an open of it by a program that started that thumbnailer is taken
/// for the same thumbnail (see `Refusals`).
pub const FALLBACK_WINDOW: std::time::Duration = std::time::Duration::from_secs(5);

/// The most refusals kept for `Refusals`.
const MOST_REFUSALS: usize = 256;

/// The thumbnailers refused a file not here, a few seconds back: the file, and the processes that started each one.
/// A file manager's thumbnail factory that sees its thumbnailer fail may make the thumbnail itself, by reading the
/// file in the file manager's own process (Cinnamon's does, for every picture: Nemo fetched each one it showed): an
/// open of that file by one of those processes within `FALLBACK_WINDOW` is taken for that, and refused as well. Any
/// other open, by them later or by any other program, is the user's.
#[derive(Default)]
pub struct Refusals {
    recent: std::sync::Mutex<std::collections::VecDeque<(std::time::Instant, u64, Vec<u32>)>>,
}

impl Refusals {
    /// A background reader was refused the file `inode`; `starters` are the processes that started it.
    pub fn refused(&self, inode: u64, starters: Vec<u32>, now: std::time::Instant) {
        if starters.is_empty() {
            return;
        }
        let mut recent = self.recent.lock().unwrap_or_else(|e| e.into_inner());
        recent.retain(|(when, _, _)| now.duration_since(*when) < FALLBACK_WINDOW);
        if recent.len() >= MOST_REFUSALS {
            recent.pop_front();
        }
        recent.push_back((now, inode, starters));
    }

    /// Whether an open of `inode` by `process` is a thumbnail factory's own try after its thumbnailer was refused.
    pub fn is_fallback(&self, inode: u64, process: u32, now: std::time::Instant) -> bool {
        let recent = self.recent.lock().unwrap_or_else(|e| e.into_inner());
        recent.iter().any(|(when, refused, starters)| *refused == inode && now.duration_since(*when) < FALLBACK_WINDOW && starters.contains(&process))
    }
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
    fn any_program_named_for_thumbnails_is_a_thumbnailer() {
        // Names as the kernel keeps them (cut to 15 bytes), with the command line not to be read.
        for name in ["xreader-thumbna", "xapp-epub-thumb", "xapp-raw-thumbn", "atril-thumbnail", "ThumbnailMaker"] {
            assert_eq!(classify(name, None, libc::O_RDONLY), Reader::Background, "{name}");
        }
        // Cut to 15 bytes by the kernel: told by the name it was started by.
        assert_eq!(classify("gsf-office-thum", Some(b"gsf-office-thumbnailer\0-i\0/tmp/a.odt\0"), libc::O_RDONLY), Reader::Background);
        assert_eq!(classify("gsf-office-thum", Some(b"/usr/bin/gsf-office-thumbnailer\0"), libc::O_RDONLY), Reader::Background);
        // A program of the user's, whatever its arguments hold.
        assert_eq!(classify("xreader", Some(b"xreader\0/home/me/thumbs/a.pdf\0"), libc::O_RDONLY), Reader::Program);
    }

    /// Review of 16 December, A5: "thumb" in a name was taken for a thumbnailer, and gThumb, an image viewer, was refused
    /// a picture on the Drive only that the user opened in it, with nothing said.
    #[test]
    fn gthumb_is_an_image_viewer_not_a_thumbnailer() {
        assert_eq!(classify("gthumb", Some(b"/usr/bin/gthumb\0/home/me/Pictures/photo.jpg\0"), libc::O_RDONLY), Reader::Program);
        assert_eq!(classify("gthumb", Some(b"/app/bin/gthumb\0"), libc::O_RDONLY), Reader::Program);
        assert_eq!(classify("gthumb", None, libc::O_RDONLY), Reader::Program);
        // A name shorter than the kernel's 15 bytes is whole: "thumb" at its end is not "thumbnail" cut short.
        assert_eq!(classify("my-thumb", None, libc::O_RDONLY), Reader::Program);
        // Thumbnailers named so stay thumbnailers, whichever name is seen.
        assert_eq!(classify("vipsthumbnail", Some(b"vipsthumbnail\0a.jpg\0"), libc::O_RDONLY), Reader::Background);
        assert_eq!(classify("xapp-epub-thumb", Some(b"/usr/bin/xapp-epub-thumbnailer\0-i\0a.epub\0"), libc::O_RDONLY), Reader::Background);
        assert_eq!(classify("xapp-epub-thumb", None, libc::O_RDONLY), Reader::Background);
    }

    #[test]
    fn a_file_manager_reading_a_file_just_refused_to_its_thumbnailer_is_refused_and_later_not() {
        let refusals = Refusals::default();
        let at = std::time::Instant::now();
        // Nemo (100) started bwrap (200), which ran the thumbnailer that was refused file 7.
        refusals.refused(7, vec![200, 100, 50], at);
        assert!(refusals.is_fallback(7, 100, at + std::time::Duration::from_millis(30)));
        assert!(refusals.is_fallback(7, 200, at + std::time::Duration::from_millis(30)));
        // Another file, another program, or later: the user's.
        assert!(!refusals.is_fallback(8, 100, at + std::time::Duration::from_millis(30)));
        assert!(!refusals.is_fallback(7, 300, at + std::time::Duration::from_millis(30)));
        assert!(!refusals.is_fallback(7, 100, at + FALLBACK_WINDOW));
        // Kept to a limit, the oldest going first.
        for inode in 100..100 + MOST_REFUSALS as u64 {
            refusals.refused(inode, vec![100], at);
        }
        assert!(!refusals.is_fallback(7, 100, at));
        assert!(refusals.is_fallback(100 + MOST_REFUSALS as u64 - 1, 100, at));
    }

    #[test]
    fn a_process_s_starters_are_found() {
        let starters = ancestors_of(std::process::id(), 8);
        assert!(!starters.is_empty());
        assert!(!starters.contains(&1));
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
