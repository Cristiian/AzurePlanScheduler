# Release pipeline design

Builds `AzurePlanScheduler.exe` with GitHub Actions and publishes it as a GitHub
Release, in two variants. Both workflows are in
[`.github/workflows/`](../.github/workflows/). The first release, `v0.1.0`, was
published on 2026-12-04.

## Flow

```
push to main ──► ci.yml: build, test

tag vX.Y.Z ──► release.yml
                 build (Windows): check tag ► test ► publish ► smoke test
                                  ► hash ► attest ► upload artifact
                 release (waits for approval): draft GitHub Release
                                  ► review ► publish by hand
```

A manual run (`workflow_dispatch`) builds a `0.0.0-dev.N` artifact and releases
nothing.

## Decisions

| Topic | Choice |
|---|---|
| Main download | One compressed, self-contained `win-x64` exe; users need no .NET install |
| Second download | One small `win-x64` exe that needs the .NET 10 Desktop Runtime |
| Languages | English only (`SatelliteResourceLanguages` in the app project) |
| Trimming | Off: WPF does not support it |
| Version | SemVer from the tag; `v1.2.0-beta.1` becomes a pre-release |
| Files | `AzurePlanScheduler-<version>-win-x64.exe` (main), `AzurePlanScheduler-<version>-win-x64-requires-dotnet.exe`, each with a `.sha256` |
| Release tool | `gh release create`, no third-party release action |
| Signing | None at first (see below) |
| Secrets | None. The app embeds no secret and the pipeline needs only `GITHUB_TOKEN` |
| Cost | Standard runners are free for public repositories; private ones consume included usage |
| Auto-update | Out of scope for the first version |

## Sizes

Measured on one PC. `EnableCompressionInSingleFile` works only for the
self-contained build. Adding the Azure libraries (about 20 MB unpacked) is what
grew the builds in phase 2. Later screens read through the app's own REST client
and added little.

| Build | Phase 1 | Phase 3 | 2026-12-03 |
|---|---|---|---|
| Self-contained, English, compressed | 61.7 MB | 67.5 MB | 64.5 MB |
| Needs the runtime | 0.8 MB | 23.9 MB | 23.2 MB |

## What the code must provide

- Solution `AzurePlanScheduler.slnx`, app project `src/Scaler.Wpf`.
- `<AssemblyName>AzurePlanScheduler</AssemblyName>`.
- A `--smoke-test` argument: load the main window's dependencies without signing
  in, then exit with code 0, or non-zero on error.

## Workflows

| File | Runs on | Does |
|---|---|---|
| `ci.yml` | push to `main`, pull requests | .NET tests and runbook tests |
| `release.yml` | tag `v*`, or by hand | The flow above. Only a tag attests and drafts a release; the tagged commit must be on `main` |

Each action is pinned to a full commit SHA, with the version in a comment. To
update one, take the commit of its new release tag and change both.

## Repository settings (set once, on GitHub)

- Environment `release` with a required reviewer. **Create it before the first
  tag:** GitHub creates a missing environment on first use, with no reviewer.
- Ruleset on tags `v*`: only maintainers create them; no updates or deletions.
- Secret scanning with push protection.
- Dependabot for the actions is not set up: it opens pull requests, and this
  repository does not use them.

## Releasing

```powershell
git tag v0.1.0
```

```powershell
git push origin v0.1.0
```

Approve the `release` job, check the draft, then publish it.

**Bad release:** mark it as pre-release or delete it, fix, and publish a new patch
version. Never reuse a tag.

## Which download

Take the main exe. Take the `requires-dotnet` one only if the PC already has the
[.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

## Checking a download

```powershell
gh attestation verify .\AzurePlanScheduler-0.1.0-win-x64.exe -R Cristiian/AzurePlanScheduler
```

## Code signing

An unsigned exe shows a Windows SmartScreen warning. Microsoft's Artifact Signing
(formerly Trusted Signing) limits public certificates to a list of countries that
does not include Mexico; individuals must be in the United States or Canada.
Options: ship unsigned with hash and attestation (first version), or later buy a
certificate from another authority (options and price not researched) and add a
signing step between **Smoke test** and **Package**.

## Not yet tested

`ci.yml` runs on GitHub. On 2026-12-03 a manual run of `release.yml` succeeded
and the exe from its artifact worked. The tagged run for `v0.1.0` attested both
exes, waited for approval and made the draft, published on 2026-12-04. Still to
test: `gh attestation verify` on a downloaded file, the main exe on a Windows PC
without .NET, and the small one on a PC with only the Desktop Runtime.

## Sources

Read on 30 November 2026; the actions' releases again on 3 December 2026.

- <https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview>
- <https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities>
- <https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart>
- <https://docs.github.com/en/billing/concepts/product-billing/github-actions>
- <https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations>
- Action releases: <https://github.com/actions/checkout/releases> and the matching
  pages of `setup-dotnet`, `attest`, `upload-artifact` and `download-artifact`
