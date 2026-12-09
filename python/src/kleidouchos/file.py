"""The ``file`` provider: one file per secret under a directory.

Config: ``dir``, and in code an optional ``fileFor(name)`` that maps a name to its file.
Every call reads afresh, so a mounted Kubernetes Secret's updates are seen.
"""

import asyncio
import os
import sys
from collections.abc import Callable

from kleidouchos import Config, KleidouchosError, Secret, register


class _File:
    def __init__(self, dir: str, file_for: Callable[[str], str] | None) -> None:
        self._dir = dir
        self._file_for = file_for

    async def get(self, name: str, *, fresh: bool) -> Secret:
        file = self._file_for(name) if self._file_for else name
        return Secret(await asyncio.to_thread(self._read, file))

    def _read(self, file: str) -> bytes:
        root = _realpath(self._dir)
        if root is None or not os.path.isdir(root):
            raise KleidouchosError("unavailable", "dir is not a directory")
        not_found = KleidouchosError("not_found", "no secret has that name")
        # By name first, so a name with .. that stays inside dir is read, even through a missing directory.
        # No file name holds a NUL byte, and the OS would refuse one with a ValueError.
        path = os.path.normpath(os.path.join(root, file))
        if "\0" in path or not _inside(path, root):
            raise not_found
        # Then by real path: a symlink that leads outside dir is refused, one that stays inside it is read.
        real = _realpath(path)
        if real is None or not _inside(real, root):
            raise not_found
        try:
            with open(path, "rb") as f:
                # The check and the open are two steps, so on Linux the opened file is checked too: a link swapped between them cannot lead the read outside dir.
                # shortcut: elsewhere a link swapped between them is followed; upgrade if dir may be written by an attacker there.
                if sys.platform == "linux" and not _inside(
                    os.readlink(f"/proc/self/fd/{f.fileno()}"), root
                ):
                    raise not_found
                return f.read()
        except (FileNotFoundError, NotADirectoryError, IsADirectoryError):
            raise not_found from None
        except PermissionError as err:
            raise KleidouchosError("denied", "the file may not be read") from err
        except OSError as err:
            raise KleidouchosError("unavailable", "the file could not be read") from err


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
