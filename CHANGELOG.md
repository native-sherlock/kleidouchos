# Changelog

Every language is released at the same version, and one version means the same behaviour everywhere: the [specification](docs/specification.md) at that version, checked by the [conformance cases](conformance/). Below 1.0, a minor version can change behaviour; a patch version only fixes it.

## 0.6.0 (unreleased)

### Fixed

- **Rust:** in `vault` (also `openbao`), a tab or a line break in a name was dropped, so the call reached another secret. `set` of `myapp<tab>/db` wrote over `myapp/db`, and `delete` of it removed every version of `myapp/db` for good, in 0.3.0 to 0.5.0; `get` gave the value of `myapp/db`, in 0.2.0 to 0.5.0. `list` had the same fault. A part such as `.<tab>.` was read as `..`. An app whose names come from outside it, such as from a request, should update now. Each part of a name, of `mount` and of `auth.path` is now percent-encoded. By default, Vault and OpenBao refuse a name with a tab or a line break, so such a call is `unavailable` and changes nothing. A `mount` or `auth.path` with a stray tab or line break, such as the one at the end of a file it was read from, worked until now because it was dropped; its calls now fail, so trim it.
- **Rust:** in `vault`, every `/` at the end of `address` is dropped. With an address ending in `///`, some were kept, Vault answered with a redirect, and a call for `a#b` then reached `a`.

## 0.5.0 (2026-12-15)

Go, TypeScript, Rust and Python are at 0.5.0 with no change of behaviour: the version is shared, and .NET is new.

### Added

- **Documentation:** a task-focused usage guide is available at the project's GitHub Pages site, with Markdown copies for AI readers.
- **.NET:** a fifth language, for .NET 10 and newer, built to the same specification and run against the same conformance cases. The NuGet package `Kleidouchos` has no dependency beyond the runtime. It has `SecretStore.Open`, `GetAsync` (with `Fresh` and `Version`), `SetAsync`, `DeleteAsync`, `ListAsync`, `SecretStore.Cached` and `SecretStore.Watch` on `Task`, `CancellationToken` and `IAsyncEnumerable`, and the `memory`, `file`, `vault` (also `openbao`) providers, and, in a second package, `Kleidouchos.AwsSecretsManager`, the `aws-secrets-manager` provider on AWS's SDK, which `AwsSecretsManager.Register()` registers; a provider of your own implements `IProvider`, whose calls other than `GetAsync` answer `unsupported` by default.

## 0.4.1 (2026-12-13)

### Fixed

- **Go, TypeScript and Python:** `file`'s `set` syncs the new file to disk before renaming it into place, as Rust's did, so a crash cannot lose a write that was reported done.
- **Every language:** `cached` no longer puts back an old value when a `get` that began before a `set` or `delete` of the same name ends after it; the process reads back what it wrote, as the specification says.
- **Rust and Python:** on macOS, `delete` of a name that is a folder succeeds and leaves the folder, as on Linux, instead of answering `denied`.
- **Go and TypeScript:** `file`'s `delete` of a name that is a symlink to a folder removes the symlink, as Rust and Python did; the folder it points to stays. Go's also removes a dangling symlink inside `dir`, which it left before.
- **Every language:** `vault`'s read of `previous`, when Vault's answer has no usable version number, is `unavailable` in every language.

## 0.4.0 (2026-12-13)

### Added

- **Every language:** `get` reads the previous value with the option `version: "previous"` (in Go, `GetOptions.Version`; in Rust, `GetOptions::version`), so a reader can try the old value while a rotation hands over, as the specification's [Reading](docs/specification.md#reading) says. `vault` and `aws-secrets-manager` (its `AWSPREVIOUS`) read it from the store, and `memory` keeps the value each `set` replaced; `file` answers `unsupported`. A secret with no earlier value is `not_found`. `cached` passes it through. A provider of your own gives it through a call of its own, named in the specification's table (`PreviousGetter` in Go, `previous` in TypeScript); without one, it answers `unsupported`.
- **Every language:** `watch(store, name, options)`, beside `cached`, follows a secret by reading it every interval (60 seconds by default, always fresh), as the specification's [Watching](docs/specification.md#watching) says. It gives the current value first, then each change; a missing secret once as `not_found`. A store that is `unavailable` is read again at the next interval, and any other error ends the watch. It works on every store, a provider's own included. On AWS, each read is a billed call: one watch at the default interval is about 43,200 calls a month.

### Changed

- **Rust:** `GetOptions` has a new field, `version`, so code that builds it without `..Default::default()` needs it. A provider of your own gives the previous value with `Store::get_previous`, whose default body answers `unsupported`.
- **Python:** the protocol `Store`'s `get` takes `version`, so a class of your own checked against it needs it. A `Provider` gives the previous value with an optional `previous(name)`.

## 0.3.0 (2026-12-09)

### Added

- **Every language:** `set`, `delete` and `list`, as the specification's [Writing, deleting and listing](docs/specification.md#writing-deleting-and-listing) says. `set` stores bytes, or fields as their JSON object. `delete` of a name the store does not hold is not an error. `list` gives every name that begins with a prefix, sorted. Every provider does all three. On `vault`, `set` writes a new version and `delete` removes every version for good. On `aws-secrets-manager`, `delete` keeps AWS's recovery window, and a later `set` restores the secret with its new value.
- **Every language:** the error kind `unsupported`, for a call a provider does not do. A provider written for reading only keeps working, and answers `unsupported` to the new calls.
- **Every language:** `cached` passes `set` and `delete` through and drops the name, so a process reads back what it wrote. `list` passes through.

### Changed

- **Go:** `Open` and `Cached` return a `*Client`, which has every call, instead of a `Store`. A `*Client` is a `Store`, so code that keeps the result in a `Store` still builds; to write, keep the `*Client`. A provider's `Store` still needs only `Get`, and adds the new calls by implementing `Setter`, `Deleter` and `Lister`.
- **TypeScript:** `Store` has `set`, `delete` and `list`, so an object of your own typed as `Store` needs them; a `Provider` does not. `cached` still takes a store with only `get`.
- **Rust:** `Kind` has a new variant, `Unsupported`, so a `match` on `Kind` without a wildcard arm needs one. `Store`'s new methods have default bodies, so a provider of your own still builds.
- **Python:** the protocol `Store` has `set`, `delete` and `list`, so a class of your own checked against it needs them; a `Provider` does not.
- **`memory`, every language:** `set` and `delete` change the map the store was given, which the caller sees. In Python, a mapping that cannot be changed answers `unsupported`.

## 0.2.2 (2026-12-09)

### Changed

- **Python:** needs Python 3.12 or newer, down from 3.15, so it installs on the Python of Ubuntu 24.04 and RHEL 10. Every test runs on 3.12 as well as the newest.
- **Rust:** needs Rust 1.88 or newer, down from 1.100. The minimum versions of the AWS SDK crates the feature `aws-secrets-manager` uses go down with it; a project on a newer Rust still gets their newest versions. Every test runs on 1.88 as well as the newest, against the dependency versions a 1.88 project resolves.

### Fixed

- **`file`, TypeScript, Rust and Python, on Linux:** a symlink put in `dir` while a read was under way, between the check that refuses a symlink leading outside `dir` and the read, could lead the read outside `dir`. The file a read opens is now checked where it really is, and one outside `dir` is `not_found`. On other systems the check and the read are still two steps. Go was not affected.

## 0.2.1 (2026-12-08)

### Fixed

- **`vault`, every language:** a `mount` holding a `%`, `?` or `#` is `invalid_config` when the store is opened. In Go and TypeScript, a percent-encoded dot part, such as `kv/%2e%2e/sys`, sent reads to another mount; in Rust and Python the mount was taken as written and reads failed at the store.
- **`vault`, every language:** the Kubernetes sign-in's `auth.path` is held to the same rules as `mount`: an empty, `.` or `..` part, or a `%`, `?` or `#`, is `invalid_config`. Before, a `..` part could send the sign-in to another path.
- **`vault`, TypeScript:** `auth.path` drops a `/` at either end, and an empty one means `kubernetes`, as in the other languages. Before, it was used as written, and an empty one was `invalid_config`.
- **`file`, TypeScript and Rust:** a `dir` that is not a directory is `unavailable`, as in Go and Python. It was `not_found`.

## 0.2.0 (2026-12-08)

### Added

- **Rust:** the crate [`kleidouchos`](https://crates.io/crates/kleidouchos), async on tokio. `file` and `memory` are always in; `vault` and `aws-secrets-manager` are features, off by default.
- **Python:** the package [`kleidouchos`](https://pypi.org/project/kleidouchos/), async on asyncio, typed. `kleidouchos.vault` needs the extra `vault`, and `kleidouchos.aws_secrets_manager` the extra `aws`.

### Changed

The four languages now behave alike wherever the specification had left a choice open, and a conformance case checks each rule. Go and TypeScript code written for 0.1.0 sees these differences:

**Both**

- An empty name is `not_found` from every provider, before the provider sees it. In Go, `memory` used to return a value stored under `""`.
- A `file` name holding a NUL byte is `not_found`. It was `unavailable`.
- `vault` refuses, as `invalid_config` when the store is opened, an `address` with a query or a fragment (even an empty `?` or `#`), and a `mount` with an empty, `.` or `..` part.
- Reads waiting for a shared `vault` sign-in each keep their own deadline or signal. In Go, a waiting read used to wait for the sign-in however long it took. In TypeScript, a cancelled read that was signing in used to fail every read waiting for it; now one of them signs in instead.

**Go**

- `Register` with an id that is already registered replaces the provider, a built-in's too, so a test can put its own in its place. It used to panic.
- `Secret.Fields()` on a value that is not valid UTF-8 is `invalid_value`. It used to replace the bad bytes with U+FFFD.
- `vault` and `aws-secrets-manager`: an `httpClient` that is not a non-nil `*http.Client` is `invalid_config`. It used to be ignored.
- The module `go/aws-secrets-manager` requires the core module at v0.2.0.

**TypeScript**

- `memory`'s map is named `values`, as in the other languages, and without it the store is empty. `secrets`, its old name, is still accepted.
- `file`: a `dir` that cannot be reached is `unavailable`. A missing one was `not_found`, and one that may not be searched was `denied`.
- `vault` drops a `/` at either end of `mount`, as Go did.
- `aws-secrets-manager`: `SecretString` wins over `SecretBinary` when a secret has both. It was the other way round.
- `aws-secrets-manager`: no credentials to sign the call with is `unavailable`. It was `denied`, which now means only that the store refused the caller.

**Specification**

- What `bytes()` gives on `vault`, which holds fields rather than a value, is not specified; nor is a symlink in `dir` that leaves it and comes back in.

### Upgrading from 0.1.0

- Code that tells errors apart by kind: a missing `dir`, a NUL byte in a name, and missing AWS credentials now come back as the kinds above.
- Go tests that registered a provider twice to replace it, recovering from the panic, can now simply register it again.
- TypeScript code that builds a `memory` store with `secrets` keeps working; `values` is the name to use from now on.
- A `vault` configuration that `open` now refuses never worked as written: a query or fragment in `address` swallowed the path each read appends, and a dot part in `mount` read another mount.

## 0.1.0 (2026-12-08)

The first release: TypeScript on [npm](https://www.npmjs.com/package/kleidouchos) and the Go modules [`go`](https://pkg.go.dev/github.com/native-sherlock/kleidouchos/go) and [`go/aws-secrets-manager`](https://pkg.go.dev/github.com/native-sherlock/kleidouchos/go/aws-secrets-manager).

- One interface, `get(name)` giving a secret's `bytes()` or `fields()`, over the store a plain configuration names.
- Providers: `vault`, also accepted as `openbao`, signing in with a token or the Kubernetes method; `aws-secrets-manager`; `file`; and `memory`, for tests. Others are added with `register`.
- Six error kinds a caller can tell apart, and no secret value or token in any error or log line.
- A read stops when the caller cancels it, and after 10 seconds unless the caller sets its own limit.
- `cached(store, ttl)`, which `fresh` always passes through.
