# Specification

Each language's library, in TypeScript, Go, Rust and Python, follows this document, and one set of conformance cases (`conformance/`) tests them all.

## Reading

`get(name, options) → Secret`, where `options.fresh` skips any cache, so a caller whose login has just failed reads the current value. A read stops when the caller cancels it, and after 10 seconds unless the caller sets its own limit. A signal that only cancels does not remove the 10 seconds. A read that stops has no error kind of its own: it ends the way its language ends one.

| Language | Cancelling a read | The caller's own limit | A stopped read ends with |
|---|---|---|---|
| Go | the `context` | a deadline on the `context` | `context.Canceled` or `context.DeadlineExceeded` |
| TypeScript | `options.signal`, an `AbortSignal` | `options.timeoutMs` | the signal's reason, by default an `AbortError` or a `TimeoutError` |
| Rust | dropping the read's future | `GetOptions::timeout` | nothing once dropped; out of time, an `Error` with no kind and `is_timeout()` true |
| Python | cancelling the read's task | `timeout=`, in seconds | `asyncio.CancelledError` or `TimeoutError` |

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

A read that stopped (Reading) is not an error of these kinds.

No error, log line or message ever holds a secret's value or a token.

## Configuration

The configuration is plain data, a JSON object, so it can come from environment variables, a file or a service's response. `provider` picks the provider; the other settings are the provider's own. Settings that only code can give, such as an HTTP client or `fileFor`, go in the same object in Go, TypeScript and Python, and through `Config::with(key, value)` in Rust, whose JSON values cannot hold them.

`register(id, factory)` adds a provider, so another store can be supported without changing kleidouchos. The built-in providers register themselves: in Go, TypeScript and Python when their package or module is imported, in Rust when they are built in (Rules for every provider).

## Providers

| `provider` | Settings | Signing in | Where `name` is read |
|---|---|---|---|
| `vault`, also accepted as `openbao`: HashiCorp Vault, and OpenBao, which keeps Vault's API | `address`; `mount`, default `secret` | `auth.method` `kubernetes`, with `role`, `tokenFile` and `path` (default `kubernetes`); or `token`, with `tokenFile`. A token the store refuses as expired leads to one fresh sign-in; concurrent reads share one sign-in | `GET <address>/v1/<mount>/data/<name>`, the key-value store version 2 |
| `aws-secrets-manager` | `region`, optional: by default the SDK's own (`AWS_REGION`). The SDK's own settings, such as `AWS_ENDPOINT_URL`, apply too | AWS's default credential chain: EKS Pod Identity, IRSA, environment, shared credentials file, instance role | `GetSecretValue` with `SecretId` `name`; `SecretString` or `SecretBinary` as `bytes()` |
| `file` | `dir`; in code, an optional `fileFor(name)` | none | `<dir>/<fileFor(name)>`, by default `<dir>/<name>`. A name or a mapped path that leads outside `dir`, for example with `..`, is refused as `not_found`. Read afresh on every call, so a mounted Kubernetes Secret's updates are seen |
| `memory` | in code, a map of names to values | none | The map. For tests |

`fileFor` exists because a store's layout does not always match the names: a Kubernetes Secret's keys cannot contain `/`, so an app that mounts one maps `myapp/db` to a file such as `myapp.db`.

## Rules for every provider

- Using one provider never installs another's dependencies. In TypeScript, kleidouchos is one npm package, `kleidouchos`, with one import path per provider (`kleidouchos/vault`, `kleidouchos/aws-secrets-manager`, `kleidouchos/file`, `kleidouchos/memory`), and AWS's SDK is an optional peer dependency that only `kleidouchos/aws-secrets-manager` needs. In Go, the core and `vault`, `file` and `memory` are one module with no dependencies, and `aws-secrets-manager` is a module of its own. In Rust, kleidouchos is one crate, `kleidouchos`: `file` and `memory` are always in, and `vault` and `aws-secrets-manager` are features, off by default. In Python, it is one package, `kleidouchos`, with one module per provider (`kleidouchos.vault`, `kleidouchos.aws_secrets_manager`, `kleidouchos.file`, `kleidouchos.memory`), and the extras `kleidouchos[vault]` and `kleidouchos[aws]` install the first two's dependencies.
- No cache by default. A caching wrapper, `cached(store, ttl)`, is optional, and `fresh` always passes through it.
- The HTTP client can be supplied, for a private certificate authority or a proxy: an `*http.Client` in Go, `fetch` in TypeScript, a `reqwest::Client` in Rust, an `httpx.AsyncClient` in Python. A provider built on its store's own SDK, where that SDK takes no such client, follows the SDK's own settings instead.
- A provider passes the conformance cases before it is released. `vault` is tested against both a real Vault and a real OpenBao in Docker, AWS Secrets Manager against AWS's own emulator, AWS Emulator, with its telemetry off.

## Out of scope

- Writing, deleting and listing secrets.
- Other stores, such as GCP Secret Manager and Azure Key Vault. They can be added as providers through `register`.
- Rotation, and watching a secret for changes.
