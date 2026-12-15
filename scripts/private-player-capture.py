"""Private player capture on Linux. Only paths are arguments; bytes stay on stdin."""
import os
import stat
import sys

LIMIT = 4 * 1024 * 1024


def capture(directory, name):
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
    parent = os.open("/", flags)
    fd = None
    committed = False
    try:
        for part in directory.split("/")[1:]:
            # Each component is opened relative to a pinned directory inode.
            if not part or part in (".", ".."):
                raise ValueError()
            ancestor = os.fstat(parent)
            # Reject another account's replaceable tree. Sticky system temp protects
            # each owned child entry, and descriptor-relative opens pin every lookup.
            if ancestor.st_uid not in (0, os.geteuid()):
                raise PermissionError()
            if ancestor.st_mode & 0o022 and not (ancestor.st_mode & stat.S_ISVTX):
                raise PermissionError()
            child = os.open(part, flags, dir_fd=parent)
            os.close(parent)
            parent = child
        security = os.fstat(parent)
        if security.st_uid != os.geteuid() or security.st_mode & 0o077:
            raise PermissionError()
        fd = os.open(name, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600, dir_fd=parent)
        created = os.fstat(fd)
        if not stat.S_ISREG(created.st_mode) or created.st_uid != os.geteuid() or created.st_mode & 0o077 or created.st_nlink != 1:
            raise PermissionError()
        print("READY", flush=True)
        header = sys.stdin.buffer.read(4)
        if len(header) != 4:
            raise ValueError()
        size = int.from_bytes(header, "big")
        if not 0 < size <= LIMIT:
            raise ValueError()
        data = sys.stdin.buffer.read(size)
        if len(data) != size or sys.stdin.buffer.read(1):
            raise ValueError()
        with os.fdopen(fd, "wb", closefd=False) as output:
            output.write(data)
            output.flush()
            os.fsync(fd)
        committed = True
    finally:
        if fd is not None:
            try:
                if not committed:
                    current = os.stat(name, dir_fd=parent, follow_symlinks=False)
                    if os.path.samestat(os.fstat(fd), current):
                        os.unlink(name, dir_fd=parent)
            finally:
                os.close(fd)
        os.close(parent)


if __name__ == "__main__":
    try:
        capture(*sys.argv[1:])
    except (OSError, ValueError):
        sys.exit(1)
