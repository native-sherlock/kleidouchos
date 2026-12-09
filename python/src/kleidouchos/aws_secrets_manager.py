"""The ``aws-secrets-manager`` provider: AWS Secrets Manager, through boto3.

Config: ``region``, optional; by default ``AWS_REGION``, then boto3's own. Everything else, such as
``AWS_ENDPOINT_URL``, ``AWS_CA_BUNDLE`` and the credentials, comes from boto3's own settings and its
default credential chain, but for its timeouts and retries (below). A name is read with
``GetSecretValue``; its ``SecretString``, or else its ``SecretBinary``, is the secret's bytes.

Needs the ``aws`` extra, ``kleidouchos[aws]``.
"""

import asyncio
import logging
import os
import threading
from concurrent.futures import ThreadPoolExecutor
from typing import TYPE_CHECKING

import boto3
import botocore.config
from botocore.exceptions import BotoCoreError, ClientError

from kleidouchos import Config, KleidouchosError, Secret, register

if TYPE_CHECKING:
    from types_boto3_secretsmanager import SecretsManagerClient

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

# boto3 blocks, so each read runs in a thread of the store's own pool. Not asyncio's default
# executor: asyncio.run waits for its threads, so a sync caller would wait out a read that had
# already timed out. open's limit stops a read; botocore's only end the thread behind it, a
# second after the default 10, in one attempt, since a retry would outlive the read.
_THREADS = "kleidouchos-aws-secrets-manager"
_SETTINGS = botocore.config.Config(
    connect_timeout=11, read_timeout=11, retries={"total_max_attempts": 1}
)

# Tests point the provider at a stand-in store; otherwise boto3's own settings name the endpoint.
_endpoint_url: str | None = None


def _not_a_read(record: logging.LogRecord) -> bool:
    return not threading.current_thread().name.startswith(_THREADS)


# At debug level these log a read's answer, which holds the secret, and its signed headers.
for _logger in ("botocore.auth", "botocore.endpoint", "botocore.parsers"):
    logging.getLogger(_logger).addFilter(_not_a_read)


class _SecretsManager:
    def __init__(self, region: str | None) -> None:
        self._region = region
        self._client: SecretsManagerClient | None = None
        self._making = threading.Lock()
        self._pool = ThreadPoolExecutor(thread_name_prefix=_THREADS)

    def _connect(self) -> "SecretsManagerClient":
        # Made by the first read, in the pool: botocore looks up credentials when it makes a
        # client, which can be a network call, and open must not block its caller's loop.
        with self._making:
            if self._client is None:
                self._client = boto3.session.Session().client(
                    "secretsmanager",
                    region_name=self._region,
                    endpoint_url=_endpoint_url,
                    config=_SETTINGS,
                )
            return self._client

    async def get(self, name: str, *, fresh: bool) -> Secret:
        loop = asyncio.get_running_loop()
        return await loop.run_in_executor(self._pool, self._read, name)

    def _read(self, name: str) -> Secret:
        try:
            client = self._connect()
        except (BotoCoreError, ValueError) as err:
            failure = type(err).__name__
            client = None
        if client is None:
            raise KleidouchosError(
                "invalid_config",
                f"aws-secrets-manager: the AWS settings cannot be loaded ({failure})",
            )
        try:
            out = client.get_secret_value(SecretId=name)
        except ClientError as err:
            error = _error(err.response.get("Error", {}).get("Code", ""))
        except BotoCoreError as err:
            error = KleidouchosError(
                "unavailable", f"the store could not be read ({type(err).__name__})"
            )
        else:
            if "SecretString" in out:
                return Secret(out["SecretString"].encode())
            return Secret(out.get("SecretBinary", b""))
        # Raised outside the handler so nothing is chained: botocore's errors carry the store's answer.
        raise error


def _error(code: str) -> KleidouchosError:
    if code in _NOT_FOUND:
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
