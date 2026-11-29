// SPDX-License-Identifier: GPL-3.0-or-later
//
// Feasibility probe: can an unprivileged process watch a directory tree and get,
// for every change (including deletes and moves), the identity of the file and
// of its parent directory?
//
// The sync engine needs exactly that: a file ID and a parent ID on each event.
// inotify only gives names. fanotify, in its "report file IDs" mode, gives kernel
// file handles, which on ext4 hold inode + generation and on btrfs hold
// object ID + subvolume ID + generation.
//
// Usage: fanprobe <dir> [<dir>...]
//   Marks each directory given (not recursively), prints one line per event until
//   stdin is closed, then exits. Also prints the handle that name_to_handle_at()
//   returns for each marked directory, to confirm that an enumeration pass and
//   the watcher see the same IDs.

#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/fanotify.h>
#include <sys/stat.h>
#include <unistd.h>

#ifndef FAN_REPORT_TARGET_FID
#define FAN_REPORT_TARGET_FID 0x00001000
#endif
#ifndef FAN_RENAME
#define FAN_RENAME 0x10000000
#endif
#ifndef FAN_EVENT_INFO_TYPE_OLD_DFID_NAME
#define FAN_EVENT_INFO_TYPE_OLD_DFID_NAME 10
#endif
#ifndef FAN_EVENT_INFO_TYPE_NEW_DFID_NAME
#define FAN_EVENT_INFO_TYPE_NEW_DFID_NAME 12
#endif

static void print_handle(const struct file_handle *fh)
{
    printf("type=%d bytes=", fh->handle_type);
    for (unsigned i = 0; i < fh->handle_bytes; i++)
        printf("%02x", fh->f_handle[i]);
}

static void print_mask(uint64_t m)
{
    static const struct { uint64_t bit; const char *name; } names[] = {
        {FAN_CREATE, "CREATE"}, {FAN_DELETE, "DELETE"},
        {FAN_MOVED_FROM, "MOVED_FROM"}, {FAN_MOVED_TO, "MOVED_TO"},
        {FAN_RENAME, "RENAME"}, {FAN_MODIFY, "MODIFY"},
        {FAN_CLOSE_WRITE, "CLOSE_WRITE"}, {FAN_ATTRIB, "ATTRIB"},
        {FAN_DELETE_SELF, "DELETE_SELF"}, {FAN_MOVE_SELF, "MOVE_SELF"},
        {FAN_ONDIR, "ONDIR"}, {FAN_Q_OVERFLOW, "OVERFLOW"},
    };
    int first = 1;
    for (size_t i = 0; i < sizeof names / sizeof names[0]; i++) {
        if (m & names[i].bit) {
            printf("%s%s", first ? "" : "|", names[i].name);
            first = 0;
        }
    }
}

static void print_path_handle(const char *path)
{
    union { struct file_handle fh; char buf[sizeof(struct file_handle) + MAX_HANDLE_SZ]; } u;
    int mount_id;
    struct stat st;

    u.fh.handle_bytes = MAX_HANDLE_SZ;
    if (name_to_handle_at(AT_FDCWD, path, &u.fh, &mount_id, 0) != 0) {
        printf("HANDLE %s error=%s\n", path, strerror(errno));
        return;
    }
    if (lstat(path, &st) != 0)
        memset(&st, 0, sizeof st);
    printf("HANDLE %s ino=%llu dev=%llx ", path,
           (unsigned long long)st.st_ino, (unsigned long long)st.st_dev);
    print_handle(&u.fh);
    printf("\n");
}

int main(int argc, char **argv)
{
    if (argc < 2) {
        fprintf(stderr, "usage: %s <dir> [<dir>...]\n", argv[0]);
        return 2;
    }

    setvbuf(stdout, NULL, _IOLBF, 0);

    unsigned init_flags = FAN_CLASS_NOTIF | FAN_CLOEXEC | FAN_NONBLOCK |
                          FAN_REPORT_FID | FAN_REPORT_DIR_FID | FAN_REPORT_NAME |
                          FAN_REPORT_TARGET_FID;
    int fan = fanotify_init(init_flags, O_RDONLY | O_CLOEXEC);
    if (fan < 0) {
        printf("INIT error=%s (uid=%d)\n", strerror(errno), (int)getuid());
        return 1;
    }
    printf("INIT ok uid=%d\n", (int)getuid());

    uint64_t mask = FAN_CREATE | FAN_DELETE | FAN_MOVED_FROM | FAN_MOVED_TO |
                    FAN_RENAME | FAN_MODIFY | FAN_CLOSE_WRITE | FAN_ATTRIB |
                    FAN_DELETE_SELF | FAN_MOVE_SELF | FAN_ONDIR | FAN_EVENT_ON_CHILD;

    for (int i = 1; i < argc; i++) {
        if (fanotify_mark(fan, FAN_MARK_ADD | FAN_MARK_ONLYDIR, mask, AT_FDCWD, argv[i]) != 0) {
            printf("MARK %s error=%s\n", argv[i], strerror(errno));
            return 1;
        }
        printf("MARK %s ok\n", argv[i]);
        print_path_handle(argv[i]);
    }
    printf("READY\n");

    char buf[65536];
    struct pollfd fds[2] = {{.fd = fan, .events = POLLIN}, {.fd = 0, .events = POLLIN}};

    for (;;) {
        if (poll(fds, 2, -1) < 0) {
            if (errno == EINTR)
                continue;
            break;
        }
        if (fds[0].revents & POLLIN) {
            ssize_t len = read(fan, buf, sizeof buf);
            if (len <= 0)
                continue;
            struct fanotify_event_metadata *md = (struct fanotify_event_metadata *)buf;
            while (FAN_EVENT_OK(md, len)) {
                printf("EVENT ");
                print_mask(md->mask);
                char *p = (char *)md + md->metadata_len;
                char *end = (char *)md + md->event_len;
                while (p + sizeof(struct fanotify_event_info_header) <= end) {
                    struct fanotify_event_info_header *h = (struct fanotify_event_info_header *)p;
                    if (h->len == 0)
                        break;
                    struct fanotify_event_info_fid *fid = (struct fanotify_event_info_fid *)p;
                    struct file_handle *fh = (struct file_handle *)fid->handle;
                    switch (h->info_type) {
                    case FAN_EVENT_INFO_TYPE_FID:
                        printf(" | self ");
                        print_handle(fh);
                        break;
                    case FAN_EVENT_INFO_TYPE_DFID:
                        printf(" | dir ");
                        print_handle(fh);
                        break;
                    case FAN_EVENT_INFO_TYPE_DFID_NAME:
                    case FAN_EVENT_INFO_TYPE_OLD_DFID_NAME:
                    case FAN_EVENT_INFO_TYPE_NEW_DFID_NAME: {
                        const char *label =
                            h->info_type == FAN_EVENT_INFO_TYPE_OLD_DFID_NAME ? "old-parent" :
                            h->info_type == FAN_EVENT_INFO_TYPE_NEW_DFID_NAME ? "new-parent" : "parent";
                        const char *name = (const char *)fh->f_handle + fh->handle_bytes;
                        printf(" | %s ", label);
                        print_handle(fh);
                        printf(" name=%s", name);
                        break;
                    }
                    default:
                        printf(" | info%d", h->info_type);
                    }
                    p += h->len;
                }
                printf("\n");
                md = FAN_EVENT_NEXT(md, len);
            }
        }
        if (fds[1].revents & (POLLIN | POLLHUP)) {
            char c;
            if (read(0, &c, 1) <= 0)
                break;
        }
    }
    return 0;
}
