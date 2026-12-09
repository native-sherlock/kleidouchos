"""The ``vault`` provider, also registered as ``openbao``: HashiCorp Vault, and OpenBao, which keeps Vault's API.

Config: ``address``, an http or https URL with no query or fragment; ``mount``, default ``secret``,
a ``/`` at either end dropped, with no empty, ``.`` or ``..`` part and no ``%``, ``?`` or ``#``;
``auth``, whose ``method`` is ``kubernetes``, with ``role``, ``tokenFile`` and ``path`` (default
``kubernetes``, as ``mount``), or ``token``, with ``tokenFile``; and in
code an optional ``httpClient``, an ``httpx.AsyncClient``. A name is read from
``<address>/v1/<mount>/data/<name>``, the key-value store version 2. A token the store refuses leads to
one fresh sign-in, and concurrent reads share it.

Needs the ``vault`` extra, ``kleidouchos[vault]``.
"""

import asyncio
import json
from collections.abc import AsyncIterator, Mapping
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Any
from urllib.parse import quote, urlsplit

import httpx

from kleidouchos import Config, KleidouchosError, Secret, register


class _Vault:
    def __init__(
        self,
        base: str,
        mount: str,
        method: str,
        role: str,
        token_file: str,
        login: str,
        client: httpx.AsyncClient | None,
    ) -> None:
        self._base = base
        self._mount = mount
        self._method = method
        self._role = role
        self._token_file = token_file
        self._login = login
        self._client = client
        self._token: str | None = None
        # Held while signing in, so reads whose token was refused share one sign-in.
        # A read cancelled mid-sign-in releases it and leaves the token as it was.
        self._signing_in = asyncio.Lock()

    async def get(self, name: str, *, fresh: bool) -> Secret:
        segments = name.split("/")
        # A dot or empty segment would let the name climb out of the mount once the URL is normalised.
        if any(s in ("", ".", "..") for s in segments):
            raise KleidouchosError("not_found", "no secret has that name")
        path = "/".join(quote(s, safe="") for s in segments)
        url = f"{self._base}/v1/{self._mount}/data/{path}"
        async with self._connection() as client:
            token = await self._session(client, None)
            response = await self._send(client, "GET", url, token)
            if response.status_code in (401, 403):
                token = await self._session(client, token)
                response = await self._send(client, "GET", url, token)
        match response.status_code:
            case 200:
                return _secret(response.content)
            case 404:
                raise KleidouchosError("not_found", "no secret has that name")
            case 401 | 403:
                raise KleidouchosError("denied", "the store refused the caller")
            case status:
                raise KleidouchosError(
                    "unavailable", f"the store answered with status {status}"
                )

    @asynccontextmanager
    async def _connection(self) -> AsyncIterator[httpx.AsyncClient]:
        if self._client is not None:
            yield self._client
            return
        # A client per read: a pooled connection is bound to its event loop, and a sync
        # caller runs each read with asyncio.run, in a new one. No time limit of its own:
        # open's, 10 seconds unless the caller sets one, bounds each read.
        async with httpx.AsyncClient(timeout=None, follow_redirects=True) as client:
            yield client

    async def _session(self, client: httpx.AsyncClient, refused: str | None) -> str:
        """The token to send: the current one, or a fresh sign-in's if there is none or it was refused."""
        async with self._signing_in:
            if self._token is None or self._token == refused:
                self._token = await self._sign_in(client)
            return self._token

    async def _sign_in(self, client: httpx.AsyncClient) -> str:
        try:
            read = await asyncio.to_thread(
                Path(self._token_file).read_text, errors="replace"
            )
        except OSError as err:
            raise KleidouchosError(
                "invalid_config", "cannot read the tokenFile"
            ) from err
        token = read.strip()
        if self._method == "kubernetes":
            url = f"{self._base}/v1/auth/{self._login}/login"
            response = await self._send(
                client, "POST", url, "", {"role": self._role, "jwt": token}
            )
            if response.status_code in (400, 401, 403):
                raise KleidouchosError("denied", "the store refused the sign-in")
            if response.status_code != 200:
                raise KleidouchosError(
                    "unavailable",
                    f"the store answered the sign-in with status {response.status_code}",
                )
            body = _json(response.content)
            auth = body.get("auth") if isinstance(body, dict) else None
            given = auth.get("client_token") if isinstance(auth, dict) else None
            if not isinstance(given, str) or given == "":
                raise KleidouchosError(
                    "unavailable", "the store's sign-in answer holds no token"
                )
            token = given
        if token == "":
            raise KleidouchosError("invalid_config", "the tokenFile is empty")
        return token

    async def _send(
        self,
        client: httpx.AsyncClient,
        method: str,
        url: str,
        token: str,
        payload: dict[str, str] | None = None,
    ) -> httpx.Response:
        headers = {"X-Vault-Token": token} if token else {}
        try:
            return await client.request(method, url, headers=headers, json=payload)
        except (
            httpx.HTTPError,
            UnicodeError,
        ):  # UnicodeError: a header that is not ASCII
            pass
        # Raised outside the handler so nothing is chained: httpx's errors carry the request, and its token.
        raise KleidouchosError("unavailable", "the store could not be reached")


def _json(body: bytes) -> object:
    try:
        return json.loads(body)
    except (ValueError, RecursionError):
        # Returned, not raised: the decoder's error holds the body, which may hold a secret.
        return None


def _secret(body: bytes) -> Secret:
    answer = _json(body)
    if not isinstance(answer, dict) or not isinstance(answer.get("data"), dict):
        raise KleidouchosError(
            "unavailable",
            "the store's answer is not what a key-value store version 2 gives",
        )
    fields = answer["data"].get("data")
    if fields is None:  # a deleted version
        raise KleidouchosError("not_found", "the secret has no current version")
    return Secret(
        json.dumps(fields, ensure_ascii=False, separators=(",", ":")).encode()
    )


def _text(config: Mapping[str, Any], key: str) -> str:
    value = config.get(key)
    if value is not None and not isinstance(value, str):
        raise KleidouchosError("invalid_config", f"vault: {key} must be a string")
    return value or ""


def _open(config: Config) -> _Vault:
    def bad(message: str) -> KleidouchosError:
        return KleidouchosError("invalid_config", f"vault: {message}")

    address = _text(config, "address")
    try:
        url = urlsplit(address)
        ok = url.scheme in ("http", "https") and bool(url.hostname)
    except ValueError:
        ok = False
    # A query or fragment, even an empty one, would swallow the path each read appends.
    if not ok or "?" in address or "#" in address:
        raise bad("address must be an http or https URL with no query or fragment")
    mount = _text(config, "mount").strip("/") or "secret"
    if not _plain(mount):
        raise bad("mount must have no empty, . or .. part, and no %, ? or #")
    auth = config.get("auth")
    if auth is None:
        auth = {}
    if not isinstance(auth, Mapping):
        raise bad("auth must be an object")
    method, role, token_file = (_text(auth, k) for k in ("method", "role", "tokenFile"))
    login = _text(auth, "path").strip("/") or "kubernetes"
    if not _plain(login):
        raise bad("auth.path must have no empty, . or .. part, and no %, ? or #")
    if method == "kubernetes" and not (role and token_file):
        raise bad("auth method kubernetes needs role and tokenFile")
    if method == "token" and not token_file:
        raise bad("auth method token needs tokenFile")
    if method not in ("kubernetes", "token"):
        raise bad("auth.method must be kubernetes or token")
    client = config.get("httpClient")
    if client is not None and not isinstance(client, httpx.AsyncClient):
        raise bad("httpClient must be an httpx.AsyncClient")
    base = address.rstrip("/")
    return _Vault(base, quote(mount), method, role, token_file, quote(login), client)


def _plain(path: str) -> bool:
    """Whether a mount names one place as written: no empty or dot part, and no ``%``, which
    another client could decode into one, nor a ``?`` or ``#``."""
    parts_ok = all(s not in ("", ".", "..") for s in path.split("/"))
    return parts_ok and not any(c in path for c in "%?#")


register("vault", _open)
register("openbao", _open)
