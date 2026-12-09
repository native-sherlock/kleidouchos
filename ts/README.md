# kleidouchos

Read, write, delete and list secrets through one small interface, in the store your configuration names: HashiCorp Vault (and OpenBao), AWS Secrets Manager, a folder of files, or a store you register yourself.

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

// Fields, as here, or bytes, or a string.
await store.set("myapp/db", { username, password: newPassword });
await store.delete("myapp/old");
const names = await store.list("myapp/"); // every name that begins with "myapp/", sorted
```

A provider answers `unsupported` to a call it does not do: for now, `vault` and `aws-secrets-manager` only read.

Each provider has its own import path: `kleidouchos/vault`, `kleidouchos/aws-secrets-manager` (needs `@aws-sdk/client-secrets-manager`), `kleidouchos/file` and `kleidouchos/memory`. ESM only, on Node 22 and newer and on Bun 1.4 and newer.

The specification, the other languages and the licence (MIT) are at <https://github.com/native-sherlock/kleidouchos>.
