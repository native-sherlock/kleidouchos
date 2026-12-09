"""The ``memory`` provider, for tests.

Config: ``values``, a mapping of names to ``str`` or ``bytes``; without it, an empty store. It is read
live, so a test may change it, and ``set`` and ``delete`` change it, so a test sees them; on a mapping
that cannot be changed, they are ``unsupported``. ``previous`` is the value the last ``set`` replaced;
``delete`` drops it, and a change made to the mapping directly records none.
"""

import builtins
from collections.abc import Mapping, MutableMapping

from kleidouchos import Config, KleidouchosError, Secret, register


class _Memory:
    def __init__(self, values: Mapping[str, str | bytes]) -> None:
        self._values = values
        self._replaced: dict[str, str | bytes] = {}  # by set, for previous

    async def get(self, name: str, *, fresh: bool) -> Secret:
        return _secret(self._values.get(name))

    async def previous(self, name: str) -> Secret:
        return _secret(self._replaced.get(name))

    async def set(self, name: str, value: bytes) -> None:
        values = self._mutable()
        old = values.get(name)
        values[name] = value
        if old is None:
            self._replaced.pop(name, None)
        else:
            self._replaced[name] = old

    async def delete(self, name: str) -> None:
        self._mutable().pop(name, None)
        self._replaced.pop(name, None)

    async def list(self, prefix: str) -> builtins.list[str]:
        return builtins.list(self._values)

    def _mutable(self) -> MutableMapping[str, str | bytes]:
        if not isinstance(self._values, MutableMapping):
            raise KleidouchosError("unsupported", "memory: values cannot be changed")
        return self._values


def _secret(value: str | bytes | None) -> Secret:
    if value is None:
        raise KleidouchosError("not_found", "no secret has that name")
    return Secret(value.encode() if isinstance(value, str) else value)


def _open(config: Config) -> _Memory:
    values = config.get("values")
    if values is None:
        values = {}
    if not isinstance(values, Mapping):
        raise KleidouchosError("invalid_config", "memory: values must be a mapping")
    return _Memory(values)


register("memory", _open)
