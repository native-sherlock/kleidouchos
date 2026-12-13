"""Read, write, delete and list secrets through one small interface, in the store your configuration names.

The behaviour follows the specification in the repository's ``docs/specification.md``.
"""

import asyncio
import builtins
import json
import time
from collections.abc import AsyncGenerator, Awaitable, Callable, Mapping
from typing import Any, Literal, Protocol

__all__ = [
    "Config",
    "ErrorKind",
    "Factory",
    "KleidouchosError",
    "Provider",
    "Secret",
    "Store",
    "Version",
    "cached",
    "open",
    "register",
    "watch",
]

type ErrorKind = Literal[
    "not_found",
    "denied",
    "unavailable",
    "invalid_value",
    "unsupported",
    "unknown_provider",
    "invalid_config",
]

type Version = Literal["current", "previous"]
"""Which value ``get`` reads: the current one, or the one before the secret's last change."""


class KleidouchosError(Exception):
    """Every failure kleidouchos reports. Its message never holds a secret's value or a token."""

    def __init__(self, kind: ErrorKind, message: str) -> None:
        super().__init__(f"{kind}: {message}")
        self.kind = kind


class Secret:
    """A value read from a store. Its repr shows no value."""

    __slots__ = ("_value",)

    def __init__(self, value: builtins.bytes) -> None:
        self._value = value

    def bytes(self) -> builtins.bytes:
        """The value as stored."""
        return self._value

    def fields(self) -> dict[str, str]:
        """The value as a map of strings; anything but a JSON object of strings is ``invalid_value``."""
        fields = _object_of_strings(self._value)
        if fields is None:
            raise KleidouchosError(
                "invalid_value", "the value is not a JSON object of strings"
            ) from None
        return fields

    def __repr__(self) -> str:
        return "Secret(redacted)"


def _object_of_strings(value: builtins.bytes) -> dict[str, str] | None:
    try:
        # Strict UTF-8 first: json.loads on bytes would also guess UTF-16 and UTF-32.
        parsed = json.loads(value.decode())
    except (ValueError, RecursionError):
        # Returned, not raised: the decoder's error holds the value, and would be chained.
        return None
    if isinstance(parsed, dict) and all(isinstance(v, str) for v in parsed.values()):
        return parsed
    return None


class Store(Protocol):
    """Reads, writes, deletes and lists secrets by name.

    Each call's ``timeout``, in seconds, replaces the 10 it gives up after.
    """

    async def get(
        self,
        name: str,
        *,
        fresh: bool = False,
        version: Version = "current",
        timeout: float | None = None,
    ) -> Secret:
        """Reads ``name``. ``fresh`` skips any cache. ``version="previous"`` reads the value before its
        last change, from the store, never a cache; ``not_found`` if the store holds none."""
        ...

    async def set(
        self,
        name: str,
        value: bytes | str | Mapping[str, str],
        *,
        timeout: float | None = None,
    ) -> None:
        """Stores ``value`` under ``name``: bytes as given, a ``str`` as its UTF-8, a mapping as fields, its JSON object."""
        ...

    async def delete(self, name: str, *, timeout: float | None = None) -> None:
        """Removes ``name``. A name the store does not hold is not an error."""
        ...

    async def list(
        self, prefix: str = "", *, timeout: float | None = None
    ) -> builtins.list[str]:
        """Every name that begins with ``prefix``, sorted by their UTF-8 bytes."""
        ...


class Provider(Protocol):
    """What a factory returns. ``open`` adds the time limit and refuses an empty name first.

    Only ``get`` is required. A provider may also have ``async def set(self, name: str, value: bytes)``,
    ``async def delete(self, name: str)``, ``async def list(self, prefix: str) -> list[str]`` and
    ``async def previous(self, name: str) -> Secret``, which ``get`` with ``version="previous"`` calls; a
    call it lacks is ``unsupported``. Its ``list`` may return names outside the prefix, in any order: ``open``'s
    store keeps those that begin with it, and sorts them.
    """

    async def get(self, name: str, *, fresh: bool) -> Secret: ...


type Config = Mapping[str, Any]
"""Plain data: ``provider`` picks the provider, the rest is the provider's own."""

type Factory = Callable[[Config], Provider]

_providers: dict[str, Factory] = {}

_DEFAULT_TIMEOUT = 10.0


def register(id: str, factory: Factory) -> None:
    """Adds a provider, so another store can be supported without changing kleidouchos."""
    _providers[id] = factory


def open(config: Config) -> Store:
    """Builds the store the configuration's ``provider`` names."""
    id = config.get("provider")
    if not isinstance(id, str) or id == "":
        raise KleidouchosError("invalid_config", "provider is missing")
    factory = _providers.get(id)
    if factory is None:
        raise KleidouchosError(
            "unknown_provider", f"no provider is registered as {id!r}"
        )
    return _Limited(factory(config))


class _Limited:
    def __init__(self, provider: Provider) -> None:
        self._provider = provider

    async def get(
        self,
        name: str,
        *,
        fresh: bool = False,
        version: Version = "current",
        timeout: float | None = None,
    ) -> Secret:
        _named(name)
        if version not in ("current", "previous"):
            raise KleidouchosError("unsupported", "version must be current or previous")
        async with _limit(timeout):
            if version == "current":
                return await self._provider.get(name, fresh=fresh)
            # Its own call, never get's: a provider written before previous existed answers unsupported.
            secret: Secret = await _call(self._provider, "previous")(name)
            return secret

    async def set(
        self,
        name: str,
        value: bytes | str | Mapping[str, str],
        *,
        timeout: float | None = None,
    ) -> None:
        _named(name)
        async with _limit(timeout):
            await _call(self._provider, "set")(name, _encode(value))

    async def delete(self, name: str, *, timeout: float | None = None) -> None:
        _named(name)
        async with _limit(timeout):
            await _call(self._provider, "delete")(name)

    async def list(
        self, prefix: str = "", *, timeout: float | None = None
    ) -> builtins.list[str]:
        async with _limit(timeout):
            names: builtins.list[str] = await _call(self._provider, "list")(prefix)
        # Code-point order is UTF-8 byte order.
        return sorted(name for name in names if name.startswith(prefix))


def _named(name: str) -> None:
    if name == "":
        raise KleidouchosError("not_found", "a secret's name is empty")


def _limit(timeout: float | None) -> asyncio.Timeout:
    return asyncio.timeout(_DEFAULT_TIMEOUT if timeout is None else timeout)


def _call(target: object, name: str) -> Callable[..., Awaitable[Any]]:
    """The call ``name`` of a provider or store, which one written for reading only lacks."""
    call: Callable[..., Awaitable[Any]] | None = getattr(target, name, None)
    if call is None:
        raise KleidouchosError("unsupported", f"the store does not do {name}")
    return call


def _encode(value: bytes | str | Mapping[str, str]) -> bytes:
    if isinstance(value, bytes):
        return value
    text = (
        value
        if isinstance(value, str)
        else json.dumps(dict(value), ensure_ascii=False, separators=(",", ":"))
    )
    try:
        return text.encode()
    except UnicodeEncodeError:
        pass  # raised below, not here, where the encoder's error, which holds the value, would be chained
    raise KleidouchosError("invalid_value", "the value is not valid text")


def cached(store: Store, ttl: float) -> Store:
    """Wraps a store so a read within ``ttl`` seconds of an earlier one is served from memory.

    ``fresh`` always passes through, and refreshes the entry. Errors are not kept. ``set`` and ``delete``
    pass through and drop the name, so a process reads back what it wrote; ``list`` and a read of
    ``version="previous"`` pass through, and leave the cache as it was.
    """
    return _Cached(store, ttl)


class _Cached:
    def __init__(self, store: Store, ttl: float) -> None:
        self._store = store
        self._ttl = ttl
        self._entries: dict[str, tuple[Secret, float]] = {}
        # Each set and delete counts one, so a read that one overtook keeps nothing.
        self._changes = 0

    async def get(
        self,
        name: str,
        *,
        fresh: bool = False,
        version: Version = "current",
        timeout: float | None = None,
    ) -> Secret:
        if version != "current":
            return await self._store.get(name, version=version, timeout=timeout)
        hit = self._entries.get(name)
        if not fresh and hit is not None and hit[1] > time.monotonic():
            return hit[0]
        changes = self._changes
        secret = await self._store.get(name, fresh=fresh, timeout=timeout)
        if self._changes == changes:
            self._entries[name] = (secret, time.monotonic() + self._ttl)
        return secret

    async def set(
        self,
        name: str,
        value: bytes | str | Mapping[str, str],
        *,
        timeout: float | None = None,
    ) -> None:
        try:
            await _call(self._store, "set")(name, value, timeout=timeout)
        finally:
            self._entries.pop(name, None)
            self._changes += 1

    async def delete(self, name: str, *, timeout: float | None = None) -> None:
        try:
            await _call(self._store, "delete")(name, timeout=timeout)
        finally:
            self._entries.pop(name, None)
            self._changes += 1

    async def list(
        self, prefix: str = "", *, timeout: float | None = None
    ) -> builtins.list[str]:
        names: builtins.list[str] = await _call(self._store, "list")(
            prefix, timeout=timeout
        )
        return names


async def watch(
    store: Store, name: str, interval: float = 60.0
) -> AsyncGenerator[Secret | None, None]:
    """Reads ``name`` at once, then ``interval`` seconds after each read ends, always ``fresh``.

    Gives the current value first, then each value whose bytes differ from the last one given, and
    ``None``, once, while the store holds no secret of that name. A read that is ``unavailable`` or
    reaches its time limit gives nothing; any other error is raised, and ends the watch. An
    ``interval`` of zero or less means 60. Leaving the loop (``aclose()``), or cancelling its task,
    stops it.
    """
    if interval <= 0:
        interval = 60.0
    loop = asyncio.get_running_loop()
    due = loop.time()
    # The last outcome given: a value's bytes, or None for not_found; before the first, equal to none.
    last: object = object()
    while True:
        await asyncio.sleep(due - loop.time())
        try:
            secret: Secret | None = await store.get(name, fresh=True)
        except KleidouchosError as err:
            if err.kind == "unavailable":
                continue
            if err.kind != "not_found":
                raise
            secret = None
        except TimeoutError:
            continue
        finally:
            due = loop.time() + interval
        outcome = None if secret is None else secret.bytes()
        if outcome != last:
            last = outcome
            yield secret
