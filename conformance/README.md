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
| `store`      | Optional fault the store is put in: `refuses` (answers `denied`-worthy refusals even after a fresh sign-in), `errors` (answers with an error of its own), `down` (cannot be reached), `hangs` (accepts the call and never answers)                                                                                                                     |
| `outside`    | `file` only: files written next to `dir`, outside it, name to value, for a case that tries to reach them                                                                                                                                                                                                                                                |
| `symlinks`   | `file` only: symlinks made in `dir` before the case, link name to its target, relative to the link                                                                                                                                                                                                                                                      |
| `fileFor`    | `file` only: the `fileFor` the store is opened with, as a map of name to path; a name not in it maps to itself                                                                                                                                                                                                                                          |
| `cached`     | Optional `{ "ttlMs": n }`: reads go through `cached(store, ttl)`                                                                                                                                                                                                                                                                                       |
| `expectOpen` | For a case that fails in `open`: `{ "error": kind }`. No `steps` then                                                                                                                                                                                                                                                                                  |
| `steps`      | Run in order                                                                                                                                                                                                                                                                                                                                           |

A step is one of:

- `{ "get": name, "fresh"?: true, "signal"?: "cancelled" | "idle", "limitMs"?: n, "concurrent"?: n, "expect": ... }`. `signal: "cancelled"` cancels the read before it starts, the way its language cancels one (the specification's Reading; in Rust the harness drops the read before polling it); `"idle"` cancels nothing, and where the language passes a context or a signal, passes one that is never cancelled. `limitMs` is the caller's own limit, in its language's form. `concurrent: n` makes `n` reads at once; each must meet `expect`.
- `{ "set": { name: value } }`: changes the store between reads.
- `{ "delete": name }`: deletes the secret in the store, as an operator would (on AWS, with its default recovery window, so the secret is scheduled for deletion).
- `{ "revoke_token": true }`: makes the store refuse the token the provider last sent, as if it had expired.

`expect` is one of:

- `{ "bytes": "..." }` (or `{ "base64": "..." }`): `bytes()` equals it.
- `{ "fields": { ... } }`: `fields()` equals it.
- `{ "error": kind }`: the call fails with that error kind. `fields()` errors are on the step that calls it: `{ "get": name, "expect": { "fieldsError": kind } }`.
- `{ "stopped": true, "elapsedMs"?: { "min": n, "max": n } }`: the read ended without a secret because it was cancelled or timed out. The specification names no error kind for this, so the harness checks that the read ended as the specification's Reading says for its language.

Any `expect` may add `signins: n`, the number of sign-ins the store saw since the case began. Only the `kubernetes` method signs in against the store (the `token` method sends the token as it is), so a case with `signins` uses `kubernetes`.

A harness gives each case its own namespace in the store (a mount, a name prefix or a directory), since AWS Emulator cannot recreate a secret under a name an earlier case deleted.

Every case that expects an error also checks that neither the error's message nor anything logged holds a seeded value or a token; the values here are the marker `SENTINEL-value` and tokens that begin with `SENTINEL-token`. `no-secret-in-errors` cases make this the point of the case.

Values and tokens here are made up and never real.
