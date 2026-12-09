"""The ``memory`` provider, for tests.

Config: ``values``, a mapping of names to ``str`` or ``bytes``; without it, an empty store. It is read
live, so a test may change it, and ``set`` and ``delete`` change it, so a test sees them; on a mapping
that cannot be changed, they are ``unsupported``.
"""

import builtins
from collections.abc import Mapping, MutableMapping

from kleidouchos import Config, KleidouchosError, Secret, register


class _Memory:
    def __init__(self, values: Mapping[str, str | bytes]) -> None:
        self._values = values

    async def get(self, name: str, *, fresh: bool) -> Secret:
        value = self._values.get(name)
        if value is None:
            raise KleidouchosError("not_found", "no secret has that name")
        return Secret(value.encode() if isinstance(value, str) else value)

    async def set(self, name: str, value: bytes) -> None:
        self._mutable()[name] = value

    async def delete(self, name: str) -> None:
        self._mutable().pop(name, None)

    async def list(self, prefix: str) -> builtins.list[str]:
        return builtins.list(self._values)

    def _mutable(self) -> MutableMapping[str, str | bytes]:
        if not isinstance(self._values, MutableMapping):
            raise KleidouchosError("unsupported", "memory: values cannot be changed")
        return self._values


def _open(config: Config) -> _Memory:
    values = config.get("values")
    if values is None:
        values = {}
    if not isinstance(values, Mapping):
        raise KleidouchosError("invalid_config", "memory: values must be a mapping")
    return _Memory(values)


register("memory", _open)
