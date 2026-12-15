# Specification

Each language's library, in TypeScript, Go, Rust, Python and .NET, follows this document, and one set of conformance cases (`conformance/`) tests them all.

## Reading

`get(name, options) → Secret`, where `options.fresh` skips any cache, so a caller whose login has just failed reads the current value. A read stops when the caller cancels it, and after 10 seconds unless the caller sets its own limit. A signal that only cancels does not remove the 10 seconds. A read that stops has no error kind of its own: it ends the way its language ends one. An empty name is `not_found` in every provider.

| Language | Cancelling a read | The caller's own limit | A stopped read ends with |
|---|---|---|---|
| Go | the `context` | a deadline on the `context` | `context.Canceled` or `context.DeadlineExceeded` |
| TypeScript | `options.signal`, an `AbortSignal` | `options.timeoutMs` | the signal's reason, by default an `AbortError` or a `TimeoutError` |
| Rust | dropping the read's future | `GetOptions::timeout` | nothing once dropped; out of time, an `Error` with no kind and `is_timeout()` true |
| Python | cancelling the read's task | `timeout=`, in seconds | `asyncio.CancelledError` or `TimeoutError` |
| .NET | the `CancellationToken` | `GetOptions.Timeout`, a `TimeSpan` | `OperationCanceledException`; out of time, `TimeoutException` |

`options.version` picks which value: `current`, the default, or `previous`, the value the secret had before its last change, so a reader can try the old value while a rotation hands over to the new one. A secret with no earlier value, or whose earlier value the store no longer holds, is `not_found` for `previous`. A provider that keeps no earlier values answers `unsupported`, as does any version other than these two. No cache holds `previous`: it always reads the store. What `previous` gives after a `delete` and a later `set` is each store's own (Providers).

| Language | Reading the previous value | A provider gives it with |
|---|---|---|
| Go | `Get(ctx, name, &GetOptions{Version: kleidouchos.Previous})` | `PreviousGetter`: `GetPrevious(ctx, name) (*Secret, error)` |
| TypeScript | `get(name, { version: "previous" })` | `previous(name, { signal })`, an optional method of `Provider` |
| Rust | `get(name, GetOptions { version: Version::Previous, ..Default::default() })` | `Store::get_previous(name)`, whose default body answers `unsupported` |
| Python | `get(name, version="previous")` | `async def previous(self, name) -> Secret` on the provider |
| .NET | `GetAsync(name, new GetOptions { Version = SecretVersion.Previous })` | `IProvider.GetPreviousAsync(name, cancellationToken)`, whose default body answers `unsupported` |

A provider gives `previous` through a call of its own, never through `get`'s options, so a provider written before `previous` existed answers `unsupported` rather than the current value.

A `Secret` gives:

- `bytes()`: the value as stored. On Vault and OpenBao, which hold fields rather than a value, what it gives is not specified.
- `fields()`: the value as a map of strings. On Vault and OpenBao, the key-value store's own fields; elsewhere, the value parsed as a JSON object. A value that is not an object, a field that is not a string, or text that is not valid UTF-8, is an `invalid_value` error, not an empty map.

## Writing, deleting and listing

`set(name, value)` stores `value` under `name`. It creates the secret or replaces its value, and a later `get` returns the new value. `value` is bytes, or fields: a map of strings, stored as their JSON object, so `fields()` reads them back. When two `set`s on one name run at once, the store keeps one of the two values, and kleidouchos does not check which (no compare-and-set).

`delete(name)` removes the secret. Afterwards, `get` is `not_found`, `list` leaves the name out, and `set` creates the secret again. Deleting a name the store does not hold is not an error. A store that keeps deleted secrets for a while, so they can be recovered, still does (Providers).

`list(prefix)` returns every name the store holds that begins with `prefix`, sorted by their UTF-8 bytes. The provider fetches every page, so the list is complete. The empty prefix lists every name. A prefix is text, compared exactly, not a path, so a prefix that no name begins with gives an empty list.

Each of the three stops the way `get` does: when the caller cancels it, and after 10 seconds unless the caller sets its own limit. A call that stopped ends as the Reading table says. Whether it changed the store first is not specified. An empty name is `not_found`, and so is any name `get` refuses as one the store does not accept.

| Language | `set` | `delete` | `list` | Cancelling, and the caller's own limit |
|---|---|---|---|---|
| Go | `Set(ctx, name, value []byte)`, `SetFields(ctx, name, fields map[string]string)` | `Delete(ctx, name)` | `List(ctx, prefix) ([]string, error)` | the `context`, as for `Get` |
| TypeScript | `set(name, value, options)`, where `value` is a `Uint8Array`, a `string` (stored as UTF-8) or a `Record<string, string>` of fields | `delete(name, options)` | `list(prefix, options) → string[]` | `options.signal` and `options.timeoutMs` |
| Rust | `set(name, value: &[u8], CallOptions)`, `set_fields(name, &HashMap<String, String>, CallOptions)` | `delete(name, CallOptions)` | `list(prefix, CallOptions) → Vec<String>` | dropping the future, and `CallOptions::timeout` |
| Python | `set(name, value, timeout=)`, where `value` is `bytes`, a `str` (stored as UTF-8) or a `Mapping[str, str]` of fields | `delete(name, timeout=)` | `list(prefix, timeout=) → list[str]` | cancelling the task, and `timeout=` |
| .NET | `SetAsync(name, ReadOnlyMemory<byte> value, options, cancellationToken)`, and the same with an `IReadOnlyDictionary<string, string>` of fields | `DeleteAsync(name, options, cancellationToken)` | `ListAsync(prefix, options, cancellationToken) → IReadOnlyList<string>` | the `CancellationToken`, and `CallOptions.Timeout` |

## Watching

`watch(store, name, options)` follows a secret's value. It reads the secret at once, then again every `options.interval`: 60 seconds by default, and zero or less means the default. Every read is `fresh`, so no cache hides a change. The next read starts `interval` after the last one ended, so one watch never has two reads at once.

It gives the current value first, then each value that differs from the last one it gave: other bytes, or, on Vault and OpenBao, other fields. A write of the same value is not a change. On `file`, a file rewritten in place can be read half-written, and given as a change; a new file renamed into place, as `set` and Kubernetes write, is never read half-written. A secret the store does not hold is given as `not_found`, once, since a deletion is a change; a value given after it is a change again.

A read that is `unavailable`, or that stops at its 10-second limit, gives nothing, and the next interval reads again. Any other error is the watch's last event: it ends. A watch runs until its caller stops it, and stopping ends it without an error.

`watch` is built from `get`, so it works the same on every store, a provider's own included, and a provider adds nothing for it. Each read is one call to the store: on AWS, one watch at the default interval makes about 43,200 calls a month, about $0.22 at AWS's price of $0.05 per 10,000 calls.

| Language | Watching | A value; `not_found` | The error that ends it | Stopping it |
|---|---|---|---|---|
| Go | `Watch(ctx, store, name, &WatchOptions{Interval: d})`, an `iter.Seq2[*Secret, error]` | `(secret, nil)`; `(nil, err)` of kind `not_found`, and the loop goes on | `(nil, err)` of any other kind, the last item | cancelling `ctx`, or leaving the loop |
| TypeScript | `watch(store, name, { intervalMs, signal })`, an `AsyncIterable<Secret \| null>` | a `Secret`; `null` | thrown by the loop | `signal`, or leaving the loop |
| Rust | `watch(&store, name, WatchOptions { interval })`, a `Watch` whose `next().await` gives `Option<Result<Secret, Error>>` | `Some(Ok(secret))`; `Some(Err(e))` of kind `NotFound`, and it goes on | `Some(Err(e))` of any other kind, then `None` | dropping the `Watch` |
| Python | `watch(store, name, interval=60.0)`, an `AsyncGenerator[Secret \| None, None]`, whose `aclose()` stops it at once | a `Secret`; `None` | raised by the loop | leaving the loop, or cancelling its task, which raises `asyncio.CancelledError` as any cancelled task does |
| .NET | `SecretStore.Watch(store, name, new WatchOptions { Interval = d }, cancellationToken)`, an `IAsyncEnumerable<Secret?>` | a `Secret`; `null` | thrown by the loop | cancelling the token, or leaving the loop |

## Errors

Every error is one of these kinds, so a caller can tell them apart without reading messages:

| Kind | When |
|---|---|
| `not_found` | The store has no secret by that name, or the name is not one the store accepts |
| `denied` | The store refused the caller, after one fresh sign-in |
| `unavailable` | The store could not be reached, or answered with an error of its own, or no credentials were found to call it with |
| `invalid_value` | `fields()` was asked of a value that is not a UTF-8 JSON object of strings, or `set` was given a value the store cannot hold |
| `unsupported` | The provider does not do this call, such as `list` on a `file` store with `fileFor` |
| `unknown_provider` | The configuration names a provider that is not registered |
| `invalid_config` | The configuration is missing a setting or has a wrong one |

A call that stopped (Reading) is not an error of these kinds.

No error, log line or message ever holds a secret's value or a token.

## Configuration

The configuration is plain data, a JSON object, so it can come from environment variables, a file or a service's response. `provider` picks the provider; the other settings are the provider's own. Settings that only code can give, such as an HTTP client or `fileFor`, go in the same object in Go, TypeScript and Python, and through `Config::with(key, value)` in Rust and `Config.With(key, value)` in .NET, whose JSON values cannot hold them.

`register(id, factory)` adds a provider, so another store can be supported without changing kleidouchos. The built-in providers register themselves: in Go, TypeScript and Python when their package or module is imported, in Rust when they are built in, and in .NET by the core, except `aws-secrets-manager`, a package of its own, which `AwsSecretsManager.Register()` registers (Rules for every provider). Registering an id again replaces its provider, a built-in's too, so a test can put its own in its place.

A provider supports only the calls it can do. Any other call is `unsupported`, so a provider written for reading only keeps working and answers `unsupported` to `set`, `delete` and `list`.
- **Go:** a provider's `Store` has only `Get`. It adds the other calls by implementing `Setter`, `Deleter` and `Lister`. `Open` and `Cached` return a `*Client`, which has every call.
- **TypeScript and Python:** a provider's methods other than `get` are optional.
- **Rust:** `Store`'s other methods have default bodies that answer `unsupported`.
- **.NET:** a provider implements `IProvider`, whose methods other than `GetAsync` are default interface methods that answer `unsupported`. `Open` and `Cached` return a `SecretStore`, which has every call.

## Providers

| `provider` | Settings | Signing in | Where `name` is read |
|---|---|---|---|
| `vault`, also accepted as `openbao`: HashiCorp Vault, and OpenBao, which keeps Vault's API | `address`, an `http` or `https` URL with no query or fragment, not even an empty `?` or `#`; `mount`, default `secret`, its `/` at either end dropped, no part of it empty, `.` or `..`, and no `%`, `?` or `#` in it | `auth.method` `kubernetes`, with `role`, `tokenFile` and `path` (default `kubernetes`, held to the same rules as `mount`); or `token`, with `tokenFile`. A token the store refuses as expired leads to one fresh sign-in; concurrent reads share one sign-in, and each keeps its own limit: a read that stops while it signs in or waits does not fail the others | `GET <address>/v1/<mount>/data/<name>`, the key-value store version 2 |
| `aws-secrets-manager` | `region`, optional: by default the SDK's own (`AWS_REGION`). The SDK's own settings, such as `AWS_ENDPOINT_URL`, apply too | AWS's default credential chain: EKS Pod Identity, IRSA, environment, shared credentials file, instance role | `GetSecretValue` with `SecretId` `name`; `SecretString`, or else `SecretBinary`, as `bytes()` |
| `file` | `dir`; in code, an optional `fileFor(name)` | none | `<dir>/<fileFor(name)>`, by default `<dir>/<name>`. A name or a mapped path that leads outside `dir`, for example with `..` or a symlink, or that holds a NUL byte, is refused as `not_found`; a symlink that leaves `dir` and comes back into it is not specified. A `dir` that cannot be opened as a directory (it does not exist, is not one, or may not be searched) is `unavailable`; a file that may not be read is `denied`. Read afresh on every call, so a mounted Kubernetes Secret's updates are seen |
| `memory` | `values`, in code, a map of names to values; without it, an empty store. TypeScript also accepts it as `secrets`, its older name | none | The map. For tests |

Writing, deleting and listing, for each provider:

| `provider` | `set` | `delete` | `list` |
|---|---|---|---|
| `vault`, `openbao` | `POST <address>/v1/<mount>/data/<name>` with the value's fields, as a new version. A value that is not a UTF-8 JSON object of strings is `invalid_value` | `DELETE <address>/v1/<mount>/metadata/<name>`: every version, for good | `LIST <address>/v1/<mount>/metadata/<folder>` (or `GET` with `?list=true`, the same request, where a client cannot send `LIST`), one folder at a time, from the folder the prefix is in. A folder with an empty, `.` or `..` part gives an empty list, as a name with one is refused. Each part of a name or folder is percent-encoded, so `?`, `#` and `%` are part of the name |
| `aws-secrets-manager` | `PutSecretValue`. When the secret is missing, `CreateSecret`. When it is awaiting deletion, `RestoreSecret` first, so between the restore and the put a read can return the deleted value. A UTF-8 value is stored as `SecretString`, any other as `SecretBinary`. A value over 65,536 bytes, AWS's limit, is `invalid_value`. When AWS refuses the put for another reason of its own (`InvalidRequestException`), it is `unavailable` | `DeleteSecret` with AWS's default recovery window, so the secret can be restored in AWS for 30 days. A secret already awaiting deletion is success; any other `InvalidRequestException` is `unavailable` | `ListSecrets` with the `name` filter (none for the empty prefix), every page, at AWS's most of 100 names a page. AWS's filter ignores case, so the prefix is checked again exactly. A prefix no AWS name can begin with, one holding anything but ASCII letters, digits and `/_+=.@-` or over 512 characters, gives an empty list. AWS's list can take a few minutes to show a name just set or deleted |
| `file` | Writes `<dir>/<fileFor(name)>` to a new file whose name begins with `..`, syncs it to disk, then renames it into place, so a crash leaves the old value or the new one, never a lost write that was reported done. Folders missing inside `dir` are made. New files are `0600` and new folders `0700`. A path refused for a read is refused the same way. A `dir` or folder that may not be written, read-only ones included, is `denied` | Removes the file, or the symlink at the name, never what a symlink points to. Folders stay | Every regular file under `dir`, named by its path relative to `dir`, with `/` between folders. A symlink to a file inside `dir` counts as that file. Symlinks to folders are not followed. Entries whose name begins with `..` are left out: Kubernetes uses such names for its own entries, and `set` for files it has not finished. With `fileFor`, `unsupported`, as a path cannot be turned back into a name |
| `memory` | Changes the map. The caller sees the change, as the store reads its map live | Removes the name from the map | The map's names |

The previous value, for each provider:

| `provider` | `previous` |
|---|---|
| `vault`, `openbao` | `GET <address>/v1/<mount>/data/<name>` for the current version's number `n`, then the same with `?version=<n-1>`, so it needs no permission beyond `get`'s. Version 1 has none, and a version deleted or destroyed in Vault is gone: both are `not_found`. After `delete`, Vault numbers versions from 1 again, so a later `set` has no previous. A `set` between the two requests can make it give an older value |
| `aws-secrets-manager` | `GetSecretValue` with `VersionStage` `AWSPREVIOUS`, which each `PutSecretValue` moves, so a rotation done in AWS moves it too. A secret awaiting deletion is `not_found`. After `delete` and a later `set`, it is the value from before the delete, since `set` restores the secret |
| `file` | `unsupported`: a file keeps one value |
| `memory` | The value the last `set` through the store replaced. `delete` drops it, and a value the map held from the start has none. A change made to the map directly records none |

`fileFor` exists because a store's layout does not always match the names: a Kubernetes Secret's keys cannot contain `/`, so an app that mounts one maps `myapp/db` to a file such as `myapp.db`.

## Rules for every provider

- Using one provider never installs another's dependencies. In TypeScript, kleidouchos is one npm package, `kleidouchos`, with one import path per provider (`kleidouchos/vault`, `kleidouchos/aws-secrets-manager`, `kleidouchos/file`, `kleidouchos/memory`), and AWS's SDK is an optional peer dependency that only `kleidouchos/aws-secrets-manager` needs. In Go, the core and `vault`, `file` and `memory` are one module with no dependencies, and `aws-secrets-manager` is a module of its own. In Rust, kleidouchos is one crate, `kleidouchos`: `file` and `memory` are always in, and `vault` and `aws-secrets-manager` are features, off by default. In Python, it is one package, `kleidouchos`, with one module per provider (`kleidouchos.vault`, `kleidouchos.aws_secrets_manager`, `kleidouchos.file`, `kleidouchos.memory`), and the extras `kleidouchos[vault]` and `kleidouchos[aws]` install the first two's dependencies. In .NET, it is two NuGet packages: `Kleidouchos`, with the core, `vault`, `file` and `memory`, which needs nothing beyond the runtime, and `Kleidouchos.AwsSecretsManager`, which needs AWS's SDK.
- No cache by default. A caching wrapper, `cached(store, ttl)`, is optional, and `fresh` always passes through it. `set` and `delete` pass through it and drop the name from it, so a process reads back what it wrote itself; another process's cache keeps the old value until `ttl` runs out. `list` and a read of `previous` pass through it, and `watch` reads with `fresh`, so through it too.
- The HTTP client can be supplied, for a private certificate authority or a proxy: an `*http.Client` in Go, `fetch` in TypeScript, a `reqwest::Client` in Rust, an `httpx.AsyncClient` in Python, an `HttpClient` in .NET. A provider built on its store's own SDK takes that SDK's own client where it takes one, as Rust's `aws-secrets-manager` does (`aws_secrets_manager::HttpClient`), since that SDK does not read `AWS_CA_BUNDLE`; where it takes none, it follows the SDK's own settings. A client of the wrong type is `invalid_config`.
- A provider passes the conformance cases before it is released. `vault` is tested against both a real Vault and a real OpenBao in Docker, AWS Secrets Manager against AWS's own emulator, AWS Emulator, with its telemetry off.

## Out of scope

- Writing only when the value has not changed since it was read (compare-and-set).
- Other stores, such as GCP Secret Manager and Azure Key Vault. They can be added as providers through `register`.
- Asking a store to rotate a secret, as AWS's `RotateSecret` does: only AWS has it. Rotation in kleidouchos is a writer's `set`, and a reader's `fresh` read or read of `previous`.
- Versions other than the current and the previous value: their names and numbers differ in every store.
- A store's own push of changes (AWS EventBridge, GCP Pub/Sub, Azure Event Grid): each needs infrastructure outside the app, so `watch` polls instead.
