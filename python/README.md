# kleidouchos

Read, write, delete and list secrets through one small interface, in the store your configuration names: HashiCorp Vault (and OpenBao), AWS Secrets Manager, a folder of files, or a store you register yourself.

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

# Fields, as here, or bytes, or a str.
await store.set("myapp/db", {"username": "app", "password": password})
await store.delete("myapp/old")
names = await store.list("myapp/")  # every name that begins with "myapp/", sorted
```

A provider answers `unsupported` to a call it does not do: for now, `vault` and `aws-secrets-manager` only read.

Each provider is its own module: `kleidouchos.vault` (the `vault` extra), `kleidouchos.aws_secrets_manager` (the `aws` extra), `kleidouchos.file` and `kleidouchos.memory`. Async, on asyncio: a synchronous caller runs a read with `asyncio.run`. Python 3.12 and newer, typed.

The specification, the other languages and the licence (MIT) are at <https://github.com/native-sherlock/kleidouchos>.
