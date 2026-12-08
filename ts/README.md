# kleidouchos

Read secrets through one small interface, from the store your configuration names: HashiCorp Vault (and OpenBao), AWS Secrets Manager, a folder of files, or a store you register yourself.

```ts
import { open } from "kleidouchos";
import "kleidouchos/vault"; // registers the provider "vault", also named "openbao"

const store = open({
  provider: "vault",
  address: "https://vault.example:8200",
  auth: {
    method: "kubernetes",
    role: "myapp",
    tokenFile: "/var/run/secrets/vault/token",
  },
});

const { username, password } = (await store.get("myapp/db")).fields();
```

Each provider has its own import path: `kleidouchos/vault`, `kleidouchos/aws-secrets-manager` (needs `@aws-sdk/client-secrets-manager`), `kleidouchos/file` and `kleidouchos/memory`. ESM only, on Node 22 and newer and on Bun 1.4 and newer.

The specification, the other languages and the licence (MIT) are at <https://github.com/native-sherlock/kleidouchos>.
