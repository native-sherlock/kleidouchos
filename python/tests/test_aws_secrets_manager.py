"""What the conformance cases cannot check against AWS Emulator."""

import asyncio
import logging
import os
import socket
import subprocess
import sys
import time
from datetime import UTC, datetime

import boto3
import pytest
from botocore.stub import Stubber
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


def scripted(monkeypatch: pytest.MonkeyPatch) -> Stubber:
    """Makes the provider's client one that gives the answers the test adds, and sends nothing."""
    client = boto3.session.Session().client("secretsmanager", region_name="us-east-1")
    monkeypatch.setattr(boto3.session.Session, "client", lambda *a, **k: client)
    return Stubber(client)


@aws
def test_a_set_that_loses_the_race_to_create_the_secret_puts_its_value(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    # A concurrent set creates the secret between this one's PutSecretValue and its CreateSecret.
    put = {"SecretId": "myapp/db", "SecretString": "SENTINEL-value"}
    with scripted(monkeypatch) as stub:
        stub.add_client_error("put_secret_value", "ResourceNotFoundException")
        stub.add_client_error("create_secret", "ResourceExistsException")
        stub.add_response("put_secret_value", {}, put)
        store = kleidouchos.open({"provider": "aws-secrets-manager"})
        asyncio.run(store.set("myapp/db", "SENTINEL-value"))
        stub.assert_no_pending_responses()


@aws
@pytest.mark.parametrize(
    ("call", "deleted", "kind"),
    [
        # AWS refuses to delete a secret already awaiting deletion; AWS Emulator does not.
        ("delete", True, None),
        # Otherwise the secret exists and the store refused for a reason of its own.
        ("delete", False, "unavailable"),
        ("set", False, "unavailable"),
    ],
)
def test_a_write_refused_as_invalid_succeeds_only_on_a_secret_awaiting_deletion(
    call: str, deleted: bool, kind: str | None, monkeypatch: pytest.MonkeyPatch
) -> None:
    with scripted(monkeypatch) as stub:
        first = "put_secret_value" if call == "set" else "delete_secret"
        stub.add_client_error(first, "InvalidRequestException")
        described = {"DeletedDate": datetime.now(UTC)} if deleted else {}
        stub.add_response("describe_secret", described, {"SecretId": "myapp/db"})
        store = kleidouchos.open({"provider": "aws-secrets-manager"})
        write = (
            store.set("myapp/db", "v") if call == "set" else store.delete("myapp/db")
        )
        got = None
        try:
            asyncio.run(write)
        except KleidouchosError as err:
            got = err.kind
        stub.assert_no_pending_responses()
    assert got == kind


@aws
def test_list_with_a_prefix_longer_than_any_aws_name_is_empty_before_any_request(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    with scripted(monkeypatch):  # given no answers, so any request fails the test
        store = kleidouchos.open({"provider": "aws-secrets-manager"})
        assert asyncio.run(store.list("a" * 513)) == []
