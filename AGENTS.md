# kleidouchos

How to work on this repository. What kleidouchos does is in `README.md`, and the specification every language keeps is in `docs/specification.md`.

## What goes here

The code, its tests, the conformance cases, the README, the changelog, the specification in `docs/` and the logo in `assets/logo/`. Nothing else: no plans, notes or decisions, and no name of a user of the library. The repository may be published.

## Before changing the code

Read `docs/specification.md`. A change that does not fit it starts with a change to it, agreed first.

## Testing a change

- **Behavior.** Start with a failing test for one observable outcome. Confirm it fails for the expected reason, make the smallest change that passes it, then refactor with the tests passing.
- **Defects.** Reproduce the bug, find the first point where behavior diverges, and capture it in a regression test before fixing it.
- **The conformance cases** in `conformance/` are data, run by every language. A rule of the specification that a test can check has a case there, not a test in one language only.
- **Stores.** Vault and OpenBao run in Docker, and the `vault` provider's cases run against both. AWS Secrets Manager is AWS Emulator, always with its telemetry off (`--telemetry off`), on `https://127.0.0.1:<port>`, reached through the SDK's own settings (`AWS_ENDPOINT_URL`, its credentials file and its certificate), started by `scripts/aws-emulator`, which each language's test script sources; no real AWS credentials are ever in that environment.
- **Before committing**, run `scripts/test-all`: every language, TypeScript on Bun and on Node, every provider against its store. Verify by running things, not by reading them.
- No test, fixture or log holds anything that looks like a real secret or token.

## Commits

Commit each independently tested slice with its tests and docs, and push it. A change a user can see gets a line in `CHANGELOG.md`, under the next version, in the same commit; a release dates its section. Use a short imperative subject. In the body, give the reason and the verification command with its outcome. For a fix, include the root cause and the regression evidence. Omit co-author trailers.
