// SPDX-License-Identifier: GPL-3.0-or-later

//! A streaming open starts one worker on demand. A paused player need not keep a thread.
//! Keep network waits off the FUSE threads and only hold one range in flight per handle.

use std::sync::mpsc::{self, SyncSender};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use fuser::{Errno, ReplyData};

use crate::link::{Answer, Link};

pub const MAX_READ: u32 = 1024 * 1024;

type Read = (u64, u32, ReplyData, Instant);
type Pending = Arc<Mutex<Option<SyncSender<Read>>>>;

pub struct Video {
    pub size: u64,
    link: Arc<Link>,
    id: u64,
    pending: Pending,
}

impl Video {
    pub fn new(link: Arc<Link>, id: u64, size: u64) -> Self {
        Self { size, link, id, pending: Arc::new(Mutex::new(None)) }
    }

    fn worker(&self) -> Result<SyncSender<Read>, Errno> {
        let (pending, reads) = mpsc::sync_channel::<Read>(16);
        let owner = Arc::downgrade(&self.pending);
        let link = self.link.clone();
        let id = self.id;
        std::thread::Builder::new().name("video".into()).spawn(move || {
            loop {
                let (offset, count, reply, deadline) = match reads.recv_timeout(Duration::from_secs(5)) {
                    Ok(read) => read,
                    Err(mpsc::RecvTimeoutError::Disconnected) => return,
                    Err(mpsc::RecvTimeoutError::Timeout) => {
                        // Hand off under the same lock as try_send. An arriving read either
                        // belongs to this worker or will start a new one, never neither.
                        let Some(owner) = owner.upgrade() else { return };
                        let mut sender = owner.lock().unwrap_or_else(|e| e.into_inner());
                        match reads.try_recv() {
                            Ok(read) => read,
                            Err(_) => {
                                *sender = None;
                                return;
                            }
                        }
                    }
                };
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
        Ok(pending)
    }

    pub fn read(&self, offset: u64, size: u32, reply: ReplyData) {
        let count = self.size.saturating_sub(offset).min(u64::from(size.min(MAX_READ))) as u32;
        if count == 0 {
            reply.data(&[]);
            return;
        }
        let mut pending = self.pending.lock().unwrap_or_else(|e| e.into_inner());
        let sender = match pending.as_ref() {
            Some(sender) => sender,
            None => match self.worker() {
                Ok(sender) => pending.insert(sender),
                Err(error) => return reply.error(error),
            },
        };
        if let Err(error) = sender.try_send((offset, count, reply, Instant::now() + Duration::from_secs(60))) {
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
