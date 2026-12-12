// SPDX-License-Identifier: GPL-3.0-or-later

//! The few system calls the mount makes on the store, each on a descriptor it holds: nothing is looked up by a path
//! that a rename could redirect, except below a descriptor and one name at a time.

use std::ffi::{CStr, CString, OsStr};
use std::io;
use std::os::fd::{AsRawFd, FromRawFd, OwnedFd, RawFd};
use std::os::unix::ffi::OsStrExt;

pub fn cstr(name: &OsStr) -> io::Result<CString> {
    CString::new(name.as_bytes()).map_err(|_| io::Error::from_raw_os_error(libc::EINVAL))
}

fn check(result: libc::c_int) -> io::Result<libc::c_int> {
    if result < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(result)
    }
}

fn check_size(result: libc::ssize_t) -> io::Result<usize> {
    if result < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(result as usize)
    }
}

/// The path through which the kernel reaches what a descriptor holds, an `O_PATH` one included.
pub fn proc_path(fd: RawFd) -> CString {
    CString::new(format!("/proc/self/fd/{fd}")).expect("no NUL in a number")
}

pub fn open_at(dir: RawFd, name: &CStr, flags: libc::c_int, mode: libc::mode_t) -> io::Result<OwnedFd> {
    let fd = check(unsafe { libc::openat(dir, name.as_ptr(), flags | libc::O_CLOEXEC, mode as libc::c_uint) })?;
    Ok(unsafe { OwnedFd::from_raw_fd(fd) })
}

/// Opens again what an `O_PATH` descriptor holds, for reading or writing its content.
pub fn reopen(fd: RawFd, flags: libc::c_int) -> io::Result<OwnedFd> {
    let path = proc_path(fd);
    let flags = flags & !(libc::O_CREAT | libc::O_EXCL | libc::O_NOCTTY | libc::O_NOFOLLOW);
    let fd = check(unsafe { libc::open(path.as_ptr(), flags | libc::O_CLOEXEC) })?;
    Ok(unsafe { OwnedFd::from_raw_fd(fd) })
}

pub fn stat_fd(fd: RawFd) -> io::Result<libc::stat> {
    let mut st: libc::stat = unsafe { std::mem::zeroed() };
    check(unsafe { libc::fstatat(fd, c"".as_ptr(), &mut st, libc::AT_EMPTY_PATH | libc::AT_SYMLINK_NOFOLLOW) })?;
    Ok(st)
}

/// An extended attribute of a regular file or folder held by `fd`: None when it has none of that name.
pub fn get_xattr(fd: RawFd, name: &CStr) -> io::Result<Option<Vec<u8>>> {
    let path = proc_path(fd);
    let mut buffer = vec![0u8; 64];
    loop {
        let result = unsafe { libc::getxattr(path.as_ptr(), name.as_ptr(), buffer.as_mut_ptr().cast(), buffer.len()) };
        if result >= 0 {
            buffer.truncate(result as usize);
            return Ok(Some(buffer));
        }

        let error = io::Error::last_os_error();
        match error.raw_os_error() {
            Some(libc::ENODATA) => return Ok(None),
            Some(libc::ERANGE) if buffer.len() < 64 * 1024 => buffer.resize(buffer.len() * 4, 0),
            _ => return Err(error),
        }
    }
}

/// The raw call, for passing a reader's own extended attributes through: what it asked for, as the kernel gives it.
pub fn get_xattr_raw(fd: RawFd, name: &CStr, buffer: &mut [u8]) -> io::Result<usize> {
    let path = proc_path(fd);
    let pointer = if buffer.is_empty() { std::ptr::null_mut() } else { buffer.as_mut_ptr().cast() };
    check_size(unsafe { libc::getxattr(path.as_ptr(), name.as_ptr(), pointer, buffer.len()) })
}

pub fn list_xattr_raw(fd: RawFd, buffer: &mut [u8]) -> io::Result<usize> {
    let path = proc_path(fd);
    let pointer = if buffer.is_empty() { std::ptr::null_mut() } else { buffer.as_mut_ptr().cast() };
    check_size(unsafe { libc::listxattr(path.as_ptr(), pointer, buffer.len()) })
}

pub fn set_xattr(fd: RawFd, name: &CStr, value: &[u8], flags: libc::c_int) -> io::Result<()> {
    let path = proc_path(fd);
    check(unsafe { libc::setxattr(path.as_ptr(), name.as_ptr(), value.as_ptr().cast(), value.len(), flags) })?;
    Ok(())
}

pub fn remove_xattr(fd: RawFd, name: &CStr) -> io::Result<()> {
    let path = proc_path(fd);
    check(unsafe { libc::removexattr(path.as_ptr(), name.as_ptr()) })?;
    Ok(())
}

pub fn chmod(fd: RawFd, mode: libc::mode_t) -> io::Result<()> {
    let path = proc_path(fd);
    check(unsafe { libc::chmod(path.as_ptr(), mode) })?;
    Ok(())
}

pub fn set_times(fd: RawFd, atime: libc::timespec, mtime: libc::timespec) -> io::Result<()> {
    let path = proc_path(fd);
    let times = [atime, mtime];
    check(unsafe { libc::utimensat(libc::AT_FDCWD, path.as_ptr(), times.as_ptr(), 0) })?;
    Ok(())
}

pub fn truncate(fd: RawFd, size: u64) -> io::Result<()> {
    check(unsafe { libc::ftruncate(fd, size as libc::off_t) })?;
    Ok(())
}

pub fn mkdir_at(dir: RawFd, name: &CStr, mode: libc::mode_t) -> io::Result<()> {
    check(unsafe { libc::mkdirat(dir, name.as_ptr(), mode) })?;
    Ok(())
}

pub fn unlink_at(dir: RawFd, name: &CStr, flags: libc::c_int) -> io::Result<()> {
    check(unsafe { libc::unlinkat(dir, name.as_ptr(), flags) })?;
    Ok(())
}

pub fn rename_at(dir: RawFd, name: &CStr, new_dir: RawFd, new_name: &CStr, flags: libc::c_uint) -> io::Result<()> {
    check(unsafe { libc::renameat2(dir, name.as_ptr(), new_dir, new_name.as_ptr(), flags) })?;
    Ok(())
}

pub fn symlink_at(target: &CStr, dir: RawFd, name: &CStr) -> io::Result<()> {
    check(unsafe { libc::symlinkat(target.as_ptr(), dir, name.as_ptr()) })?;
    Ok(())
}

pub fn link_at(fd: RawFd, new_dir: RawFd, new_name: &CStr) -> io::Result<()> {
    let path = proc_path(fd);
    check(unsafe { libc::linkat(libc::AT_FDCWD, path.as_ptr(), new_dir, new_name.as_ptr(), libc::AT_SYMLINK_FOLLOW) })?;
    Ok(())
}

pub fn read_link(fd: RawFd) -> io::Result<Vec<u8>> {
    let mut buffer = vec![0u8; libc::PATH_MAX as usize];
    let length = check_size(unsafe { libc::readlinkat(fd, c"".as_ptr(), buffer.as_mut_ptr().cast(), buffer.len()) })?;
    buffer.truncate(length);
    Ok(buffer)
}

/// Where a descriptor's file is now, as the kernel names it.
pub fn path_of(fd: RawFd) -> io::Result<Vec<u8>> {
    let mut buffer = vec![0u8; libc::PATH_MAX as usize + 32];
    let path = proc_path(fd);
    let length = check_size(unsafe { libc::readlink(path.as_ptr(), buffer.as_mut_ptr().cast(), buffer.len()) })?;
    buffer.truncate(length);
    Ok(buffer)
}

pub fn pread(fd: RawFd, buffer: &mut [u8], offset: u64) -> io::Result<usize> {
    let mut done = 0;
    while done < buffer.len() {
        let result = unsafe { libc::pread(fd, buffer[done..].as_mut_ptr().cast(), buffer.len() - done, (offset + done as u64) as libc::off_t) };
        if result < 0 {
            let error = io::Error::last_os_error();
            if error.raw_os_error() == Some(libc::EINTR) {
                continue;
            }
            return Err(error);
        }
        if result == 0 {
            break;
        }
        done += result as usize;
    }
    Ok(done)
}

pub fn pwrite(fd: RawFd, data: &[u8], offset: u64) -> io::Result<usize> {
    let mut done = 0;
    while done < data.len() {
        let result = unsafe { libc::pwrite(fd, data[done..].as_ptr().cast(), data.len() - done, (offset + done as u64) as libc::off_t) };
        if result < 0 {
            let error = io::Error::last_os_error();
            if error.raw_os_error() == Some(libc::EINTR) {
                continue;
            }
            return Err(error);
        }
        done += result as usize;
    }
    Ok(done)
}

pub fn fsync(fd: RawFd, data_only: bool) -> io::Result<()> {
    check(unsafe { if data_only { libc::fdatasync(fd) } else { libc::fsync(fd) } })?;
    Ok(())
}

pub fn flock(fd: RawFd, operation: libc::c_int) -> io::Result<()> {
    loop {
        if unsafe { libc::flock(fd, operation) } == 0 {
            return Ok(());
        }
        let error = io::Error::last_os_error();
        if error.raw_os_error() != Some(libc::EINTR) {
            return Err(error);
        }
    }
}

pub fn fallocate(fd: RawFd, mode: i32, offset: u64, length: u64) -> io::Result<()> {
    check(unsafe { libc::fallocate(fd, mode, offset as libc::off_t, length as libc::off_t) })?;
    Ok(())
}

pub fn lseek(fd: RawFd, offset: i64, whence: i32) -> io::Result<i64> {
    let result = unsafe { libc::lseek(fd, offset as libc::off_t, whence) };
    if result < 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(result as i64)
    }
}

pub fn statvfs(fd: RawFd) -> io::Result<libc::statvfs> {
    let mut st: libc::statvfs = unsafe { std::mem::zeroed() };
    check(unsafe { libc::fstatvfs(fd, &mut st) })?;
    Ok(st)
}

/// The entries of the folder `fd` holds an `O_PATH` descriptor of: name, kind (a `DT_` value) and inode number.
pub fn read_dir(fd: RawFd) -> io::Result<Vec<(Vec<u8>, u8, u64)>> {
    let dir = reopen(fd, libc::O_RDONLY | libc::O_DIRECTORY)?;
    let stream = unsafe { libc::fdopendir(dir.as_raw_fd()) };
    if stream.is_null() {
        return Err(io::Error::last_os_error());
    }
    // The stream owns the descriptor from here on.
    std::mem::forget(dir);

    let mut entries = Vec::new();
    loop {
        unsafe { *libc::__errno_location() = 0 };
        let entry = unsafe { libc::readdir64(stream) };
        if entry.is_null() {
            let errno = unsafe { *libc::__errno_location() };
            unsafe { libc::closedir(stream) };
            if errno != 0 {
                return Err(io::Error::from_raw_os_error(errno));
            }
            return Ok(entries);
        }

        let entry = unsafe { &*entry };
        let name = unsafe { CStr::from_ptr(entry.d_name.as_ptr()) }.to_bytes();
        if name == b"." || name == b".." {
            continue;
        }
        entries.push((name.to_vec(), entry.d_type, entry.d_ino));
    }
}

/// Lets the process hold as many descriptors as it is allowed to: one is held for every item the kernel knows.
/// Raises the number of descriptors this process may hold to the most it is allowed, and says what that is now.
pub fn raise_descriptor_limit() -> u64 {
    let mut limit: libc::rlimit = unsafe { std::mem::zeroed() };
    if unsafe { libc::getrlimit(libc::RLIMIT_NOFILE, &mut limit) } != 0 {
        return 1024;
    }
    if limit.rlim_cur < limit.rlim_max {
        let raised = libc::rlimit { rlim_cur: limit.rlim_max, rlim_max: limit.rlim_max };
        if unsafe { libc::setrlimit(libc::RLIMIT_NOFILE, &raised) } == 0 {
            return raised.rlim_cur;
        }
    }
    limit.rlim_cur
}
