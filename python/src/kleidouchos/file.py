"""The ``file`` provider: one file per secret under a directory.

Config: ``dir``, and in code an optional ``fileFor(name)`` that maps a name to its file.
Every call reads afresh, so a mounted Kubernetes Secret's updates are seen.
"""

import asyncio
import builtins
import errno
import os
import stat
import sys
from collections.abc import Callable, Iterator
from contextlib import ExitStack, contextmanager, suppress

from kleidouchos import Config, KleidouchosError, Secret, register


class _File:
    def __init__(self, dir: str, file_for: Callable[[str], str] | None) -> None:
        self._dir = dir
        self._file_for = file_for

    async def get(self, name: str, *, fresh: bool) -> Secret:
        return Secret(await asyncio.to_thread(self._read, self._file(name)))

    async def set(self, name: str, value: bytes) -> None:
        await asyncio.to_thread(self._write, self._file(name), value)

    async def delete(self, name: str) -> None:
        await asyncio.to_thread(self._delete, self._file(name))

    async def list(self, prefix: str) -> builtins.list[str]:
        if self._file_for:
            raise KleidouchosError(
                "unsupported", "file: a path from fileFor cannot be turned into a name"
            )
        return await asyncio.to_thread(self._list)

    def _file(self, name: str) -> str:
        return self._file_for(name) if self._file_for else name

    def _root(self) -> str:
        root = _realpath(self._dir)
        if root is None or not os.path.isdir(root):
            raise KleidouchosError("unavailable", "dir is not a directory")
        return root

    def _place(self, file: str) -> tuple[str, str]:
        """dir's real path, and ``file``'s path in it; a path that leads outside dir is ``not_found``."""
        root = self._root()
        # By name first, so a name with .. that stays inside dir is read, even through a missing directory.
        # No file name holds a NUL byte, and the OS would refuse one with a ValueError.
        path = os.path.normpath(os.path.join(root, file))
        if "\0" in path or not _inside(path, root):
            raise _not_found()
        # Then by real path: a symlink that leads outside dir is refused, one that stays inside it is read.
        real = _realpath(path)
        if real is None or not _inside(real, root):
            raise _not_found()
        return root, path

    def _read(self, file: str) -> bytes:
        root, path = self._place(file)
        with _failures("read"), open(path, "rb") as f:
            # The check and the open are two steps, so on Linux the opened file is checked too: a link swapped between them cannot lead the read outside dir.
            _check(f.fileno(), root)
            return f.read()

    def _write(self, file: str, value: bytes) -> None:
        root, path = self._place(file)
        *parts, leaf = os.path.relpath(path, root).split(os.sep)
        with _failures("written"), _folder(root, parts, make=True) as folder:
            temp = os.path.join(folder, f"..kleidouchos-{os.urandom(8).hex()}")
            fd = os.open(temp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            try:
                with os.fdopen(fd, "wb") as f:
                    _check(f.fileno(), root)
                    f.write(value)
                    f.flush()
                    os.fsync(f.fileno())
                # A rename replaces a link in place of the file, and follows none.
                os.replace(temp, os.path.join(folder, leaf))
            except BaseException:
                with suppress(OSError):
                    os.unlink(temp)
                raise

    def _delete(self, file: str) -> None:
        root, path = self._place(file)
        *parts, leaf = os.path.relpath(path, root).split(os.sep)
        # A file or folder that is not there holds no secret to delete.
        with (
            _failures("deleted"),
            suppress(FileNotFoundError, NotADirectoryError),
            _folder(root, parts, make=False) as folder,
        ):
            target = os.path.join(folder, leaf)
            try:
                os.unlink(target)
            except OSError:
                # Nor does a folder, which unlink leaves: Linux answers EISDIR, macOS EPERM.
                if not stat.S_ISDIR(os.lstat(target).st_mode):
                    raise

    def _list(self) -> builtins.list[str]:
        root = self._root()

        def fail(err: OSError) -> None:
            # A folder removed or replaced meanwhile holds nothing to list; any other error fails the list.
            if not isinstance(err, (FileNotFoundError, NotADirectoryError)):
                raise err

        names = []
        with _failures("listed"):
            # Links to folders are not followed; .. entries are Kubernetes' own, or a set's unfinished file.
            for folder, folders, files in os.walk(root, onerror=fail):
                folders[:] = [f for f in folders if not f.startswith("..")]
                for file in files:
                    path = os.path.join(folder, file)
                    real = _realpath(path)
                    if (
                        not file.startswith("..")
                        and real is not None
                        and _inside(real, root)
                        and os.path.isfile(real)
                    ):
                        names.append(os.path.relpath(path, root).replace(os.sep, "/"))
        return names


@contextmanager
def _folder(root: str, parts: builtins.list[str], *, make: bool) -> Iterator[str]:
    """A path naming the folder ``parts`` leads to in root, each missing part made 0700 when ``make``.

    On Linux it is /proc/self/fd/<fd>, the opened folder itself, not a path resolved again: each part is
    opened through the one before it and checked once open, so a folder swapped for a link meanwhile
    cannot lead a write or a delete outside dir.
    """
    with ExitStack() as opened:
        folder = _opened(opened, root, root)
        for part in parts:
            path = os.path.join(folder, part)
            if make:
                with suppress(FileExistsError):
                    os.mkdir(path, 0o700)
            folder = _opened(opened, path, root)
        yield folder


def _opened(opened: ExitStack, path: str, root: str) -> str:
    if sys.platform != "linux":
        # shortcut: elsewhere a folder is named by its path, so a link swapped in after _place's check is followed; upgrade if dir may be written by an attacker there.
        return path
    fd = os.open(path, os.O_PATH | os.O_DIRECTORY)
    opened.callback(os.close, fd)
    _check(fd, root)
    return f"/proc/self/fd/{fd}"


def _check(fd: int, root: str) -> None:
    """On Linux, refuses an opened file or folder whose real place is not in dir."""
    # shortcut: elsewhere a link swapped between a check and an open is followed; upgrade if dir may be written by an attacker there.
    if sys.platform == "linux":
        real = os.readlink(f"/proc/self/fd/{fd}")
        if os.path.commonpath([real, root]) != root:
            raise _not_found()


@contextmanager
def _failures(done: str) -> Iterator[None]:
    """Turns the system's errors into kleidouchos's kinds."""
    try:
        yield
    except (FileNotFoundError, NotADirectoryError, IsADirectoryError):
        raise _not_found() from None
    except OSError as err:
        if isinstance(err, PermissionError) or err.errno == errno.EROFS:
            raise KleidouchosError("denied", f"the file may not be {done}") from err
        raise KleidouchosError("unavailable", f"the file could not be {done}") from err


def _not_found() -> KleidouchosError:
    return KleidouchosError("not_found", "no secret has that name")


def _realpath(path: str) -> str | None:
    """``os.path.realpath``, or None where it fails: Python 3.12's raises if a link along the path changes meanwhile."""
    try:
        return os.path.realpath(path)
    except OSError:
        return None


def _inside(path: str, root: str) -> bool:
    return path != root and os.path.commonpath([path, root]) == root


def _open(config: Config) -> _File:
    dir, file_for = config.get("dir"), config.get("fileFor")
    if not isinstance(dir, str) or dir == "":
        raise KleidouchosError("invalid_config", "file needs dir")
    if file_for is not None and not callable(file_for):
        raise KleidouchosError("invalid_config", "fileFor must be callable")
    return _File(dir, file_for)


register("file", _open)
