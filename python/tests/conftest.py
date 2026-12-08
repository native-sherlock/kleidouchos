import os

import boto3
import pytest
from types_boto3_secretsmanager import SecretsManagerClient


@pytest.fixture(scope="session")
def secrets_manager() -> SecretsManagerClient:
    """AWS Emulator, which scripts/test-python starts, reached through the SDK's own settings.

    Every aws-secrets-manager test asks for it, so none runs outside that environment, which holds no
    real AWS credentials.
    """
    if not os.environ.get("AWS_ENDPOINT_URL"):
        if os.environ.get("KLEIDOUCHOS_NO_DOCKER"):
            pytest.skip("KLEIDOUCHOS_NO_DOCKER is set")
        pytest.fail(
            "AWS_ENDPOINT_URL is not set: run scripts/test-python, which starts AWS Emulator"
        )
    # boto3 reads AWS_DEFAULT_REGION, not AWS_REGION, which the environment sets.
    return boto3.session.Session().client(
        "secretsmanager", region_name=os.environ.get("AWS_REGION")
    )
