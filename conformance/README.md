# Conformance cases

Data, not code: every language reads every `*.json` here and run each case against each provider it lists. A provider is not released until it passes the cases that name it.

A file is `{ "cases": [...] }`. A case has:

| Field        | Meaning                                                                                                                                                                                                                                                                                                                                                |
| ------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `name`       | Unique across all files                                                                                                                                                                                                                                                                                                                                |
| `providers`  | What the case runs against: `vault` and `openbao` name the real store (a Vault or an OpenBao in Docker), opened with provider `vault` unless `config` says otherwise; the others are provider ids. A key-value store holds fields only, so a case that compares `bytes` or seeds a value that is not a JSON object lists neither `vault` nor `openbao` |
| `covers`     | Tags naming the rule of the specification the case checks                                                                                                                                                                                                                                                                                              |
| `config`     | Settings merged over the harness's own for the provider (the provider id, the store's address, the directory), so a case names only what it changes. The merge is deep: `{ "auth": { "role": null } }` removes `role` and keeps the rest of `auth`. `null` removes a setting at any depth                                                              |
| `seed`       | Secrets put in the store before the case: name to a string, or `{ "base64": "..." }` for bytes                                                                                                                                                                                                                                                         |
| `store`      | Optional fault the store is put in: `refuses` (answers `denied`-worthy refusals even after a fresh sign-in), `errors` (answers every call on the secrets, reads, writes and lists, with an error of its own; signing in still works), `down` (cannot be reached), `hangs` (accepts the call and never answers)                                                                                                                     |
| `outside`    | `file` only: files written next to `dir`, outside it, name to value, for a case that tries to reach them. After the case, the harness checks that the files outside `dir` are exactly these, unchanged, so a `set` or `delete` that reached them fails the case                                                                                              |
| `readOnly`   | `file` only: after the seeds, `dir` and every folder in it are made read-only (`0555`). A harness running as root, which permissions do not stop, skips the case. The harness makes them writable again to clean up                                                                                                                                     |
| `symlinks`   | `file` only: symlinks made in `dir` before the case, link name to its target, relative to the link                                                                                                                                                                                                                                                      |
| `fileFor`    | `file` only: the `fileFor` the store is opened with, as a map of name to path; a name not in it maps to itself                                                                                                                                                                                                                                          |
| `cached`     | Optional `{ "ttlMs": n }`: reads go through `cached(store, ttl)`                                                                                                                                                                                                                                                                                       |
| `expectOpen` | For a case that fails in `open`: `{ "error": kind }`. No `steps` then                                                                                                                                                                                                                                                                                  |
| `steps`      | Run in order                                                                                                                                                                                                                                                                                                                                           |

A step is one of:

- `{ "get": name, "version"?: "previous", "fresh"?: true, "signal"?: "cancelled" | "idle", "limitMs"?: n, "concurrent"?: n, "expect": ... }`. `version: "previous"` reads the previous value, in the language's form (the specification's Reading). `signal: "cancelled"` cancels the read before it starts, the way its language cancels one (the specification's Reading; in Rust the harness drops the read before polling it); `"idle"` cancels nothing, and where the language passes a context, a signal or a cancellation token, passes one that is never cancelled. `limitMs` is the caller's own limit, in its language's form. `concurrent: n` makes `n` reads at once; each must meet `expect`.
- `{ "set": name, "value": value, "signal"?, "limitMs"?, "expect": ... }`: calls `set`. `value` is a string, `{ "base64": "..." }` for bytes, or `{ "fields": { ... } }` for fields, given to the language's way of setting fields (`SetFields`, `set_fields`, or a map). `signal` and `limitMs` are as for `get`.
- `{ "delete": name, "signal"?, "limitMs"?, "expect": ... }`: calls `delete`.
- `{ "list": prefix, "signal"?, "limitMs"?, "expect": ... }`: calls `list`.
- `{ "watch": name, "intervalMs": n }`: starts the case's one watch of `name` (`watch(store, name, …)`, through `cached` when the case has `cached`), with that interval in the language's form. Its events are read by `next` steps; the harness stops it when the case ends.
- `{ "next": expect, "withinMs"?: n }`: waits up to `withinMs` (default 5000) for the watch's next event. `expect` is a value (`bytes`, `base64` or `fields`), `{ "error": "not_found" }` for a missing secret (in the language's form: an error item of kind `not_found` that does not end the watch, `null` or `None`), `{ "ended": kind }` for the error that ends the watch, or `{ "none": true }` for no event within `withinMs`, the watch still running. A `none` step leaves the watch's pending event in place, so an event that comes later is the next `next` step's.
- `{ "stop_watch": true }`: stops the watch the language's way (cancelling its context, signal or cancellation token; in Rust dropping it; in Python closing it) and checks that it ends without an error within one second.
- `{ "fileMode": path, "expect": { "mode": "0600" } }`: `file` only. The permission bits of `path`, relative to `dir`, are `mode`, in octal.
- `{ "operator_set": { name: value } }`: changes the store between calls, as an operator would, not through kleidouchos.
- `{ "operator_delete": name }`: deletes the secret in the store, as an operator would (on AWS, with its default recovery window, so the secret is scheduled for deletion).
- `{ "revoke_token": true }`: makes the store refuse the token the provider last sent, as if it had expired.

`expect` is one of:

- `{ "ok": true }`: the call succeeded. For `set` and `delete`, which return nothing.
- `{ "names": [...] }`: `list` returned these names, in this order.
- `{ "bytes": "..." }` (or `{ "base64": "..." }`): `bytes()` equals it.
- `{ "fields": { ... } }`: `fields()` equals it.
- `{ "error": kind }`: the call fails with that error kind. `fields()` errors are on the step that calls it: `{ "get": name, "expect": { "fieldsError": kind } }`.
- `{ "stopped": true, "elapsedMs"?: { "min": n, "max": n } }`: the read ended without a secret because it was cancelled or timed out. The specification names no error kind for this, so the harness checks that the read ended as the specification's Reading says for its language.

Any `expect` may add `signins: n`, the number of sign-ins the store saw since the case began. Only the `kubernetes` method signs in against the store (the `token` method sends the token as it is), so a case with `signins` uses `kubernetes`.

`memory-read-only` is a provider each harness registers for these cases, with only `get` (no `set`, `delete`, `list` or previous value), reading the same map as `memory`. Its cases check that a provider that lacks a call answers `unsupported`.

In a store where the harness gives each case its own namespace, `list`'s prefix is put in the namespace the same way, and the namespace is taken off the names `list` returns before they are compared.

A harness gives each case its own namespace in the store (a mount, a name prefix or a directory; for `vault` and `openbao`, the mounts `secret` and `kv` emptied before each case), since AWS Emulator cannot recreate a secret under a name an earlier case deleted.

Every step that expects an error, whatever its call, also checks that neither the error's message nor anything logged holds a seeded value or a token; the values here are the marker `SENTINEL-value` and tokens that begin with `SENTINEL-token`. `no-secret-in-errors` cases make this the point of the case.

Values and tokens here are made up and never real.
