# Release pipeline design

Builds `AzurePlanScheduler.exe` with GitHub Actions and publishes it as a GitHub
Release. **Design only:** add the workflow files together with the first WPF
solution, since they would fail without it.

## Flow

```
pull request / push to main ──► ci.yml: build, test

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
| Output | One self-contained `win-x64` exe; users need no .NET install |
| Trimming | Off: WPF does not support it |
| Version | SemVer from the tag; `v1.2.0-beta.1` becomes a pre-release |
| Files | `AzurePlanScheduler-<version>-win-x64.exe` and its `.sha256` |
| Release tool | `gh release create`, no third-party release action |
| Signing | None at first (see below) |
| Secrets | None. The app embeds no secret and the pipeline needs only `GITHUB_TOKEN` |
| Cost | Standard runners are free for public repositories; private ones consume included usage |
| Auto-update | Out of scope for the first version |

## What the code must provide

- Solution `AzurePlanScheduler.slnx`, app project `src/Scaler.Wpf`.
- `<AssemblyName>AzurePlanScheduler</AssemblyName>`.
- A `--smoke-test` argument: load the main window's dependencies without signing
  in, then exit with code 0, or non-zero on error.

## `.github/workflows/ci.yml`

```yaml
name: ci
on:
  pull_request:
  push:
    branches: [main]
permissions:
  contents: read
jobs:
  build:
    runs-on: windows-latest
    steps:
      - uses: actions/checkout@v7
      - uses: actions/setup-dotnet@v6
        with:
          dotnet-version: '10.0.x'
      - run: dotnet test AzurePlanScheduler.slnx -c Release
```

## `.github/workflows/release.yml`

```yaml
name: release
on:
  push:
    tags: ['v*']
  workflow_dispatch:
permissions:
  contents: read

jobs:
  build:
    runs-on: windows-latest
    permissions:
      contents: read
      id-token: write
      attestations: write
    steps:
      - uses: actions/checkout@v7
        with:
          fetch-depth: 0

      - name: Resolve version
        id: version
        shell: pwsh
        run: |
          if ($env:GITHUB_REF_TYPE -eq 'tag') {
            if ($env:GITHUB_REF_NAME -notmatch '^v(\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?)$') {
              throw "Tag must look like v1.2.3 or v1.2.3-beta.1"
            }
            $version = $Matches[1]
            git merge-base --is-ancestor $env:GITHUB_SHA origin/main
            if ($LASTEXITCODE -ne 0) { throw 'The tagged commit is not on main' }
          } else {
            $version = "0.0.0-dev.$env:GITHUB_RUN_NUMBER"
          }
          "value=$version" >> $env:GITHUB_OUTPUT

      - uses: actions/setup-dotnet@v6
        with:
          dotnet-version: '10.0.x'

      - run: dotnet test AzurePlanScheduler.slnx -c Release

      - name: Publish
        shell: pwsh
        env:
          VERSION: ${{ steps.version.outputs.value }}
        run: >
          dotnet publish src/Scaler.Wpf/Scaler.Wpf.csproj -c Release -r win-x64
          --self-contained true
          -p:PublishSingleFile=true
          -p:IncludeNativeLibrariesForSelfExtract=true
          -p:Version=$env:VERSION
          -o publish

      - name: Smoke test
        shell: pwsh
        run: |
          $p = Start-Process publish/AzurePlanScheduler.exe -ArgumentList '--smoke-test' -PassThru
          $null = $p.Handle   # keeps ExitCode readable after the process ends
          if (-not $p.WaitForExit(60000)) { $p.Kill(); throw 'Smoke test timed out' }
          if ($p.ExitCode -ne 0) { throw "Smoke test exit code $($p.ExitCode)" }

      - name: Package
        shell: pwsh
        env:
          VERSION: ${{ steps.version.outputs.value }}
        run: |
          New-Item -ItemType Directory dist | Out-Null
          $name = "AzurePlanScheduler-$env:VERSION-win-x64.exe"
          Copy-Item publish/AzurePlanScheduler.exe "dist/$name"
          $hash = (Get-FileHash "dist/$name" -Algorithm SHA256).Hash.ToLower()
          "$hash  $name" | Set-Content "dist/$name.sha256" -Encoding ascii

      - uses: actions/attest@v4
        if: github.ref_type == 'tag'
        with:
          subject-path: dist/*.exe

      - uses: actions/upload-artifact@v7
        with:
          name: exe
          path: dist/*
          if-no-files-found: error

  release:
    if: github.ref_type == 'tag'
    needs: build
    runs-on: ubuntu-latest
    environment: release
    permissions:
      contents: write
    steps:
      - uses: actions/download-artifact@v8
        with:
          name: exe
          path: dist
      - name: Create draft release
        env:
          GH_TOKEN: ${{ github.token }}
          TAG: ${{ github.ref_name }}
        run: |
          extra=()
          case "$TAG" in *-*) extra+=(--prerelease) ;; esac
          gh release create "$TAG" dist/* --repo "$GITHUB_REPOSITORY" \
            --draft --verify-tag --generate-notes "${extra[@]}"
```

## Repository settings (set once, on GitHub)

- Environment `release` with a required reviewer.
- Ruleset on `main`: pull request and passing `ci` check.
- Ruleset on tags `v*`: only maintainers create them; no updates or deletions.
- Secret scanning with push protection.
- Before the first real release, pin each action to a full commit SHA and let
  Dependabot propose updates.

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

The workflows have never run. Check the action versions again when adding them,
and test the exe on a Windows PC without .NET installed.

## Sources

Read on 30 November 2026.

- <https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview>
- <https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities>
- <https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart>
- <https://docs.github.com/en/billing/concepts/product-billing/github-actions>
- <https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/use-artifact-attestations>
- Action releases: <https://github.com/actions/checkout/releases> and the matching
  pages of `setup-dotnet`, `upload-artifact` and `download-artifact`
