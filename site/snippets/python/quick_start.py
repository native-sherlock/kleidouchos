import kleidouchos
import kleidouchos.vault


async def read_secret() -> dict[str, str]:
    store = kleidouchos.open({
        "provider": "vault",
        "address": "https://vault.example:8200",
        "auth": {"method": "kubernetes", "role": "myapp", "tokenFile": "/var/run/secrets/vault/token"},
    })
    return (await store.get("myapp/db")).fields()
