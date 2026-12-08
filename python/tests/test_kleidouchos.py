"""What the conformance cases cannot check through the memory and file providers."""

import asyncio
from pathlib import Path

import pytest

import kleidouchos
import kleidouchos.file
from kleidouchos import Config, ErrorKind, KleidouchosError, Secret


class _Hangs:
    async def get(self, name: str, *, fresh: bool) -> Secret:
        return await asyncio.Future[Secret]()


kleidouchos.register("hangs", lambda config: _Hangs())


class _Clock(asyncio.EventLoop):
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
