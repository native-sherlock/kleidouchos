"""What the conformance cases cannot check against a real store."""

import asyncio
import socket
import subprocess
import sys
import threading
from collections.abc import Callable, Coroutine
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

import httpx
import pytest

import kleidouchos
import kleidouchos.vault
from kleidouchos import KleidouchosError

type Handler = (
    Callable[[httpx.Request], httpx.Response]
    | Callable[[httpx.Request], Coroutine[None, None, httpx.Response]]
)


def config(
    tmp_path: Path, handler: Handler | None = None, **auth: str
) -> dict[str, Any]:
    token_file = tmp_path / "token"
    token_file.write_text("SENTINEL-token-1")
    out: dict[str, Any] = {
        "provider": "vault",
        "address": "http://vault.invalid",
        "auth": {"method": "kubernetes", "role": "r", "tokenFile": str(token_file)}
        | auth,
    }
    if handler:
        out["httpClient"] = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    return out


def signed_in(request: httpx.Request) -> httpx.Response | None:
    if request.url.path.endswith("/login"):
        return httpx.Response(200, json={"auth": {"client_token": "SENTINEL-token-2"}})
    return None


def error_of(config: dict[str, Any]) -> KleidouchosError:
    async def main() -> KleidouchosError:
        with pytest.raises(KleidouchosError) as raised:
            await kleidouchos.open(config).get("myapp/db")
        return raised.value

    return asyncio.run(main())


def test_the_core_and_its_other_providers_import_without_httpx() -> None:
    # None in sys.modules makes importing httpx fail, as if it were not installed.
    code = "import sys; sys.modules['httpx'] = None; import kleidouchos, kleidouchos.file, kleidouchos.memory"
    subprocess.run([sys.executable, "-c", code], check=True)


@pytest.mark.parametrize(
    "change",
    [
        {"mount": 5},
        {"auth": "token"},
        {"auth": {"method": "token", "tokenFile": None}},
        {"auth": {"method": "kubernetes", "role": "r", "tokenFile": "t", "path": 5}},
        {"address": "http://"},
        {"httpClient": object()},
    ],
)
def test_a_wrong_setting_is_invalid_config(
    tmp_path: Path, change: dict[str, Any]
) -> None:
    with pytest.raises(KleidouchosError) as raised:
        kleidouchos.open(config(tmp_path) | change)
    assert raised.value.kind == "invalid_config"


def test_a_401_on_a_read_is_taken_as_a_403(tmp_path: Path) -> None:
    """A real store answers a refused token with 403; a proxy in front of it may answer 401."""
    reads = 0

    def handler(request: httpx.Request) -> httpx.Response:
        nonlocal reads
        if answer := signed_in(request):
            return answer
        reads += 1
        return httpx.Response(401)

    assert error_of(config(tmp_path, handler)).kind == "denied"
    assert reads == 2


def test_list_visits_only_the_folders_that_could_hold_the_prefix(
    tmp_path: Path,
) -> None:
    keys = {"a/": ["b/", "bc/", "c/", "x"], "a/b/": ["../", "d"], "a/bc/": ["e"]}
    listed = []

    def handler(request: httpx.Request) -> httpx.Response:
        if answer := signed_in(request):
            return answer
        folder = request.url.path.removeprefix("/v1/secret/metadata/")
        listed.append(folder)
        return httpx.Response(200, json={"data": {"keys": keys[folder]}})

    store = kleidouchos.open(config(tmp_path, handler))
    assert asyncio.run(store.list("a/b")) == ["a/b/d", "a/bc/e"]
    # Not a/c/, which cannot hold a/b, nor a/b/../, which would climb out of the folder.
    assert sorted(listed) == ["a/", "a/b/", "a/bc/"]


def test_a_404_on_delete_is_not_an_error(tmp_path: Path) -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        return signed_in(request) or httpx.Response(404)

    asyncio.run(kleidouchos.open(config(tmp_path, handler)).delete("myapp/db"))


def test_a_read_cancelled_mid_sign_in_leaves_the_next_reads_working(
    tmp_path: Path,
) -> None:
    signins = 0

    async def handler(request: httpx.Request) -> httpx.Response:
        nonlocal signins
        if answer := signed_in(request):
            signins += 1
            if signins == 1:
                await asyncio.Future()  # the first sign-in never answers
            return answer
        return httpx.Response(200, json={"data": {"data": {"username": "app"}}})

    async def main() -> None:
        store = kleidouchos.open(config(tmp_path, handler))
        cancelled = asyncio.create_task(store.get("myapp/db"))
        waiting = asyncio.create_task(store.get("myapp/db"))  # waits for that sign-in
        while signins == 0:
            await asyncio.sleep(0.01)
        cancelled.cancel()
        assert (await waiting).fields() == {"username": "app"}
        assert (await store.get("myapp/db")).fields() == {"username": "app"}
        assert signins == 2
        with pytest.raises(asyncio.CancelledError):
            await cancelled

    asyncio.run(main())


def test_a_read_that_stops_while_it_waits_for_a_sign_in_keeps_its_own_limit(
    tmp_path: Path,
) -> None:
    signins = 0

    async def main() -> None:
        answered = asyncio.Event()

        async def handler(request: httpx.Request) -> httpx.Response:
            nonlocal signins
            if answer := signed_in(request):
                signins += 1
                await answered.wait()
                return answer
            return httpx.Response(200, json={"data": {"data": {"username": "app"}}})

        store = kleidouchos.open(config(tmp_path, handler))
        signing_in = asyncio.create_task(store.get("myapp/db"))
        while signins == 0:
            await asyncio.sleep(0.01)
        # This read waits for that sign-in, and its own limit stops it.
        with pytest.raises(TimeoutError):
            await store.get("myapp/db", timeout=0.05)
        answered.set()
        assert (await signing_in).fields() == {"username": "app"}
        assert signins == 1

    asyncio.run(main())


@pytest.mark.parametrize("method", ["token", "kubernetes"])
def test_an_unreachable_stores_error_carries_no_token(
    tmp_path: Path, method: str
) -> None:
    """httpx's errors carry the request, whose header or body holds the token."""
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        address = f"http://127.0.0.1:{s.getsockname()[1]}"
    err: BaseException | None = error_of(
        config(tmp_path, method=method) | {"address": address}
    )
    assert isinstance(err, KleidouchosError) and err.kind == "unavailable"
    while err is not None:
        request = getattr(err, "_request", None)
        carried = f"{request.headers!r} {request.content!r}" if request else ""
        assert "SENTINEL" not in f"{err!r} {vars(err)} {carried}"
        err = err.__cause__ or err.__context__


def test_a_store_serves_reads_from_separate_event_loops(tmp_path: Path) -> None:
    # A sync caller runs each read with asyncio.run, a new loop each time: no connection may outlive its loop.
    class Vault(BaseHTTPRequestHandler):
        protocol_version = (
            "HTTP/1.1"  # keep-alive, so a client would pool the connection
        )

        def do_GET(self) -> None:
            body = b'{"data": {"data": {"username": "app"}}}'
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, format: str, *args: Any) -> None:
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), Vault)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        token_file = tmp_path / "token"
        token_file.write_text("SENTINEL-token-1")
        store = kleidouchos.open(
            {
                "provider": "vault",
                "address": f"http://127.0.0.1:{server.server_address[1]}",
                "auth": {"method": "token", "tokenFile": str(token_file)},
            }
        )
        for _ in range(2):
            assert asyncio.run(store.get("myapp/db")).fields() == {"username": "app"}
    finally:
        server.shutdown()


def test_previous_of_a_version_deleted_in_the_store_is_not_found(
    tmp_path: Path,
) -> None:
    read = []

    def handler(request: httpx.Request) -> httpx.Response:
        if answer := signed_in(request):
            return answer
        read.append(str(request.url))
        if request.url.query:  # Vault answers a deleted version with 404
            return httpx.Response(404)
        data = {"data": {"v": "SENTINEL-value"}, "metadata": {"version": 3}}
        return httpx.Response(200, json={"data": data})

    store = kleidouchos.open(config(tmp_path, handler))
    with pytest.raises(KleidouchosError) as raised:
        asyncio.run(store.get("myapp/db", version="previous"))
    assert raised.value.kind == "not_found"
    url = "http://vault.invalid/v1/secret/data/myapp/db"
    assert read == [url, f"{url}?version=2"]


@pytest.mark.parametrize(
    ("metadata", "kind"),
    [
        ({}, "unavailable"),
        ({"version": None}, "unavailable"),
        ({"version": "2"}, "unavailable"),
        ({"version": 2.5}, "unavailable"),
        ({"version": True}, "unavailable"),
        ({"version": 0}, "unavailable"),
        ({"version": -1}, "unavailable"),
        ({"version": 1}, "not_found"),  # no earlier version
    ],
)
def test_previous_of_an_answer_with_no_usable_version_number_is_unavailable(
    tmp_path: Path, metadata: dict[str, object], kind: str
) -> None:
    read = []

    def handler(request: httpx.Request) -> httpx.Response:
        if answer := signed_in(request):
            return answer
        read.append(str(request.url))
        data = {"data": {"v": "SENTINEL-value"}, "metadata": metadata}
        return httpx.Response(200, json={"data": data})

    store = kleidouchos.open(config(tmp_path, handler))
    with pytest.raises(KleidouchosError) as raised:
        asyncio.run(store.get("myapp/db", version="previous"))
    assert raised.value.kind == kind
    assert read == ["http://vault.invalid/v1/secret/data/myapp/db"]
