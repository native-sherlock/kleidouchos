"""Runs the cases in ../../conformance against the memory and file providers."""

import asyncio
import base64
import json
import logging
import re
import time
from collections.abc import Callable
from pathlib import Path
from typing import Any

import pytest

import kleidouchos
import kleidouchos.file
import kleidouchos.memory
from kleidouchos import KleidouchosError, Store

type Case = dict[str, Any]
type Value = str | dict[str, str]
type Setter = Callable[[dict[str, Value]], None]

CASES: list[Case] = [
    case
    for path in sorted((Path(__file__).parents[2] / "conformance").glob("*.json"))
    for case in json.loads(path.read_text())["cases"]
]

MARKER = re.compile("SENTINEL-(value|token)")


def as_bytes(value: Value) -> bytes:
    if isinstance(value, str):
        return value.encode()
    return base64.b64decode(value["base64"])


def memory_fixture(case: Case, tmp: Path) -> tuple[dict[str, Any], Setter]:
    values = {k: as_bytes(v) for k, v in case.get("seed", {}).items()}

    def set_values(changed: dict[str, Value]) -> None:
        values.update((k, as_bytes(v)) for k, v in changed.items())

    return {"provider": "memory", "values": values}, set_values


def file_fixture(case: Case, tmp: Path) -> tuple[dict[str, Any], Setter]:
    root = tmp / "dir"
    root.mkdir()

    def put(base: Path, values: dict[str, Value]) -> None:
        for name, value in values.items():
            (base / name).parent.mkdir(parents=True, exist_ok=True)
            (base / name).write_bytes(as_bytes(value))

    put(root, case.get("seed", {}))
    put(tmp, case.get("outside", {}))
    for link, target in case.get("symlinks", {}).items():
        (root / link).symlink_to(target)
    config: dict[str, Any] = {"provider": "file", "dir": str(root)}
    if mapped := case.get("fileFor"):
        config["fileFor"] = lambda name: mapped.get(name, name)
    return config, lambda values: put(root, values)


FIXTURES = {"memory": memory_fixture, "file": file_fixture}


def merge(base: dict[str, Any], over: dict[str, Any]) -> dict[str, Any]:
    """Lays a case's config over the fixture's: objects merge, null removes a setting at any depth."""
    out = dict(base)
    for k, v in over.items():
        if v is None:
            out.pop(k, None)
        elif isinstance(v, dict):
            out[k] = merge(out[k] if isinstance(out.get(k), dict) else {}, v)
        else:
            out[k] = v
    return out


def assert_no_secret(err: BaseException | None) -> None:
    """Checks an error, and every error chained to it, for a marker in its text, repr or attributes."""
    while err is not None:
        assert not MARKER.search(f"{err} {err!r} {vars(err)}"), (
            "an error holds a secret"
        )
        err = err.__cause__ or err.__context__


@pytest.mark.parametrize(
    ("provider", "case"),
    [
        pytest.param(p, c, id=f"{p}: {c['name']}")
        for c in CASES
        for p in FIXTURES
        if p in c["providers"]
    ],
)
def test_case(
    provider: str, case: Case, tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    caplog.set_level(logging.DEBUG)
    config, set_values = FIXTURES[provider](case, tmp_path)
    asyncio.run(run(case, merge(config, case.get("config", {})), set_values))
    assert not MARKER.search(caplog.text), "a log line holds a secret"


async def run(case: Case, config: dict[str, Any], set_values: Setter) -> None:
    try:
        store: Store = kleidouchos.open(config)
        if "cached" in case:
            store = kleidouchos.cached(store, case["cached"]["ttlMs"] / 1000)
    except KleidouchosError as err:
        assert_no_secret(err)
        assert err.kind == case.get("expectOpen", {}).get("error"), f"open: {err!r}"
        return
    assert "expectOpen" not in case, "open should have failed"
    for step in case["steps"]:
        if "set" in step:
            set_values(step["set"])
        elif "get" not in step:
            pytest.skip(f"the fixture has no {next(iter(step))}")
        elif "signins" in step["expect"]:
            pytest.skip("the store has no sign-ins")
        else:
            reads = (read(store, step) for _ in range(step.get("concurrent", 1)))
            await asyncio.gather(*reads)


async def read(store: Store, step: dict[str, Any]) -> None:
    expect = step["expect"]
    limit = step.get("limitMs")
    start = time.monotonic()
    task = asyncio.create_task(
        store.get(
            step["get"],
            fresh=step.get("fresh", False),
            timeout=None if limit is None else limit / 1000,
        )
    )
    if step.get("signal") == "cancelled":
        task.cancel()
    try:
        secret = await task
    except (asyncio.CancelledError, TimeoutError, KleidouchosError) as err:
        assert_no_secret(err)
        if isinstance(err, KleidouchosError):
            assert err.kind == expect.get("error"), f"unexpected error: {err!r}"
            return
        assert expect.get("stopped"), f"unexpected stop: {err!r}"
        ms = (time.monotonic() - start) * 1000
        if bounds := expect.get("elapsedMs"):
            assert bounds["min"] <= ms <= bounds["max"], f"stopped after {ms:.0f}ms"
        return
    assert not expect.get("stopped"), "the read should have stopped"
    assert "error" not in expect, f"want error {expect['error']}"
    if "bytes" in expect:
        assert secret.bytes() == expect["bytes"].encode()
    if "base64" in expect:
        assert secret.bytes() == base64.b64decode(expect["base64"])
    if "fields" in expect:
        assert secret.fields() == expect["fields"]
    if "fieldsError" in expect:
        with pytest.raises(KleidouchosError) as raised:
            secret.fields()
        assert_no_secret(raised.value)
        assert raised.value.kind == expect["fieldsError"]
