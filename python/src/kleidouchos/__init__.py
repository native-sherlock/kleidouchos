"""Read secrets through one small interface, from the store your configuration names.

The behaviour follows the specification in the repository's ``docs/specification.md``.
"""

import asyncio
import builtins
import json
import time
from collections.abc import Callable, Mapping
from typing import Any, Literal, Protocol

__all__ = [
    "Config",
    "ErrorKind",
    "Factory",
    "KleidouchosError",
    "Provider",
    "Secret",
    "Store",
    "cached",
    "open",
    "register",
]

type ErrorKind = Literal[
    "not_found",
    "denied",
    "unavailable",
    "invalid_value",
    "unknown_provider",
    "invalid_config",
]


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
    """Reads secrets by name."""

    async def get(
        self, name: str, *, fresh: bool = False, timeout: float | None = None
    ) -> Secret:
        """Reads ``name``. ``fresh`` skips any cache; ``timeout``, in seconds, replaces the 10 a read gives up after."""
        ...


class Provider(Protocol):
    """What a factory returns. ``open`` adds the time limit and refuses an empty name first."""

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
        self, name: str, *, fresh: bool = False, timeout: float | None = None
    ) -> Secret:
        if name == "":
            raise KleidouchosError("not_found", "a secret's name is empty")
        async with asyncio.timeout(_DEFAULT_TIMEOUT if timeout is None else timeout):
            return await self._provider.get(name, fresh=fresh)


def cached(store: Store, ttl: float) -> Store:
    """Wraps a store so a read within ``ttl`` seconds of an earlier one is served from memory.

    ``fresh`` always passes through, and refreshes the entry. Errors are not kept.
    """
    return _Cached(store, ttl)


class _Cached:
    def __init__(self, store: Store, ttl: float) -> None:
        self._store = store
        self._ttl = ttl
        self._entries: dict[str, tuple[Secret, float]] = {}

    async def get(
        self, name: str, *, fresh: bool = False, timeout: float | None = None
    ) -> Secret:
        hit = self._entries.get(name)
        if not fresh and hit is not None and hit[1] > time.monotonic():
            return hit[0]
        secret = await self._store.get(name, fresh=fresh, timeout=timeout)
        self._entries[name] = (secret, time.monotonic() + self._ttl)
        return secret
