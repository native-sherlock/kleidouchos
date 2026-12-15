# kleidouchos

How to work on this repository. What kleidouchos does is in `README.md`, and the specification every language keeps is in `docs/specification.md`.

## What goes here

The code, its tests, the conformance cases, the README, the changelog, the specification in `docs/`, the usage site in `site/` and the logo in `assets/logo/`. Nothing else: no plans, notes or decisions, and no name of a user of the library. The repository may be published.

## Before changing the code

Read `docs/specification.md`. A change that does not fit it starts with a change to it, agreed first.

## Testing a change

- **Behavior.** Start with a failing test for one observable outcome. Confirm it fails for the expected reason, make the smallest change that passes it, then refactor with the tests passing.
- **Defects.** Reproduce the bug, find the first point where behavior diverges, and capture it in a regression test before fixing it.
- **The conformance cases** in `conformance/` are data, run by every language. A rule of the specification that a test can check has a case there, not a test in one language only.
- **Stores.** Vault and OpenBao run in Docker, and the `vault` provider's cases run against both. AWS Secrets Manager is AWS Emulator, always with its telemetry off (`--telemetry off`), on `https://127.0.0.1:<port>`, reached through the SDK's own settings (`AWS_ENDPOINT_URL`, its credentials file and its certificate), started by `scripts/aws-emulator`, which each language's test script sources; no real AWS credentials are ever in that environment.
- **Before committing**, run `scripts/test-all`: every language, every provider against its store, and the documentation samples and site. Verify by running things, not by reading them. GitHub Actions does not run on pushes or pull requests, only in a release (and by hand), so this local run is the check.
- No test, fixture or log holds anything that looks like a real secret or token.

## Commits

Commit each independently tested slice with its tests and docs, and push it. A change a user can see gets a line in `CHANGELOG.md`, under the next version, in the same commit; a release dates its section. Use a short imperative subject. In the body, give the reason and the verification command with its outcome. For a fix, include the root cause and the regression evidence. Omit co-author trailers.

## Releasing

Every language is released together, at one version, by `.github/workflows/release.yml`:

1. In one commit, set the version in `rust/Cargo.toml`, `python/pyproject.toml`, `ts/package.json` (with their lockfiles) and `dotnet/Directory.Build.props`, and date its section of `CHANGELOG.md`. `scripts/release-notes X.Y.Z` checks both, and prints the release's notes.
2. Run `scripts/test-all` on it, push it, then push the tag `vX.Y.Z` on that commit.
3. The workflow checks and tests the tag, then waits for the owner to approve the jobs on the environment `release`. Approved, it publishes to crates.io, PyPI, npm and nuget.org (the packages `Kleidouchos` and `Kleidouchos.AwsSecretsManager`) through trusted publishing (no token is stored anywhere), then tags the Go modules `go/vX.Y.Z` and `go/aws-secrets-manager/vX.Y.Z` and creates the GitHub release.

If a job fails, re-run the failed jobs: each publishes to one place, and the Go tags and the release come only after every registry has the version. The AWS Go module's `go.mod` names the oldest core it works with; raising it needs that core already tagged, so it is done after the release that tags it.
