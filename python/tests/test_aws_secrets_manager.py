"""What the conformance cases cannot check against AWS Emulator."""

import asyncio
import logging
import os
import socket
import subprocess
import sys
import time

import pytest
from types_boto3_secretsmanager import SecretsManagerClient

import kleidouchos
import kleidouchos.aws_secrets_manager
from kleidouchos import KleidouchosError

# Every test that builds a client runs in the emulator's environment, which holds no real credentials.
aws = pytest.mark.usefixtures("secrets_manager")


def stand_in(monkeypatch: pytest.MonkeyPatch, port: int) -> None:
    """Points the provider at a stand-in store on this port."""
    monkeypatch.setattr(
        kleidouchos.aws_secrets_manager, "_endpoint_url", f"http://127.0.0.1:{port}"
    )


def test_the_core_and_its_other_providers_import_without_boto3() -> None:
    # None in sys.modules makes importing a module fail, as if it were not installed.
    code = (
        "import sys; sys.modules['boto3'] = sys.modules['botocore'] = None;"
        " import kleidouchos, kleidouchos.file, kleidouchos.memory, kleidouchos.vault"
    )
    subprocess.run([sys.executable, "-c", code], check=True)


def test_a_region_that_is_not_a_string_is_invalid_config() -> None:
    with pytest.raises(KleidouchosError) as raised:
        kleidouchos.open({"provider": "aws-secrets-manager", "region": 5})
    assert raised.value.kind == "invalid_config"


@aws
def test_open_leaves_the_aws_settings_to_the_first_read() -> None:
    # botocore looks up credentials when it makes a client, which can be a network call:
    # open makes none, so a bad region is found by the first read, as in the other languages.
    store = kleidouchos.open(
        {"provider": "aws-secrets-manager", "region": "not a region"}
    )
    with pytest.raises(KleidouchosError) as raised:
        asyncio.run(store.get("myapp/db"))
    assert raised.value.kind == "invalid_config"


def test_a_store_serves_reads_from_separate_event_loops(
    secrets_manager: SecretsManagerClient,
) -> None:
    # A sync caller runs each read with asyncio.run, a new loop each time.
    name = f"loops-{os.getpid()}/myapp/db"
    secrets_manager.create_secret(Name=name, SecretString='{"username":"app"}')
    try:
        store = kleidouchos.open({"provider": "aws-secrets-manager"})
        for _ in range(2):
            assert asyncio.run(store.get(name)).fields() == {"username": "app"}
    finally:
        secrets_manager.delete_secret(SecretId=name, ForceDeleteWithoutRecovery=True)


@aws
def test_a_sync_callers_asyncio_run_returns_once_its_read_times_out(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    # asyncio.run waits for its loop's default executor, so a read must not leave a thread there.
    with socket.create_server(("127.0.0.1", 0)) as hangs:  # accepts, never answers
        stand_in(monkeypatch, hangs.getsockname()[1])
        store = kleidouchos.open({"provider": "aws-secrets-manager"})
        start = time.monotonic()
        with pytest.raises(TimeoutError):
            asyncio.run(store.get("myapp/db", timeout=0.2))
        assert time.monotonic() - start < 1


@aws
def test_neither_an_error_nor_a_debug_log_line_holds_a_credential(
    monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    # botocore logs the signed request at debug level, with its headers and so the session token.
    monkeypatch.setenv("AWS_ACCESS_KEY_ID", "SENTINEL-token-id")
    monkeypatch.setenv("AWS_SECRET_ACCESS_KEY", "SENTINEL-token-key")
    monkeypatch.setenv("AWS_SESSION_TOKEN", "SENTINEL-token-session")
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        stand_in(monkeypatch, s.getsockname()[1])  # nothing listens: the store is down
    caplog.set_level(logging.DEBUG)
    store = kleidouchos.open({"provider": "aws-secrets-manager"})
    with pytest.raises(KleidouchosError) as raised:
        asyncio.run(store.get("myapp/db"))
    assert raised.value.kind == "unavailable"
    err: BaseException | None = raised.value
    while err is not None:
        assert "SENTINEL" not in f"{err!r} {vars(err)}"
        err = err.__cause__ or err.__context__
    assert "SENTINEL" not in caplog.text
