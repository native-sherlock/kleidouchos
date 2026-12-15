<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo/kleidouchos-on-dark.svg">
    <img alt="kleidouchos" src="assets/logo/kleidouchos-on-light.svg" width="360">
  </picture>
</p>

<p align="center"><strong>One small interface for your secrets, whichever store holds them.</strong></p>

<p align="center">
  <a href="https://github.com/native-sherlock/kleidouchos/actions/workflows/release.yml"><img alt="Release" src="https://github.com/native-sherlock/kleidouchos/actions/workflows/release.yml/badge.svg"></a>
  <a href="https://www.npmjs.com/package/kleidouchos"><img alt="npm" src="https://img.shields.io/npm/v/kleidouchos.svg"></a>
  <a href="https://pkg.go.dev/github.com/native-sherlock/kleidouchos/go"><img alt="Go Reference" src="https://pkg.go.dev/badge/github.com/native-sherlock/kleidouchos/go.svg"></a>
  <a href="https://crates.io/crates/kleidouchos"><img alt="crates.io" src="https://img.shields.io/crates/v/kleidouchos.svg"></a>
  <a href="https://docs.rs/kleidouchos"><img alt="docs.rs" src="https://docs.rs/kleidouchos/badge.svg"></a>
  <a href="https://pypi.org/project/kleidouchos/"><img alt="PyPI" src="https://img.shields.io/pypi/v/kleidouchos.svg"></a>
  <a href="https://www.nuget.org/packages/Kleidouchos"><img alt="NuGet" src="https://img.shields.io/nuget/v/Kleidouchos.svg"></a>
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-blue.svg"></a>
</p>

Your code asks for a secret by name. Plain configuration says which store to ask. Moving from one store to another changes the configuration, not the code.

- **Stores:** HashiCorp Vault and OpenBao, AWS Secrets Manager, a folder of files, and an in-memory store for tests. Another store is one provider away.
- **TypeScript, Go, Rust, Python and .NET**, built to one [specification](docs/specification.md) and tested against the same [conformance cases](conformance/).
- **No dependency you do not use.** Each provider is its own import path, Go module, Rust feature, Python extra or NuGet package, so the Vault provider never pulls in the AWS SDK.
- **Reads, writes, deletes and lists**, reads the previous value during a rotation and watches for changes, with typed errors you can tell apart without reading messages, and no secret value or token in any error or log line. A provider of your own answers `unsupported` to a call it does not do.

## Install

```sh
# TypeScript
bun add kleidouchos        # or: npm install kleidouchos

# Go
go get github.com/native-sherlock/kleidouchos/go
go get github.com/native-sherlock/kleidouchos/go/aws-secrets-manager   # only for AWS Secrets Manager

# Rust
cargo add kleidouchos --features vault   # features: vault, aws-secrets-manager

# Python
uv add 'kleidouchos[vault]'              # or: pip install; extras: vault, aws

# .NET
dotnet add package Kleidouchos
dotnet add package Kleidouchos.AwsSecretsManager   # only for AWS Secrets Manager
```

TypeScript is ESM only, on Node 22 and newer and on Bun 1.4 and newer. Go is 1.26 and newer. Rust is 1.88 and newer, on tokio; its two features need a C compiler to build (rustls with aws-lc-rs). Python is 3.12 and newer, on asyncio. .NET is 10 and newer; `Kleidouchos` needs nothing beyond the runtime.

## Quick start

An app reads its database login, `myapp/db`, from Vault, signing in with its Kubernetes service account.

**TypeScript**

```ts
import { open } from "kleidouchos";
import "kleidouchos/vault"; // registers the provider "vault", also named "openbao"

const store = open({
  provider: "vault",
  address: "https://vault.example:8200",
  auth: { method: "kubernetes", role: "myapp", tokenFile: "/var/run/secrets/vault/token" },
});

const { username, password } = (await store.get("myapp/db")).fields();
```

**Go**

```go
import (
	"context"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	_ "github.com/native-sherlock/kleidouchos/go/vault" // registers "vault" and "openbao"
)

store, err := kleidouchos.Open(ctx, kleidouchos.Config{
	"provider": "vault",
	"address":  "https://vault.example:8200",
	"auth": map[string]any{
		"method": "kubernetes", "role": "myapp", "tokenFile": "/var/run/secrets/vault/token",
	},
})
secret, err := store.Get(ctx, "myapp/db", nil)
fields, err := secret.Fields() // map[string]string
```

**Rust**, with the feature `vault`

```rust
use kleidouchos::{Config, GetOptions, open};
use serde_json::json;

let store = open(Config::new(json!({
    "provider": "vault",
    "address": "https://vault.example:8200",
    "auth": { "method": "kubernetes", "role": "myapp", "tokenFile": "/var/run/secrets/vault/token" },
})))?;
let fields = store.get("myapp/db", GetOptions::default()).await?.fields()?; // HashMap<String, String>
```

**Python**, with the extra `vault`

```python
import kleidouchos
import kleidouchos.vault  # registers the provider "vault", also named "openbao"

store = kleidouchos.open({
    "provider": "vault",
    "address": "https://vault.example:8200",
    "auth": {"method": "kubernetes", "role": "myapp", "tokenFile": "/var/run/secrets/vault/token"},
})
fields = (await store.get("myapp/db")).fields()  # dict[str, str]
```

**.NET**

```csharp
using System.Text.Json.Nodes;
using Kleidouchos;

var store = SecretStore.Open(new Config(new JsonObject
{
    ["provider"] = "vault", // also "openbao"
    ["address"] = "https://vault.example:8200",
    ["auth"] = new JsonObject { ["method"] = "kubernetes", ["role"] = "myapp", ["tokenFile"] = "/var/run/secrets/vault/token" },
}));
var fields = (await store.GetAsync("myapp/db")).Fields(); // IReadOnlyDictionary<string, string>
```

### Writing, deleting and listing

```ts
await store.set("myapp/db", { username: "app", password }); // fields; or bytes, or a string
await store.delete("myapp/old");
const names = await store.list("myapp/"); // every name that begins with "myapp/", sorted
```

Go, Rust, Python and .NET have the same calls: see [Writing, deleting and listing](docs/specification.md#writing-deleting-and-listing).

### Rotating

A writer rotates a secret with `set`. A reader whose login fails with the new value can try the one before it, on the stores that keep it (Vault, OpenBao, AWS and `memory`):

```ts
const previous = await store.get("myapp/db", { version: "previous" });
```

A reader can also follow the secret, to pick up a new value without waiting for a failed login:

```ts
import { watch } from "kleidouchos";

for await (const secret of watch(store, "myapp/db", { intervalMs: 60_000 })) {
  if (secret) reconnect(secret.fields()); // null while the secret is missing
}
```

`watch` reads the secret once per interval, so on AWS, where each read is a billed call, one watch at the default 60 seconds is about 43,200 calls a month.

### Changing the store

The configuration is plain data (a JSON object), so it can come from environment variables, a file or a service. The code above stays as it is:

```ts
{ provider: "vault", address: "https://openbao.example:8200", auth: { /* ... */ } } // OpenBao
{ provider: "aws-secrets-manager", region: "eu-west-1" }                             // AWS
{ provider: "file", dir: "./secrets" }                                               // development: ./secrets/myapp/db
```

## Providers

| `provider` | Store | Main settings |
|---|---|---|
| `vault` (also `openbao`) | HashiCorp Vault and OpenBao, key-value store version 2 | `address`, `mount`, `auth` (`kubernetes` or `token`) |
| `aws-secrets-manager` | AWS Secrets Manager | `region`; credentials from the AWS SDK's own chain |
| `file` | One file per secret under a directory | `dir` |
| `memory` | A map in the process, for tests | `values`, the map, in code |

Each provider's settings, sign-in and behaviour are in the [specification](docs/specification.md#providers). In .NET, `vault`, `file` and `memory` are built in, and `AwsSecretsManager.Register()` adds `aws-secrets-manager`. Your own store is added with `register(id, factory)`.

## Errors

Every error is one of `not_found`, `denied`, `unavailable`, `invalid_value`, `unsupported`, `unknown_provider` or `invalid_config`, so a caller can tell them apart without reading messages. See [Errors](docs/specification.md#errors).

## Documentation

- [Usage guide](https://native-sherlock.github.io/kleidouchos/): task-focused guides for installing and using kleidouchos.
- [Specification](docs/specification.md): reading, writing, errors, configuration and every provider.
- [Conformance cases](conformance/README.md): the data every language runs.
- [Changelog](CHANGELOG.md): what each release changed, and how to upgrade.

## Development

Needs Bun 1.4 or newer, Node 22 or newer, Go 1.26 or newer, Rust 1.100 or newer, uv (which fetches Python 3.15 and 3.12), the .NET 10 SDK, and Docker, with `curl` and `openssl`. The tests run each provider against its real store: Vault and OpenBao, and AWS Emulator.

```sh
scripts/test-all     # lint, then every language, the documentation samples and the site
```

A change to behaviour starts with a conformance case or a failing test. See [AGENTS.md](AGENTS.md) for how work is done here.

## Licence

[MIT](LICENSE)

---

*Kleidouchos* (κλειδοῦχος, "key-holder") is an epithet of Hecate, keeper of keys.
