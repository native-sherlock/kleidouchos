# kleidouchos

Read secrets through one small interface, from the store your configuration names: HashiCorp Vault (and OpenBao), AWS Secrets Manager, a folder of files, or a store you register yourself.

```sh
uv add 'kleidouchos[vault]'    # or: pip install 'kleidouchos[vault]'
```

```python
import kleidouchos
import kleidouchos.vault  # registers the provider "vault", also named "openbao"

store = kleidouchos.open(
    {
        "provider": "vault",
        "address": "https://vault.example:8200",
        "auth": {
            "method": "kubernetes",
            "role": "myapp",
            "tokenFile": "/var/run/secrets/vault/token",
        },
    }
)

db = (await store.get("myapp/db")).fields()
```

Each provider is its own module: `kleidouchos.vault` (the `vault` extra), `kleidouchos.aws_secrets_manager` (the `aws` extra), `kleidouchos.file` and `kleidouchos.memory`. Async, on asyncio: a synchronous caller runs a read with `asyncio.run`. Python 3.15 and newer, typed.

The specification, the other languages and the licence (MIT) are at <https://github.com/native-sherlock/kleidouchos>.
