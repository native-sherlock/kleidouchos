"""What the conformance cases cannot check through the memory and file providers."""

import asyncio
import errno
import os
import sys
import threading
from pathlib import Path
from types import MappingProxyType

import pytest

import kleidouchos
import kleidouchos.file
import kleidouchos.memory
from kleidouchos import Config, ErrorKind, KleidouchosError, Secret


class _Hangs:
    async def get(self, name: str, *, fresh: bool) -> Secret:
        return await asyncio.Future[Secret]()


kleidouchos.register("hangs", lambda config: _Hangs())


class _Clock(asyncio.SelectorEventLoop):
    """A loop whose clock the test moves forward, so 10 seconds pass at once."""

    skipped = 0.0

    def time(self) -> float:
        return super().time() + self.skipped


def test_the_callers_timeout_stops_a_read() -> None:
    async def main() -> None:
        with pytest.raises(TimeoutError):
            await kleidouchos.open({"provider": "hangs"}).get("x", timeout=0.01)

    asyncio.run(main())


def test_cancelling_the_task_stops_a_read() -> None:
    async def main() -> None:
        task = asyncio.create_task(kleidouchos.open({"provider": "hangs"}).get("x"))
        await asyncio.sleep(0)  # the read starts and waits on the store
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task

    asyncio.run(main())


def test_a_read_gives_up_after_10_seconds_by_default() -> None:
    async def main() -> None:
        loop = asyncio.get_running_loop()
        assert isinstance(loop, _Clock)
        task = asyncio.create_task(kleidouchos.open({"provider": "hangs"}).get("x"))
        await asyncio.sleep(0)
        for skipped in (9.9, 10.1):
            loop.skipped = skipped
            for _ in range(10):  # ample turns for the timer to fire and the task to end
                await asyncio.sleep(0)
            assert task.done() == (skipped > 10)
        with pytest.raises(TimeoutError):
            task.result()

    asyncio.run(main(), loop_factory=_Clock)


def test_registering_a_built_in_again_replaces_it(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    # Puts the built-in back after the test.
    monkeypatch.setitem(kleidouchos._providers, "file", kleidouchos._providers["file"])
    kleidouchos.register("file", lambda config: _Hangs())
    with pytest.raises(TimeoutError):
        asyncio.run(kleidouchos.open({"provider": "file"}).get("x", timeout=0.01))


def test_a_secrets_repr_shows_no_value() -> None:
    secret = Secret(b"SENTINEL-value")
    assert "SENTINEL" not in f"{secret} {secret!r}"


def kind_of(config: Config, name: str) -> ErrorKind:
    async def main() -> ErrorKind:
        with pytest.raises(KleidouchosError) as raised:
            await kleidouchos.open(config).get(name)
        return raised.value.kind

    return asyncio.run(main())


def test_file_refuses_a_name_with_a_nul_byte_as_not_found(tmp_path: Path) -> None:
    assert kind_of({"provider": "file", "dir": str(tmp_path)}, "a\0b") == "not_found"


def test_file_whose_dir_is_missing_is_unavailable(tmp_path: Path) -> None:
    config = {"provider": "file", "dir": str(tmp_path / "missing")}
    assert kind_of(config, "x") == "unavailable"


@pytest.mark.skipif(
    sys.platform != "linux", reason="the opened file is checked on Linux"
)
def test_file_never_reads_outside_dir_through_a_directory_swapped_for_a_link(
    tmp_path: Path,
) -> None:
    # A directory swapped for a link between the check and the read must not lead the read outside dir.
    dir = tmp_path / "dir"
    (dir / "sub").mkdir(parents=True)
    (tmp_path / "outside").mkdir()
    (dir / "sub" / "x").write_text("in")
    (tmp_path / "outside" / "x").write_text("out")
    (dir / "link").symlink_to("../outside")
    stop = threading.Event()

    def flip() -> None:
        # sub is a directory inside dir, then a link to a directory outside it, and so on.
        swap = [("sub", "held"), ("link", "sub"), ("sub", "link"), ("held", "sub")]
        while not stop.is_set():
            for old, new in swap:
                (dir / old).rename(dir / new)

    async def outside() -> int:
        store = kleidouchos.open({"provider": "file", "dir": str(dir)})
        count = 0
        for _ in range(2000):
            try:
                count += (await store.get("sub/x")).bytes() == b"out"
            except KleidouchosError as err:
                assert err.kind == "not_found"
        return count

    flipper = threading.Thread(target=flip)
    flipper.start()
    try:
        assert asyncio.run(outside()) == 0
    finally:
        stop.set()
        flipper.join()


def test_memory_over_a_mapping_that_cannot_be_changed_cannot_set_or_delete() -> None:
    async def main() -> None:
        values = MappingProxyType({"a": b"SENTINEL-value"})
        store = kleidouchos.open({"provider": "memory", "values": values})
        for change in (store.set("a", b"SENTINEL-value two"), store.delete("a")):
            with pytest.raises(KleidouchosError) as raised:
                await change
            assert raised.value.kind == "unsupported"
        assert (await store.get("a")).bytes() == b"SENTINEL-value"
        assert await store.list() == ["a"]

    asyncio.run(main())


def test_a_value_that_is_not_valid_text_is_invalid_value_and_not_in_the_error() -> None:
    async def main() -> None:
        store = kleidouchos.open({"provider": "memory"})
        for value in ("\ud800SENTINEL-value", {"password": "\ud800SENTINEL-value"}):
            with pytest.raises(KleidouchosError) as raised:
                await store.set("a", value)
            assert raised.value.kind == "invalid_value"
            assert raised.value.__context__ is None and raised.value.__cause__ is None

    asyncio.run(main())


def test_cached_over_a_store_without_set_delete_and_list_answers_unsupported() -> None:
    async def main() -> None:
        # A Store written before set, delete and list existed.
        store = kleidouchos.cached(_Hangs(), 60)  # type: ignore[arg-type]
        for change in (store.set("a", b"x"), store.delete("a"), store.list()):
            with pytest.raises(KleidouchosError) as raised:
                await change
            assert raised.value.kind == "unsupported"

    asyncio.run(main())


class _HoldsFirstRead:
    """Its first read waits for the config's ``release`` and gives what that is set to; the rest read ``values``."""

    def __init__(self, config: Config) -> None:
        self._release: asyncio.Future[bytes] = config["release"]
        self._values: dict[str, bytes] = config["values"]
        self._reads = 0

    async def get(self, name: str, *, fresh: bool) -> Secret:
        self._reads += 1
        if self._reads == 1:
            return Secret(await self._release)
        return Secret(self._values[name])

    async def set(self, name: str, value: bytes) -> None:
        self._values[name] = value


kleidouchos.register("holds-first-read", _HoldsFirstRead)


@pytest.mark.parametrize("fresh", [False, True])
def test_cached_keeps_nothing_from_a_read_that_a_set_overtook(fresh: bool) -> None:
    async def main() -> None:
        release = asyncio.get_running_loop().create_future()
        config = {"release": release, "values": {"a": b"one"}}
        store = kleidouchos.cached(
            kleidouchos.open({"provider": "holds-first-read"} | config), 60
        )
        read = asyncio.ensure_future(store.get("a", fresh=fresh))
        await asyncio.sleep(0)  # the read starts and waits on the store
        await store.set("a", "two")
        release.set_result(b"one")
        assert (await read).bytes() == b"one"  # its caller still gets its own answer
        assert (await store.get("a")).bytes() == b"two"

    asyncio.run(main())


def test_file_set_whose_sync_fails_keeps_the_old_value_and_no_new_file(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    (tmp_path / "a").write_bytes(b"SENTINEL-value one")

    def fsync(fd: int) -> None:
        raise OSError(errno.EIO, "Input/output error")

    monkeypatch.setattr(os, "fsync", fsync)
    store = kleidouchos.open({"provider": "file", "dir": str(tmp_path)})
    with pytest.raises(KleidouchosError) as raised:
        asyncio.run(store.set("a", b"SENTINEL-value two"))
    assert raised.value.kind == "unavailable"
    assert os.listdir(tmp_path) == ["a"]
    assert (tmp_path / "a").read_bytes() == b"SENTINEL-value one"


def test_file_delete_of_a_name_that_is_a_folder_leaves_it_as_on_macos(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    (tmp_path / "sub").mkdir()
    unlink = os.unlink

    def unlink_as_on_macos(path: str) -> None:
        if os.path.isdir(path):  # macOS refuses with EPERM, not Linux's EISDIR
            raise PermissionError(errno.EPERM, "Operation not permitted", path)
        unlink(path)

    monkeypatch.setattr(os, "unlink", unlink_as_on_macos)
    store = kleidouchos.open({"provider": "file", "dir": str(tmp_path)})
    asyncio.run(store.delete("sub"))
    assert (tmp_path / "sub").is_dir()


@pytest.mark.skipif(
    sys.platform != "linux", reason="the opened folder is checked on Linux"
)
@pytest.mark.parametrize("call", ["set", "delete"])
def test_file_never_writes_or_deletes_outside_dir_through_a_link_swapped_in(
    tmp_path: Path, call: str
) -> None:
    # sub is a link to a folder inside dir, then to one outside it, and so on: a check of the path
    # followed by an act on it would reach outside dir.
    dir = tmp_path / "dir"
    (dir / "in").mkdir(parents=True)
    (tmp_path / "outside").mkdir()
    (tmp_path / "outside" / "x").write_text("out")
    (dir / "sub").symlink_to("in")
    stop = threading.Event()

    def flip() -> None:
        while not stop.is_set():
            for target in ("../outside", "in"):
                os.symlink(target, dir / "next")
                os.replace(dir / "next", dir / "sub")

    async def calls() -> None:
        store = kleidouchos.open({"provider": "file", "dir": str(dir)})
        for _ in range(2000):
            try:
                if call == "set":
                    await store.set("sub/x", b"in")
                else:
                    await store.delete("sub/x")
            except KleidouchosError as err:
                assert err.kind == "not_found"

    flipper = threading.Thread(target=flip)
    flipper.start()
    try:
        asyncio.run(calls())
    finally:
        stop.set()
        flipper.join()
    assert os.listdir(tmp_path / "outside") == ["x"]
    assert (tmp_path / "outside" / "x").read_text() == "out"


def test_a_version_other_than_current_or_previous_is_unsupported() -> None:
    async def main() -> None:
        store = kleidouchos.open({"provider": "memory", "values": {"a": "x"}})
        for each in (store, kleidouchos.cached(store, 60)):
            with pytest.raises(KleidouchosError) as raised:
                await each.get("a", version="older")  # type: ignore[arg-type]
            assert raised.value.kind == "unsupported"

    asyncio.run(main())


def test_memory_previous_ignores_direct_changes_until_a_set_replaces_nothing() -> None:
    async def main() -> None:
        values: dict[str, str | bytes] = {"a": "SENTINEL-value one"}
        store = kleidouchos.open({"provider": "memory", "values": values})
        await store.set("a", "SENTINEL-value two")
        values["a"] = (
            "SENTINEL-value three"  # a direct change records none and drops nothing
        )
        assert (
            await store.get("a", version="previous")
        ).bytes() == b"SENTINEL-value one"
        del values["a"]
        await store.set(
            "a", "SENTINEL-value four"
        )  # replaces nothing, so clears previous
        with pytest.raises(KleidouchosError) as raised:
            await store.get("a", version="previous")
        assert raised.value.kind == "not_found"

    asyncio.run(main())


class _FailsOnce:
    """Its first read is unavailable, or hangs, as the config's failure says; later reads give a value."""

    def __init__(self, config: Config) -> None:
        self._failure = config["failure"]
        self._reads = 0

    async def get(self, name: str, *, fresh: bool) -> Secret:
        self._reads += 1
        if self._reads == 1:
            if self._failure == "hangs":
                await asyncio.Future[None]()
            raise KleidouchosError("unavailable", "the store could not be reached")
        return Secret(b"SENTINEL-value")


kleidouchos.register("fails-once", _FailsOnce)


async def _turns() -> None:
    """Ample turns of the loop for a timer that is due to fire, and what it wakes to run."""
    for _ in range(20):
        await asyncio.sleep(0)


@pytest.mark.parametrize("failure", ["unavailable", "hangs"])
def test_watch_reads_again_at_the_next_interval_after_a_read_that_failed(
    failure: str,
) -> None:
    async def main() -> None:
        loop = asyncio.get_running_loop()
        assert isinstance(loop, _Clock)
        store = kleidouchos.open({"provider": "fails-once", "failure": failure})
        events = kleidouchos.watch(store, "x", 1)
        event = asyncio.ensure_future(anext(events))
        await _turns()  # the first read starts, at 0s
        # A read that hangs ends at its 10-second limit; an unavailable one, at once.
        failed = 10.0 if failure == "hangs" else 0.0
        for skipped, done in (
            (failed, False),
            (failed + 0.9, False),
            (failed + 1.1, True),
        ):
            loop.skipped = skipped
            await _turns()
            assert event.done() == done, f"at {skipped}s"
        secret = event.result()
        assert secret is not None and secret.bytes() == b"SENTINEL-value"
        await events.aclose()

    asyncio.run(main(), loop_factory=_Clock)


@pytest.mark.parametrize("interval", [0, -1])
def test_watch_of_an_interval_of_zero_or_less_reads_every_60_seconds(
    interval: float,
) -> None:
    async def main() -> None:
        loop = asyncio.get_running_loop()
        assert isinstance(loop, _Clock)
        values = {"x": "one"}
        events = kleidouchos.watch(
            kleidouchos.open({"provider": "memory", "values": values}), "x", interval
        )
        first = await anext(events)
        assert first is not None and first.bytes() == b"one"
        values["x"] = "two"
        event = asyncio.ensure_future(anext(events))
        for skipped, done in ((59.9, False), (60.1, True)):
            loop.skipped = skipped
            await _turns()
            assert event.done() == done, f"at {skipped}s"
        second = event.result()
        assert second is not None and second.bytes() == b"two"
        await events.aclose()

    asyncio.run(main(), loop_factory=_Clock)
