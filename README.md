<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo/kleidouchos-on-dark.svg">
    <img alt="kleidouchos" src="assets/logo/kleidouchos-on-light.svg" width="360">
  </picture>
</p>

<p align="center"><strong>One small interface for reading secrets, whichever store holds them.</strong></p>

<p align="center">
  <a href="https://github.com/native-sherlock/kleidouchos/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/native-sherlock/kleidouchos/actions/workflows/ci.yml/badge.svg"></a>
  <a href="https://www.npmjs.com/package/kleidouchos"><img alt="npm" src="https://img.shields.io/npm/v/kleidouchos.svg"></a>
  <a href="https://pkg.go.dev/github.com/native-sherlock/kleidouchos/go"><img alt="Go Reference" src="https://pkg.go.dev/badge/github.com/native-sherlock/kleidouchos/go.svg"></a>
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-blue.svg"></a>
</p>

Your code asks for a secret by name. Plain configuration says which store to ask. Moving from one store to another changes the configuration, not the code.

- **Stores:** HashiCorp Vault and OpenBao, AWS Secrets Manager, a folder of files, and an in-memory store for tests. Another store is one provider away.
- **TypeScript and Go**, built to one [specification](docs/specification.md) and tested against the same [conformance cases](conformance/).
- **No dependency you do not use.** Each provider is its own import path (or Go module), so the Vault provider never pulls in the AWS SDK.
- **Reads only**, with typed errors you can tell apart without reading messages, and no secret value or token in any error or log line.

## Install

```sh
# TypeScript
bun add kleidouchos        # or: npm install kleidouchos

# Go
go get github.com/native-sherlock/kleidouchos/go
go get github.com/native-sherlock/kleidouchos/go/aws-secrets-manager   # only for AWS Secrets Manager
```

TypeScript is ESM only, on Node 22 and newer and on Bun 1.4 and newer. Go is 1.26 and newer.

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

Each provider's settings, sign-in and behaviour are in the [specification](docs/specification.md#providers). Your own store is added with `register(id, factory)`.

## Errors

Every error is one of `not_found`, `denied`, `unavailable`, `invalid_value`, `unknown_provider` or `invalid_config`, so a caller can tell them apart without reading messages. See [Errors](docs/specification.md#errors).

## Documentation

- [Specification](docs/specification.md): reading, errors, configuration and every provider.
- [Conformance cases](conformance/README.md): the data both languages run.

## Development

Needs Bun 1.4 or newer, Node 22 or newer, Go 1.26 or newer, Rust 1.100 or newer, uv (which fetches Python 3.15), and Docker, with `curl` and `openssl`. The tests run each provider against its real store: Vault and OpenBao, and AWS Emulator.

```sh
scripts/test-all     # lint, then every language: TypeScript on Bun and on Node, Go, Rust and Python
```

A change to behaviour starts with a conformance case or a failing test. See [AGENTS.md](AGENTS.md) for how work is done here.

## Licence

[MIT](LICENSE)

---

*Kleidouchos* (κλειδοῦχος, "key-holder") is an epithet of Hecate, keeper of keys.
