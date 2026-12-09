"""The ``aws-secrets-manager`` provider: AWS Secrets Manager, through boto3.

Config: ``region``, optional; by default ``AWS_REGION``, then boto3's own. Everything else, such as
``AWS_ENDPOINT_URL``, ``AWS_CA_BUNDLE`` and the credentials, comes from boto3's own settings and its
default credential chain, but for its timeouts and retries (below). A name is read with
``GetSecretValue``; its ``SecretString``, or else its ``SecretBinary``, is the secret's bytes, and
``previous`` reads the version staged ``AWSPREVIOUS`` the same way. ``set``
calls ``PutSecretValue``, and ``CreateSecret`` when the secret is missing, or ``RestoreSecret`` first
when it awaits deletion; ``delete`` calls ``DeleteSecret`` with AWS's default recovery window;
``list`` follows every page of ``ListSecrets`` with the ``name`` filter.

Needs the ``aws`` extra, ``kleidouchos[aws]``.
"""

import asyncio
import builtins
import logging
import os
import re
import threading
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from typing import TYPE_CHECKING, Any

import boto3
import botocore.config
from botocore.exceptions import BotoCoreError, ClientError

from kleidouchos import Config, KleidouchosError, Secret, register

if TYPE_CHECKING:
    from types_boto3_secretsmanager import SecretsManagerClient
    from types_boto3_secretsmanager.type_defs import FilterTypeDef

# A name the store does not accept, or a secret scheduled for deletion (InvalidRequestException).
_NOT_FOUND = frozenset(
    {
        "ResourceNotFoundException",
        "InvalidParameterException",
        "ValidationException",
        "InvalidRequestException",
    }
)
_DENIED = frozenset(
    {
        "AccessDeniedException",
        "UnrecognizedClientException",
        "InvalidSignatureException",
        "ExpiredTokenException",
        "InvalidClientTokenId",
    }
)

_LIMIT = 65_536  # the most bytes AWS holds in one secret's value
# Every prefix of an AWS name, which is at most 512 characters; AWS would refuse a longer filter,
# and checking first also keeps a leading ! from negating it.
_NAMEABLE = re.compile(r"[A-Za-z0-9/_+=.@-]{0,512}")

# boto3 blocks, so each call runs in a thread of the store's own pool. Not asyncio's default
# executor: asyncio.run waits for its threads, so a sync caller would wait out a call that had
# already timed out. open's limit stops a call; botocore's only end the thread behind it, a
# second after the default 10, in one attempt, since a retry would outlive the call.
_THREADS = "kleidouchos-aws-secrets-manager"
_SETTINGS = botocore.config.Config(
    connect_timeout=11, read_timeout=11, retries={"total_max_attempts": 1}
)

# Tests point the provider at a stand-in store; otherwise boto3's own settings name the endpoint.
_endpoint_url: str | None = None


def _not_in_the_pool(record: logging.LogRecord) -> bool:
    return not threading.current_thread().name.startswith(_THREADS)


# At debug level these log each call's request and answer, which hold the secret, and its signed headers.
for _logger in ("botocore.auth", "botocore.endpoint", "botocore.parsers"):
    logging.getLogger(_logger).addFilter(_not_in_the_pool)


class _SecretsManager:
    def __init__(self, region: str | None) -> None:
        self._region = region
        self._client: SecretsManagerClient | None = None
        self._making = threading.Lock()
        self._pool = ThreadPoolExecutor(thread_name_prefix=_THREADS)

    def _connect(self) -> "SecretsManagerClient":
        # Made by the first call, in the pool: botocore looks up credentials when it makes a
        # client, which can be a network call, and open must not block its caller's loop.
        with self._making:
            if self._client is not None:
                return self._client
            try:
                self._client = boto3.session.Session().client(
                    "secretsmanager",
                    region_name=self._region,
                    endpoint_url=_endpoint_url,
                    config=_SETTINGS,
                )
                return self._client
            except (BotoCoreError, ValueError) as err:
                failure = type(err).__name__
        raise KleidouchosError(
            "invalid_config",
            f"aws-secrets-manager: the AWS settings cannot be loaded ({failure})",
        )

    async def get(self, name: str, *, fresh: bool) -> Secret:
        loop = asyncio.get_running_loop()
        return await loop.run_in_executor(self._pool, self._read, name)

    async def previous(self, name: str) -> Secret:
        loop = asyncio.get_running_loop()
        return await loop.run_in_executor(self._pool, self._read, name, "AWSPREVIOUS")

    async def set(self, name: str, value: bytes) -> None:
        if len(value) > _LIMIT:
            raise KleidouchosError(
                "invalid_value", "the value is over 65,536 bytes, AWS's limit"
            )
        loop = asyncio.get_running_loop()
        await loop.run_in_executor(self._pool, self._write, name, value)

    async def delete(self, name: str) -> None:
        loop = asyncio.get_running_loop()
        await loop.run_in_executor(self._pool, self._delete, name)

    async def list(self, prefix: str) -> builtins.list[str]:
        if not _NAMEABLE.fullmatch(prefix):
            return []
        loop = asyncio.get_running_loop()
        return await loop.run_in_executor(self._pool, self._names, prefix)

    def _read(self, name: str, stage: str | None = None) -> Secret:
        # Without a stage, AWS reads AWSCURRENT.
        staged = {"VersionStage": stage} if stage else {}
        out, code = _ask(self._connect().get_secret_value, SecretId=name, **staged)
        if out is None:
            raise _error(code)
        if "SecretString" in out:
            return Secret(out["SecretString"].encode())
        return Secret(out.get("SecretBinary", b""))

    def _write(self, name: str, value: bytes) -> None:
        client = self._connect()
        try:
            secret: dict[str, Any] = {"SecretString": value.decode()}
        except UnicodeDecodeError:
            secret = {"SecretBinary": value}
        _, code = _ask(client.put_secret_value, SecretId=name, **secret)
        if code == "ResourceNotFoundException":
            _, code = _ask(client.create_secret, Name=name, **secret)
            if code == "ResourceExistsException":  # a concurrent set created it first
                _, code = _ask(client.put_secret_value, SecretId=name, **secret)
        elif code == "InvalidRequestException" and _awaits_deletion(client, name):
            _, code = _ask(client.restore_secret, SecretId=name)
            if not code:
                _, code = _ask(client.put_secret_value, SecretId=name, **secret)
        if code:
            raise _error(code, writing=True)

    def _delete(self, name: str) -> None:
        client = self._connect()
        _, code = _ask(client.delete_secret, SecretId=name)
        if code == "ResourceNotFoundException":  # already gone
            return
        # AWS refuses to delete a secret already awaiting deletion; AWS Emulator does not.
        if code == "InvalidRequestException" and _awaits_deletion(client, name):
            return
        if code:
            raise _error(code, writing=True)

    def _names(self, prefix: str) -> builtins.list[str]:
        client = self._connect()
        filters: builtins.list[FilterTypeDef] = (
            [{"Key": "name", "Values": [prefix]}] if prefix else []
        )

        def every_page() -> builtins.list[str]:
            # 100, AWS's largest page; AWS Emulator answers in one page unless asked.
            pages = client.get_paginator("list_secrets").paginate(
                Filters=filters, PaginationConfig={"PageSize": 100}
            )
            return [s["Name"] for page in pages for s in page.get("SecretList", [])]

        names, code = _ask(every_page)
        if names is None:
            raise _error(code)
        return names


def _ask[**P, R](
    call: Callable[P, R], *args: P.args, **kwargs: P.kwargs
) -> tuple[R | None, str]:
    """The call's answer and no code, or None and the code of the error the store answered with."""
    try:
        return call(*args, **kwargs), ""
    except ClientError as err:
        return None, err.response.get("Error", {}).get("Code", "")
    except BotoCoreError as err:
        failure = type(err).__name__
    # Raised outside the handler so nothing is chained: botocore's errors carry the request.
    raise KleidouchosError("unavailable", f"the store could not be reached ({failure})")


def _awaits_deletion(client: "SecretsManagerClient", name: str) -> bool:
    out, _ = _ask(client.describe_secret, SecretId=name)
    return out is not None and "DeletedDate" in out


def _error(code: str, *, writing: bool = False) -> KleidouchosError:
    # set and delete have already dealt with a secret awaiting deletion: if InvalidRequestException
    # stands, the secret exists and the store refused for a reason of its own.
    if code in _NOT_FOUND and not (writing and code == "InvalidRequestException"):
        return KleidouchosError("not_found", "no secret has that name")
    if code in _DENIED:
        return KleidouchosError("denied", f"the store refused the caller ({code})")
    return KleidouchosError("unavailable", f"the store answered with {code}")


def _open(config: Config) -> _SecretsManager:
    region = config.get("region")
    if region is not None and not isinstance(region, str):
        raise KleidouchosError(
            "invalid_config", "aws-secrets-manager: region must be a string"
        )
    # boto3 reads AWS_DEFAULT_REGION and the profile's region, but not AWS_REGION,
    # which the other SDKs read first.
    return _SecretsManager(region or os.environ.get("AWS_REGION") or None)


register("aws-secrets-manager", _open)
