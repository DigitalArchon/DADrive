// SPDX-License-Identifier: GPL-3.0-or-later

//! One worker per streaming open (the service limits the number of these across mounts).
//! Keep network waits off the FUSE threads and only hold one range in flight per handle.

use std::sync::mpsc::{self, SyncSender};
use std::sync::Arc;
use std::time::{Duration, Instant};

use fuser::{Errno, ReplyData};

use crate::link::{Answer, Link};

pub const MAX_READ: u32 = 1024 * 1024;

pub struct Video {
    pub size: u64,
    link: Arc<Link>,
    id: u64,
    pending: SyncSender<(u64, u32, ReplyData, Instant)>,
}

impl Video {
    pub fn new(link: Arc<Link>, id: u64, size: u64) -> Result<Self, Errno> {
        let (pending, reads) = mpsc::sync_channel(16);
        let video = Self { size, link: link.clone(), id, pending };
        std::thread::Builder::new().name("video".into()).spawn(move || {
            for (offset, count, reply, deadline) in reads {
                if Instant::now() >= deadline {
                    reply.error(Errno::ETIMEDOUT);
                    continue;
                }
                let Some((request, answers)) = link.range(id, offset, count) else {
                    reply.error(Errno::EAGAIN);
                    continue;
                };
                match answers.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
                    Ok(Answer::Data(bytes)) if bytes.len() == count as usize => reply.data(&bytes),
                    Ok(Answer::Failed(code)) => {
                        reply.error(Errno::from_i32(code));
                        break;
                    }
                    _ => {
                        link.give_up(request);
                        reply.error(Errno::EIO);
                        break;
                    }
                }
            }
        }).map_err(|_| Errno::EAGAIN)?;
        Ok(video)
    }

    pub fn read(&self, offset: u64, size: u32, reply: ReplyData) {
        let count = self.size.saturating_sub(offset).min(u64::from(size.min(MAX_READ))) as u32;
        if count == 0 {
            reply.data(&[]);
        } else if let Err(error) = self.pending.try_send((offset, count, reply, Instant::now() + Duration::from_secs(60))) {
            match error {
                mpsc::TrySendError::Full((_, _, reply, _)) => reply.error(Errno::EAGAIN),
                mpsc::TrySendError::Disconnected((_, _, reply, _)) => reply.error(Errno::EIO),
            }
        }
    }

    pub fn seek(&self, offset: i64, whence: i32) -> Result<i64, Errno> {
        if offset < 0 || offset as u64 >= self.size {
            return Err(Errno::ENXIO);
        }
        match whence {
            libc::SEEK_DATA => Ok(offset),
            libc::SEEK_HOLE => Ok(self.size as i64),
            _ => Err(Errno::EINVAL),
        }
    }
}

impl Drop for Video {
    fn drop(&mut self) {
        self.link.give_up(self.id);
    }
}
