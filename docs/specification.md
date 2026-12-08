# Specification

Both the TypeScript package and the Go module follow this document, and one set of conformance cases (`conformance/`) tests them both.

## Reading

`get(name, options) → Secret`, where `options.fresh` skips any cache, so a caller whose login has just failed reads the current value. A read stops when the caller cancels it (Go's `context`, an `AbortSignal` in TypeScript), and after 10 seconds unless the caller sets its own limit: a deadline on the `context` in Go, `options.timeoutMs` in TypeScript. A signal that only cancels does not remove the 10 seconds.

A `Secret` gives:

- `bytes()`: the value as stored.
- `fields()`: the value as a map of strings. On Vault and OpenBao, the key-value store's own fields; elsewhere, the value parsed as a JSON object. A value that is not an object, or a field that is not a string, is an `invalid_value` error, not an empty map.

kleidouchos only reads. Writing, deleting and listing are out of scope.

## Errors

Every error is one of these kinds, so a caller can tell them apart without reading messages:

| Kind | When |
|---|---|
| `not_found` | The store has no secret by that name, or the name is not one the store accepts |
| `denied` | The store refused the caller, after one fresh sign-in |
| `unavailable` | The store could not be reached, or answered with an error of its own |
| `invalid_value` | `fields()` was asked of a value that is not an object of strings |
| `unknown_provider` | The configuration names a provider that is not registered |
| `invalid_config` | The configuration is missing a setting or has a wrong one |

No error, log line or message ever holds a secret's value or a token.

## Configuration

The configuration is plain data, a JSON object, so it can come from environment variables, a file or a service's response. `provider` picks the provider; the other settings are the provider's own.

`register(id, factory)` adds a provider, so another store can be supported without changing kleidouchos.

## Providers

| `provider` | Settings | Signing in | Where `name` is read |
|---|---|---|---|
| `vault`, also accepted as `openbao`: HashiCorp Vault, and OpenBao, which keeps Vault's API | `address`; `mount`, default `secret` | `auth.method` `kubernetes`, with `role`, `tokenFile` and `path` (default `kubernetes`); or `token`, with `tokenFile`. A token the store refuses as expired leads to one fresh sign-in; concurrent reads share one sign-in | `GET <address>/v1/<mount>/data/<name>`, the key-value store version 2 |
| `aws-secrets-manager` | `region`, optional: by default the SDK's own (`AWS_REGION`). The SDK's own settings, such as `AWS_ENDPOINT_URL`, apply too | AWS's default credential chain: EKS Pod Identity, IRSA, environment, shared credentials file, instance role | `GetSecretValue` with `SecretId` `name`; `SecretString` or `SecretBinary` as `bytes()` |
| `file` | `dir`; in code, an optional `fileFor(name)` | none | `<dir>/<fileFor(name)>`, by default `<dir>/<name>`. A name or a mapped path that leads outside `dir`, for example with `..`, is refused as `not_found`. Read afresh on every call, so a mounted Kubernetes Secret's updates are seen |
| `memory` | in code, a map of names to values | none | The map. For tests |

`fileFor` exists because a store's layout does not always match the names: a Kubernetes Secret's keys cannot contain `/`, so an app that mounts one maps `myapp/db` to a file such as `myapp.db`.

## Rules for every provider

- Using one provider never installs another's dependencies. In TypeScript, kleidouchos is one npm package, `kleidouchos`, with one import path per provider (`kleidouchos/vault`, `kleidouchos/aws-secrets-manager`, `kleidouchos/file`, `kleidouchos/memory`), and AWS's SDK is an optional peer dependency that only `kleidouchos/aws-secrets-manager` needs. In Go, the core and `vault`, `file` and `memory` are one module with no dependencies, and `aws-secrets-manager` is a module of its own.
- No cache by default. A caching wrapper, `cached(store, ttl)`, is optional, and `fresh` always passes through it.
- The HTTP client (Go) or `fetch` (TypeScript) can be supplied, for a private certificate authority or a proxy.
- A provider passes the conformance cases before it is released. `vault` is tested against both a real Vault and a real OpenBao in Docker, AWS Secrets Manager against AWS's own emulator, AWS Emulator, with its telemetry off.

## Out of scope

- Writing, deleting and listing secrets.
- Other stores, such as GCP Secret Manager and Azure Key Vault. They can be added as providers through `register`.
- Rotation, and watching a secret for changes.
