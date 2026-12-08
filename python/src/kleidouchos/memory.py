"""The ``memory`` provider, for tests.

Config: ``values``, a mapping of names to ``str`` or ``bytes``. It is read live, so a test may change it.
"""

from collections.abc import Mapping

from kleidouchos import Config, KleidouchosError, Secret, register


class _Memory:
    def __init__(self, values: Mapping[str, str | bytes]) -> None:
        self._values = values

    async def get(self, name: str, *, fresh: bool) -> Secret:
        value = self._values.get(name)
        if value is None:
            raise KleidouchosError("not_found", "no secret has that name")
        return Secret(value.encode() if isinstance(value, str) else value)


def _open(config: Config) -> _Memory:
    values = config.get("values")
    if not isinstance(values, Mapping):
        raise KleidouchosError("invalid_config", "memory needs values")
    return _Memory(values)


register("memory", _open)
