"""Runs the cases in ../../conformance against the memory and file providers, the vault
provider against a real Vault and a real OpenBao in Docker, and the aws-secrets-manager
provider against AWS Emulator."""

import asyncio
import base64
import json
import logging
import os
import re
import socket
import subprocess
import threading
import time
import urllib.error
import urllib.request
from collections.abc import AsyncGenerator, Callable, Coroutine, Iterator
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import quote

import httpx
import pytest
from types_boto3_secretsmanager import SecretsManagerClient

import kleidouchos
import kleidouchos.aws_secrets_manager
import kleidouchos.file
import kleidouchos.memory
import kleidouchos.vault
from kleidouchos import Config, KleidouchosError, Secret, Store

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


def as_value(value: Any) -> bytes | str | dict[str, str]:
    """A set step's value as set takes it: a string as it is, fields as a mapping, else bytes."""
    if isinstance(value, str):
        return value
    fields: dict[str, str] | None = value.get("fields")
    return as_bytes(value) if fields is None else fields


class ReadOnly:
    """memory-read-only: memory's map, through a provider written for reading only."""

    def __init__(self, config: Config) -> None:
        self._store = kleidouchos.open({**config, "provider": "memory"})

    async def get(self, name: str, *, fresh: bool) -> Secret:
        return await self._store.get(name, fresh=fresh)


kleidouchos.register("memory-read-only", ReadOnly)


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
            # A new file renamed into place, as an operator or Kubernetes does, so a watch
            # never reads it half-written.
            temp = (base / name).with_name("..operator-" + (base / name).name)
            temp.write_bytes(as_bytes(value))
            temp.replace(base / name)

    put(root, case.get("seed", {}))
    put(tmp, case.get("outside", {}))
    for link, target in case.get("symlinks", {}).items():
        (root / link).symlink_to(target)
    if case.get("readOnly"):
        if os.geteuid() == 0:
            pytest.skip("permissions do not stop root")
        for folder in folders(root):
            folder.chmod(0o555)
    config: dict[str, Any] = {"provider": "file", "dir": str(root)}
    if mapped := case.get("fileFor"):
        config["fileFor"] = lambda name: mapped.get(name, name)
    return config, lambda values: put(root, values)


def folders(root: Path) -> list[Path]:
    return [root, *(p for p in root.rglob("*") if p.is_dir() and not p.is_symlink())]


def outside(tmp: Path) -> dict[str, bytes]:
    """The files under the fixture's root that are not in dir."""
    files = (p for p in tmp.rglob("*") if p.is_file() and not p.is_symlink())
    return {
        p.relative_to(tmp).as_posix(): p.read_bytes()
        for p in files
        if p.relative_to(tmp).parts[0] != "dir"
    }


# memory-read-only reads the map memory's fixture makes.
FIXTURES = {
    "memory": memory_fixture,
    "memory-read-only": memory_fixture,
    "file": file_fixture,
}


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
    config = merge({**config, "provider": provider}, case.get("config", {}))
    try:
        asyncio.run(run(case, config, set_values))
    finally:
        if case.get("readOnly"):
            for folder in folders(tmp_path / "dir"):
                folder.chmod(0o700)
    if provider == "file":
        want = {k: as_bytes(v) for k, v in case.get("outside", {}).items()}
        assert outside(tmp_path) == want, "a file outside dir changed"
    assert not MARKER.search(caplog.text), "a log line holds a secret"


async def run(
    case: Case,
    config: dict[str, Any],
    set_values: Setter,
    revoke_token: Callable[[], None] | None = None,
    signins: Callable[[], int] | None = None,
    delete: Callable[[str], None] | None = None,
    namespace: str = "",
) -> None:
    try:
        store: Store = kleidouchos.open(config)
        if "cached" in case:
            store = kleidouchos.cached(store, case["cached"]["ttlMs"] / 1000)
    except KleidouchosError as err:
        assert_no_secret(err)
        assert err.kind == case.get("expectOpen", {}).get("error"), f"open: {err!r}"
        return
    assert "expectOpen" not in case, "open should have failed"
    watch: Watch | None = None
    try:
        for step in case["steps"]:
            expect = step.get("expect", step.get("next", {}))
            if "operator_set" in step:
                set_values(step["operator_set"])
            elif step.get("revoke_token") and revoke_token:
                revoke_token()
            elif "operator_delete" in step and delete:
                delete(step["operator_delete"])
            elif "fileMode" in step:
                mode = (Path(config["dir"]) / step["fileMode"]).stat().st_mode & 0o777
                assert f"{mode:04o}" == expect["mode"], f"{step['fileMode']} mode"
            elif not (CALLS | WATCHING) & step.keys():
                pytest.skip(f"the fixture has no {next(iter(step))}")
            elif "signins" in expect and signins is None:
                pytest.skip("the store has no sign-ins")
            elif "watch" in step:
                name = namespace + step["watch"] if step["watch"] else ""
                events = kleidouchos.watch(store, name, step["intervalMs"] / 1000)
                watch = Watch(events)
            elif "next" in step:
                assert watch, "no watch has started"
                await watch.next(expect, step.get("withinMs", 5000) / 1000)
            elif "stop_watch" in step:
                assert watch, "no watch has started"
                async with asyncio.timeout(1):
                    await watch.stop()
                with pytest.raises(StopAsyncIteration):
                    await anext(watch.events)
            else:
                calls = (
                    call(store, step, namespace)
                    for _ in range(step.get("concurrent", 1))
                )
                await asyncio.gather(*calls)
            if signins and "signins" in expect:
                assert signins() == expect["signins"], "sign-ins differ"
    finally:
        if watch:
            await watch.stop()


CALLS = {"get", "set", "delete", "list"}
WATCHING = {"watch", "next", "stop_watch"}


class Watch:
    """The case's one watch, and the read of its next event, which a none step leaves pending."""

    def __init__(self, events: AsyncGenerator[Secret | None, None]) -> None:
        self.events = events
        self.pending: asyncio.Future[Secret | None] | None = None

    async def next(self, expect: dict[str, Any], within: float) -> None:
        if self.pending is None:
            self.pending = asyncio.ensure_future(anext(self.events))
        done, _ = await asyncio.wait({self.pending}, timeout=within)
        if expect.get("none"):
            assert not done, "the watch gave an event"
            return
        assert done, f"no event within {within}s"
        event, self.pending = self.pending, None
        try:
            result = event.result()
        except KleidouchosError as err:
            assert_no_secret(err)
            assert err.kind == expect.get("ended"), f"unexpected error: {err!r}"
            with pytest.raises(StopAsyncIteration):
                await anext(self.events)
            return
        assert "ended" not in expect, "the watch should have ended"
        if "error" in expect:  # not_found, which Python gives as None
            assert result is None, "want not_found"
        else:
            assert result is not None, "want a value, not not_found"
            check_secret(result, expect)

    async def stop(self) -> None:
        """Stops the watch as its caller would: cancels the read of it in flight, then closes it."""
        if self.pending:
            self.pending.cancel()
            await asyncio.wait({self.pending})
            self.pending = None
        await self.events.aclose()


async def call(store: Store, step: dict[str, Any], namespace: str) -> None:
    """Makes the step's call, in the case's namespace, and checks what it gives."""
    expect = step["expect"]
    limit = step.get("limitMs")
    timeout = None if limit is None else limit / 1000
    coro: Coroutine[Any, Any, Any]
    if "get" in step:
        name = namespace + step["get"] if step["get"] else ""
        coro = store.get(
            name,
            fresh=step.get("fresh", False),
            version=step.get("version", "current"),
            timeout=timeout,
        )
    elif "set" in step:
        name = namespace + step["set"] if step["set"] else ""
        coro = store.set(name, as_value(step["value"]), timeout=timeout)
    elif "delete" in step:
        name = namespace + step["delete"] if step["delete"] else ""
        coro = store.delete(name, timeout=timeout)
    else:
        coro = store.list(namespace + step["list"], timeout=timeout)
    start = time.monotonic()
    task = asyncio.create_task(coro)
    if step.get("signal") == "cancelled":
        task.cancel()
    try:
        result: Any = await task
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
    assert not expect.get("stopped"), "the call should have stopped"
    assert "error" not in expect, f"want error {expect['error']}"
    if expect.get("ok"):
        assert result is None
    if "names" in expect:
        assert [n.removeprefix(namespace) for n in result] == expect["names"]
    check_secret(result, expect)


def check_secret(result: Any, expect: dict[str, Any]) -> None:
    """Checks a value against the expect's bytes, base64, fields or fieldsError, if it has one."""
    if "bytes" in expect:
        assert result.bytes() == expect["bytes"].encode()
    if "base64" in expect:
        assert result.bytes() == base64.b64decode(expect["base64"])
    if "fields" in expect:
        assert result.fields() == expect["fields"]
    if "fieldsError" in expect:
        with pytest.raises(KleidouchosError) as raised:
            result.fields()
        assert_no_secret(raised.value)
        assert raised.value.kind == expect["fieldsError"]


# The vault provider against a real Vault and a real OpenBao, each in Docker on the host
# network and a free port. The kubernetes method needs a TokenReview answer, which the
# Reviewer below gives, counting each one as a sign-in.

ROOT_TOKEN = "SENTINEL-token-root"
MOUNTS = ("secret", "kv")  # emptied before each case
STORES = {
    "vault": ("hashicorp/vault:latest", "VAULT"),
    "openbao": ("openbao/openbao:latest", "BAO"),
}


def _part(text: str) -> str:
    return base64.urlsafe_b64encode(text.encode()).rstrip(b"=").decode()


# An unsigned service-account token with the claims the kubernetes method reads: the
# store checks it with the Reviewer, not by its signature.
JWT = ".".join(
    map(
        _part,
        [
            '{"alg":"RS256","typ":"JWT"}',
            (
                '{"iss":"kubernetes/serviceaccount","sub":"system:serviceaccount:default:myapp",'
                '"kubernetes.io":{"namespace":"default","serviceaccount":{"name":"myapp","uid":"1"}}}'
            ),
            "sig",
        ],
    )
)


class Reviewer(BaseHTTPRequestHandler):
    """Vouches for any service-account token, as Kubernetes' TokenReview would for JWT."""

    reviews = 0  # one server thread answers, so the count needs no lock

    def do_POST(self) -> None:
        self.rfile.read(int(self.headers.get("Content-Length") or 0))
        Reviewer.reviews += 1
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(
            b'{"apiVersion":"authentication.k8s.io/v1","kind":"TokenReview","status":'
            b'{"authenticated":true,"user":{"username":"system:serviceaccount:default:myapp",'
            b'"uid":"1","groups":["system:serviceaccounts"]}}}'
        )

    def log_message(self, format: str, *args: Any) -> None:
        pass


def free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port: int = s.getsockname()[1]
        return port


def api(address: str, method: str, path: str, body: object = None) -> Any:
    """Calls the store directly, as root."""
    request = urllib.request.Request(
        f"{address}/v1/{path}",
        method=method,
        headers={"X-Vault-Token": ROOT_TOKEN},
        data=None if body is None else json.dumps(body).encode(),
    )
    with urllib.request.urlopen(request) as response:
        answer = response.read()
    return json.loads(answer) if answer else None


def ca_cert(tmp: Path) -> str:
    """Any certificate: OpenBao wants a CA even though the Reviewer is plain http."""
    subprocess.run(
        [
            "openssl",
            "req",
            "-x509",
            "-newkey",
            "ec",
            "-pkeyopt",
            "ec_paramgen_curve:prime256v1",
        ]
        + ["-nodes", "-subj", "/CN=test", "-days", "1"]
        + ["-keyout", str(tmp / "key"), "-out", str(tmp / "cert")],
        check=True,
        capture_output=True,
    )
    return (tmp / "cert").read_text()


def configure(address: str, reviewer: str, ca: str) -> None:
    for _ in range(150):
        try:
            api(address, "GET", "sys/health")
            break
        except OSError:
            time.sleep(0.2)
    else:
        raise RuntimeError(f"no store came up at {address}")
    api(address, "POST", "sys/mounts/kv", {"type": "kv", "options": {"version": "2"}})
    policy = "".join(
        f'path "{m}/data/*" {{ capabilities = ["create", "update", "read"] }}\n'
        f'path "{m}/metadata/*" {{ capabilities = ["delete", "list"] }}\n'
        f'path "{m}/metadata" {{ capabilities = ["list"] }}\n'
        for m in MOUNTS
    )
    api(address, "PUT", "sys/policies/acl/kv-write", {"policy": policy})
    api(address, "POST", "sys/auth/kubernetes", {"type": "kubernetes"})
    api(
        address,
        "POST",
        "auth/kubernetes/config",
        {
            "kubernetes_host": reviewer,
            "token_reviewer_jwt": "x",
            "disable_local_ca_jwt": True,
            "disable_iss_validation": True,
            "kubernetes_ca_cert": ca,
        },
    )
    role = {
        "bound_service_account_names": "myapp",
        "bound_service_account_namespaces": "default",
        "ttl": "1h",
    }
    api(address, "POST", "auth/kubernetes/role/myapp", role | {"policies": "kv-write"})
    api(
        address, "POST", "auth/kubernetes/role/myapp-denied", role
    )  # signs in, reads nothing


@pytest.fixture(scope="session")
def stores(tmp_path_factory: pytest.TempPathFactory) -> Iterator[dict[str, str]]:
    """Runs a Vault and an OpenBao for the whole run, and removes them at its end, pass or fail."""
    if os.environ.get("KLEIDOUCHOS_NO_DOCKER"):
        pytest.skip("KLEIDOUCHOS_NO_DOCKER is set")
    reviewer = HTTPServer(("127.0.0.1", 0), Reviewer)
    threading.Thread(target=reviewer.serve_forever, daemon=True).start()
    names: list[str] = []
    try:
        addresses = {}
        for which, (image, env) in STORES.items():
            # Unique to this run, since another run may use Docker at the same time.
            names.append(name := f"kleidouchos-py-{which}-{os.getpid()}")
            port = free_port()
            subprocess.run(
                ["docker", "run", "-d", "--rm", "--name", name, "--network", "host"]
                + ["-e", f"{env}_DEV_ROOT_TOKEN_ID={ROOT_TOKEN}"]
                + ["-e", f"{env}_DEV_LISTEN_ADDRESS=127.0.0.1:{port}"]
                + [image, "server", "-dev"],
                check=True,
                capture_output=True,
            )
            addresses[which] = f"http://127.0.0.1:{port}"
        ca = ca_cert(tmp_path_factory.mktemp("ca"))
        for address in addresses.values():
            configure(address, f"http://127.0.0.1:{reviewer.server_port}", ca)
        yield addresses
    finally:
        subprocess.run(["docker", "rm", "-f", *names], check=False, capture_output=True)
        reviewer.shutdown()
        reviewer.server_close()


class Errors(httpx.AsyncBaseTransport):
    """A store that answers every call on the mount with an error of its own, and signs in as usual."""

    def __init__(self, mount: str) -> None:
        self._mount = f"/v1/{mount}/"
        self._store = httpx.AsyncHTTPTransport()

    async def handle_async_request(self, request: httpx.Request) -> httpx.Response:
        if request.url.path.startswith(self._mount):
            return httpx.Response(
                500, json={"errors": ["internal error SENTINEL-value"]}
            )
        return await self._store.handle_async_request(request)


class VaultFixture:
    """One case's store: the config to open, its seeds, and the levers its steps pull."""

    def __init__(self, address: str, case: Case, tmp: Path) -> None:
        self.address = address
        self.mount = case.get("config", {}).get("mount", "secret").strip("/")
        self.base = Reviewer.reviews
        self.hangs: socket.socket | None = None
        token_file = tmp / "token"
        method = (case.get("config", {}).get("auth") or {}).get("method")
        token = ROOT_TOKEN if method == "token" else JWT
        token_file.write_text(case.get("token") or token)
        role = "myapp-denied" if case.get("store") == "refuses" else "myapp"
        auth = {"method": "kubernetes", "role": role, "tokenFile": str(token_file)}
        self.config: dict[str, Any] = {
            "provider": "vault",
            "address": address,
            "auth": auth,
        }
        match case.get("store"):
            case "down":
                self.config["address"] = f"http://127.0.0.1:{free_port()}"
            case "hangs":
                # The system accepts the connection; nothing ever reads it or answers.
                self.hangs = socket.create_server(("127.0.0.1", 0))
                self.config["address"] = (
                    f"http://127.0.0.1:{self.hangs.getsockname()[1]}"
                )
            case "errors":
                self.config["httpClient"] = httpx.AsyncClient(
                    transport=Errors(self.mount)
                )
        for mount in MOUNTS:
            for name in self.names(mount, ""):
                api(self.address, "DELETE", f"{mount}/metadata/{quote(name)}")
        self.set(case.get("seed", {}))

    def names(self, mount: str, folder: str) -> list[str]:
        """Every name in the folder and below it, as root."""
        try:
            answer = api(self.address, "LIST", f"{mount}/metadata/{quote(folder)}")
        except urllib.error.HTTPError as err:
            if err.code == 404:  # an empty folder
                return []
            raise
        keys: list[str] = answer["data"]["keys"]
        return [
            name
            for key in keys
            for name in (
                self.names(mount, folder + key) if key.endswith("/") else [folder + key]
            )
        ]

    def set(self, values: dict[str, Value]) -> None:
        for name, value in values.items():
            # A key-value store holds fields only, so a case that seeds anything else lists no vault.
            fields = json.loads(as_bytes(value))
            assert isinstance(fields, dict), f"the seed of {name} is not a JSON object"
            api(
                self.address,
                "POST",
                f"{self.mount}/data/{quote(name)}",
                {"data": fields},
            )

    def revoke_token(self) -> None:
        """Revokes every token the kubernetes method gave, as if it had expired."""
        for accessor in api(self.address, "LIST", "auth/token/accessors")["data"][
            "keys"
        ]:
            token = api(
                self.address,
                "POST",
                "auth/token/lookup-accessor",
                {"accessor": accessor},
            )
            if token["data"]["display_name"].startswith("kubernetes-"):
                api(
                    self.address,
                    "POST",
                    "auth/token/revoke-accessor",
                    {"accessor": accessor},
                )

    def signins(self) -> int:
        return Reviewer.reviews - self.base

    def close(self) -> None:
        if self.hangs:
            self.hangs.close()


@pytest.mark.parametrize(
    ("which", "case"),
    [
        pytest.param(w, c, id=f"{w}: {c['name']}")
        for c in CASES
        for w in STORES
        if w in c["providers"]
    ],
)
def test_store_case(
    which: str,
    case: Case,
    stores: dict[str, str],
    tmp_path: Path,
    caplog: pytest.LogCaptureFixture,
) -> None:
    """Each case opens provider vault, unless its config says openbao."""
    caplog.set_level(logging.DEBUG)
    fx = VaultFixture(stores[which], case, tmp_path)
    try:
        config = merge(fx.config, case.get("config", {}))
        asyncio.run(run(case, config, fx.set, fx.revoke_token, fx.signins))
    finally:
        fx.close()
    assert not MARKER.search(caplog.text), "a log line holds a secret"


# The aws-secrets-manager provider against AWS Emulator, which scripts/test-python starts. Each
# case's names take a prefix of its own, since the emulator cannot recreate a deleted name. A
# fault is a stand-in store of the test's own, which the provider's endpoint hook points at.


class StoreError(BaseHTTPRequestHandler):
    """A store that answers every call with an error of its own."""

    def do_POST(self) -> None:
        self.rfile.read(int(self.headers.get("Content-Length") or 0))
        body = b'{"__type":"InternalServiceError","message":"SENTINEL-value"}'
        self.send_response(500)
        self.send_header("Content-Type", "application/x-amz-json-1.1")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, format: str, *args: Any) -> None:
        pass


@contextmanager
def unlogged() -> Iterator[None]:
    """The fixture's own calls carry the values it seeds, which botocore logs at debug level."""
    logging.disable(logging.DEBUG)
    try:
        yield
    finally:
        logging.disable(logging.NOTSET)


class AwsFixture:
    """One case's secrets in the emulator, and the stand-in store its fault needs."""

    cases = 0

    def __init__(
        self,
        client: SecretsManagerClient,
        case: Case,
        monkeypatch: pytest.MonkeyPatch,
    ) -> None:
        AwsFixture.cases += 1
        self.client = client
        self.prefix = f"case{AwsFixture.cases}-{os.getpid()}/"
        self.seeded: set[str] = set()
        self.hangs: socket.socket | None = None
        self.errors: HTTPServer | None = None
        endpoint = None
        match case.get("store"):
            case "down":
                endpoint = f"http://127.0.0.1:{free_port()}"
            case "hangs":
                # The system accepts the connection; nothing ever reads it or answers.
                self.hangs = socket.create_server(("127.0.0.1", 0))
                endpoint = f"http://127.0.0.1:{self.hangs.getsockname()[1]}"
            case "errors":
                self.errors = HTTPServer(("127.0.0.1", 0), StoreError)
                threading.Thread(target=self.errors.serve_forever, daemon=True).start()
                endpoint = f"http://127.0.0.1:{self.errors.server_port}"
        if endpoint:
            monkeypatch.setattr(
                kleidouchos.aws_secrets_manager, "_endpoint_url", endpoint
            )
        self.set(case.get("seed", {}))

    def qualify(self, name: str) -> str:
        return self.prefix + name if name else name

    def set(self, values: dict[str, Value]) -> None:
        for name, value in values.items():
            name = self.qualify(name)
            with unlogged():
                if name in self.seeded:
                    if isinstance(value, str):
                        self.client.put_secret_value(SecretId=name, SecretString=value)
                    else:
                        self.client.put_secret_value(
                            SecretId=name, SecretBinary=as_bytes(value)
                        )
                elif isinstance(value, str):
                    self.client.create_secret(Name=name, SecretString=value)
                else:
                    self.client.create_secret(Name=name, SecretBinary=as_bytes(value))
            self.seeded.add(name)

    def delete(self, name: str) -> None:
        """Schedules the secret for deletion, with the default recovery window."""
        self.client.delete_secret(SecretId=self.qualify(name))

    def close(self) -> None:
        """Removes every secret of the case, those its set steps made and those awaiting deletion too."""
        pages = self.client.get_paginator("list_secrets").paginate(
            Filters=[{"Key": "name", "Values": [self.prefix]}],
            IncludePlannedDeletion=True,
        )
        for page in pages:
            for secret in page["SecretList"]:
                self.client.delete_secret(
                    SecretId=secret["Name"], ForceDeleteWithoutRecovery=True
                )
        if self.hangs:
            self.hangs.close()
        if self.errors:
            self.errors.shutdown()
            self.errors.server_close()


@pytest.mark.parametrize(
    "case",
    [
        pytest.param(c, id=f"aws-secrets-manager: {c['name']}")
        for c in CASES
        if "aws-secrets-manager" in c["providers"]
    ],
)
def test_aws_case(
    case: Case,
    secrets_manager: SecretsManagerClient,
    monkeypatch: pytest.MonkeyPatch,
    caplog: pytest.LogCaptureFixture,
) -> None:
    caplog.set_level(logging.DEBUG)
    fx = AwsFixture(secrets_manager, case, monkeypatch)
    try:
        config = merge({"provider": "aws-secrets-manager"}, case.get("config", {}))
        asyncio.run(run(case, config, fx.set, delete=fx.delete, namespace=fx.prefix))
    finally:
        fx.close()
    assert not MARKER.search(caplog.text), "a log line holds a secret"
