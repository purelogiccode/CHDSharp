# AGENTS.md

Guidance for AI coding agents (and humans) working in **CHDSharp** — a pure C# reader/writer for
the CHD (Compressed Hunks of Data) disk-image format used by MAME.

## What this repo is

- `CHDSharpLib` (NuGet package `CHDSharp`, MIT) — V1–V5 reading, all 10 codecs, parent/child
  chains, parallel verification, and a full encoder. The CLI ships as the `CHDSharp.Cli` .NET tool
  package and as the six platform bundles attached to each GitHub release.
- **The single most important invariant: byte-for-byte parity with MAME `chdman`** (MAME 0.289;
  `chdman.exe` is checked in at the repo root). Every encoder path (all codecs, CD/GD-ROM/DVD/
  laserdisc layouts, copy/partial-tail quirks) is verified to produce byte-identical output to
  `chdman`, and the CLI mirrors chdman's console output and exit codes. Never change encoder
  output bytes or chdman-visible CLI text unless the battle harness is run and stays green.
- Zero native dependencies: every codec is vendored in pure C# under `VendoredZLib`,
  `VendoredLZMA`, `VendoredFlac` (LGPL-2.1), and `VendoredZSTD`.

## Layout

| Path | What |
|---|---|
| `CHDSharpLib/` | Library (NuGet: CHDSharp) — `CHD.cs`, `CHDFile.cs`, `Encoder/`, `Models/`, `Utils/` |
| `CHDSharpCli/` | CLI binary named `CHDSharp` (chdman-compatible + extras, also the `CHDSharp.Cli` .NET tool); entry point `Program.cs` |
| `CHDSharpTest/`, `CHDSharpEncoderTest/` | xUnit v3 test suites |
| `CHDSharpBattleTest/` | chdman byte-parity battle harness (needs root `chdman.exe`) |
| `CHDSharpTester/` | Windows-only WPF tester (GPL-3.0-only) |
| `CHDSharpBenchmark/` | BenchmarkDotNet suite |
| `CHDSharpTestDataGeneration/` | Deterministic corpus generator |
| `docs/` | Jekyll documentation site (deployed to GitHub Pages) |
| `docfx/`, `docfx.json` | DocFX API reference source + config (generated `/api/` site, pinned tool in `.config/dotnet-tools.json`) |
| `References/` | Local chdman reference material; excluded from builds |

## Build / test / run

Requires .NET SDK 11 or later (`global.json` rolls forward; targets
`net8.0;net9.0;net10.0;net11.0`, LangVersion 15).

```bash
dotnet build -c Release                          # whole solution
dotnet test                                      # xUnit suites (Microsoft.Testing.Platform runner)
dotnet run --project CHDSharpBattleTest          # chdman byte-parity harness (long; needs chdman.exe)
dotnet run --project CHDSharpCli -- info -i game.chd
dotnet pack -c Release CHDSharpLib/              # NuGet library package (CHDSharp)
dotnet pack -c Release CHDSharpCli/              # .NET tool package (CHDSharp.Cli)
jb inspectcode CSharp_CHDSharp.sln --severity=WARNING   # ReSharper inspections (must be clean)
```

- Keep builds warning-free: Meziantou.Analyzer and Roslynator.Analyzers run in every project.
- `CHDSharpLib` treats missing XML docs (CS1591) as errors — document every public API addition.
- Keep ReSharper inspections clean too: `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`
  must report zero findings. The four vendored codec projects - `VendoredFlac`, `VendoredLZMA`,
  `VendoredZLib` and `VendoredZSTD` - are excluded from InspectCode entirely
  (`--exclude="Vendored*/**"`, projects and sources); never remove the exclusion. The same rule
  lives in the root `.editorconfig` so IDE inspections stay quiet inside those folders. See
  [Vendored codecs (frozen)](#vendored-codecs-frozen) before touching anything in those folders.
  InspectCode 2026.2 also logs a few internal `AssertionException`s while analyzing
  `VendoredZSTD` (an analyzer bug, not a finding); the report is still empty.
- Always run `dotnet test` before committing. Run the battle harness for changes touching
  encoding, decoding, CLI argument parsing, or anything chdman-visible.

## Vendored codecs (frozen)

`VendoredFlac`, `VendoredLZMA`, `VendoredZLib` and `VendoredZSTD` are kept byte-for-byte verbatim
from their upstream sources. They are **frozen by default**: editing them can break byte-for-byte
`chdman` parity, which is the project's most important invariant.

- Do not edit a vendored codec unless a change is **strictly necessary** (for example a correctness
  or security fix with no viable alternative), and never merely to satisfy an analyzer, formatter
  or InspectCode finding.
- Keep the existing exclusions in the InspectCode command and the root `.editorconfig`; do not
  remove them to make an inspection "see" the vendored sources.
- If a vendored edit is truly required, explain why in the commit message and run the full battle
  harness plus the relevant codec tests before committing.
- Preserve all upstream license headers and notices.

## Logging & bug reports (behavior to preserve)

- The CLI and Tester configure Serilog at startup (`MinimumLevel.Debug`) and bridge the library
  with `Chd.LoggerFactory = new SerilogLoggerFactory(...)`; the logger is flushed on exit.
- CLI sinks: console + rolling-day file (`%LocalAppData%\CHDSharp\logs\chdsharp-<date>.log`) +
  `BugReportSink`. The sink POSTs **every Warning+ event** (except user cancellation and expected
  user/usage errors) to `https://www.purelogiccode.com/bugreport/api/send-bug-report`.
- Expected user/usage errors (bad flags, missing paths, sector-misaligned input, `--force` needed,
  format overrides, empty source images, unreadable or unavailable source media, ...) are
  diagnostics about the user's input, not defects. Log them with `logger.UserError(...)`
  (`CHDSharpCli/UserErrorLogging.cs`), which keeps them at warning level in the console/file logs
  but tags them so `BugReportSink` never reports them. Library diagnostics about an unusable input
  image (child CHD without its parent, corrupt/unsupported header or map) use
  `ChdLogger.BeginUserErrorScope`, which Serilog surfaces as the same `UserError` property. Real
  runtime failures (`Open failed`, output/disk I/O failures in a `* failed: {Message}` event,
  verify failures, ...) stay on `logger.Warning(...)`; malformed input images
  (`InvalidDataException`, missing referenced files) and source-input open failures are user
  errors instead.
- Every report must embed: `=== Environment Details ===` (Date, Application Name, Application
  Version, OS Version, Architecture, Bitness, Windows, Linux or MacOsX Version, Processor Count,
  Base Directory, Temp Path), `=== Error Details ===` (message), and `=== Exception Details ===`
  (Type, Message, Source, StackTrace). The format lives in `CHDSharpCli/BugReportSink.cs` /
  `EnvironmentSnapshot.cs` — keep it intact when editing.
- Delivery is best-effort: never throw into the logging pipeline; `Log.CloseAndFlush()` gives
  in-flight reports a bounded (5 s) grace period so short-lived CLI runs still deliver.
- Opt-outs (used by CI and by the test harness when it spawns the CLI):
  `CHDSHARP_NO_BUG_REPORTS=1` suppresses report delivery; `CHDSHARP_NO_TELEMETRY=1` skips the
  launch-stats hit and the GitHub version check.
- Route diagnostics through Serilog/`ILogger`, not `Console`/`Debug`. The only intentional
  `Console` writes are help/usage text, chdman-parity report output (`info`, errors on stderr),
  and the double-click "press any key" pause.

## Code conventions

- chdman parity is cited inline: comments reference `chdman.cpp:<line>` for ported behavior —
  keep those references when editing.
- Use `CultureInfo.InvariantCulture` for parsing/formatting (analyzer-enforced in many places).
- Nullable annotations are enabled; favor explicit argument validation.
- The version lives only in `Directory.Build.props`; bump it and add a `docs/ReleaseNotes.md`
  entry when preparing a release.
- Commit style: conventional prefixes — `feat:`, `fix:`, `docs:`, `bench:`, `release:`.
- Docs: `docs/*.md` (Jekyll, deployed via GitHub Pages), `docs/ReleaseNotes.md`, and the
  per-project READMEs — update them when behavior, CLI surface, or logging changes.
- Every `README.md` starts with its badge row. The docs site is dark by default via
  `docs/_layouts/default.html` + `docs/assets/css/style.css` (no Jekyll `theme:` — the custom
  layout must keep winning).
- Licensing is mixed — do not strip or alter license headers/notices: library MIT,
  `VendoredFlac` LGPL-2.1, `VendoredZLib` zlib, `VendoredLZMA` public domain, `VendoredZSTD`
  MIT, Tester GPL-3.0-only.

## Releasing a new version

The release is tag-driven: `release.yml` runs on `v*` tags and refuses to proceed unless the tag
matches `Directory.Build.props`.

1. **Bump the version** in `Directory.Build.props` (`Version`, `AssemblyVersion`, `FileVersion`).
2. **Update the release notes**:
   - `WhatsNew.md` - heading, release date, NuGet links (library and CLI) and the six `v<version>` bundle links.
   - `docs/ReleaseNotes.md` — new `## CHDSharp v<version>` section at the top.
   - `README.md` and `CHDSharpLib/README.md` - keep release history out of the READMEs; link to `WhatsNew.md` / `docs/ReleaseNotes.md` (and keep the CHDStudio companion GUI reference).
   - Per-project banners (`CHDSharpCli`, `CHDSharpTest`, `CHDSharpTestDataGeneration`).
   - `CHDSharpLib/CHDSharpLib.csproj` and `CHDSharpCli/CHDSharpCli.csproj` — `<PackageReleaseNotes>`.
   - `docs/building.md` — the project-tree version, the "currently `<version>`" line and the example bundle name.
   - `SECURITY.md` — the attestation example asset names.
   - `AGENTS.md` — the tag/verify/winget commands in this checklist.
3. **Verify**:

   ```bash
   dotnet build -c Release
   dotnet test
   dotnet run --project CHDSharpBattleTest -c Release --framework net11.0
   jb inspectcode CSharp_CHDSharp.sln --severity=WARNING   # must report 0 findings
   ```

4. **Commit and push `main`**, then wait for the `CI gate` (three-OS build/test, InspectCode,
   package, coverage, Jekyll + DocFX docs build, and the chdman parity smoke), after which the
   `Wiki sync` job mirrors `docs/` to the wiki and the `Pages` workflow deploys the site.
5. **Build the bundles locally** (optional before tagging, required when the user asks for them):

   ```bash
   pwsh scripts/package-release.ps1
   ```

   Writes the platform-native bundle for win/linux/osx × x64/arm64 into
   `CHDSharpLib/bin/Release` (the default output path) without deleting other files there:
   `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on macOS. Each bundle gets the single
   framework-dependent binary (the .NET runtime is **not** embedded) plus `LICENSE.txt`,
   `README.md`, `README.txt` and `WhatsNew.md`. macOS `.dmg` bundles require macOS (use `-Rids`
   on other hosts). Asset names must match `VersionCheckService.GetExpectedAssetName`:
   `CHDSharp_{win|linux|osx}-{x64|arm64}_v<version>.<zip|tar.gz|dmg>`.

6. **Tag and push**:

   ```bash
   git tag -a v1.7.10 -m "CHDSharp v1.7.10"
   git push origin main v1.7.10
   ```

   `release.yml` verifies the tag against `Directory.Build.props` and requires the `ci.yml` gate
   for that commit to be green, rebuilds the six bundles on native runners (Windows `.zip`,
   Linux `.tar.gz`, macOS `.dmg`), creates the GitHub release
   with `WhatsNew.md` as the body, uploads the assets, publishes the `CHDSharp` and `CHDSharp.Cli`
   NuGet packages (each skipped when its version already exists), syncs the wiki and deploys the
   documentation site (`pages.yml`).

7. **Verify the release**:

   ```bash
   gh release view v1.7.10
   gh run list --workflow=release.yml --limit 1
   (Invoke-RestMethod https://api.nuget.org/v3-flatcontainer/chdsharp/index.json).versions
   (Invoke-RestMethod https://api.nuget.org/v3-flatcontainer/chdsharp.cli/index.json).versions
   ```

   NuGet can take a few minutes to index a freshly pushed package; the workflow logs
   `Your package was pushed.` when the push succeeded even if the version is not yet listed.

8. **Submit the winget update** (after the Windows bundles exist):

   ```powershell
   ./scripts/update-winget-manifests.ps1 -Version 1.7.10
   winget validate --manifest ./packaging/winget/manifests/p/PureLogicCode/CHDSharp/1.7.10
   wingetcreate submit --prtitle "New package: PureLogicCode.CHDSharp version 1.7.10" --token $env:GH_TOKEN ./packaging/winget/manifests/p/PureLogicCode/CHDSharp/1.7.10
   ```

   The generated manifest set lives under `packaging/winget/manifests/p/PureLogicCode/CHDSharp/`
   and is submitted as a PR to `microsoft/winget-pkgs`. Winget review is external; the package
   becomes installable with `winget install PureLogicCode.CHDSharp` once the PR is merged.

Required repository secrets: `NUGET_API_KEY` (nuget.org push) and `WIKI_TOKEN` (wiki push and
Pages rebuild request; needs `repo` scope).

## CI

`.github/workflows/ci.yml` runs on every push to `main`, every pull request, and manual dispatch:

- **`build & test`** - Linux/macOS/Windows matrix; installs the .NET 8/9/10/11 SDKs, builds with
  `-warnaserror` (NuGet audit is on), and runs both xUnit suites (`CHDSharpTest`,
  `CHDSharpEncoderTest`) for all four target frameworks. The CLI is built first because
  `CHDSharpTest` spawns `CHDSharpCli/bin/<config>/<tfm>/CHDSharp.dll`; the Windows job also builds
  the full solution (WPF tester, battle harness, benchmark).
- **`quality`** - Windows; installs JetBrains ReSharper GlobalTools and fails on any
  `jb inspectcode --severity=WARNING` finding, uploading the SARIF to code scanning.
- **`package`** - packs `CHDSharpLib` and `CHDSharpCli`, checks both `.nupkg` layouts, smoke-installs the `.NET tool`, and uploads both packages as an artifact.
- **`coverage`** - collects merged Cobertura coverage for both suites on `net11.0`.
- **`docs build (Jekyll + DocFX)`** - builds the Jekyll site with `--strict_front_matter`, then
  generates the DocFX API reference (`scripts/build-api-docs.ps1`).
- **`chdman parity (smoke)`** - Windows; runs the quick battle harness against
  `CHDSharpTester/chdman.exe`.
- **`CI gate`** - aggregates all of the above; this is the status check to require.
- **`Wiki sync`** - on `main` only, after the gate, regenerates the GitHub wiki from `docs/`.

Tests that need `chdman` no-op when it is absent, so the unit suites only run chdman validation
on Windows; the quick battle job always passes the checked-in `CHDSharpTester/chdman.exe`
explicitly. CI sets `CHDSHARP_NO_BUG_REPORTS=1`/`CHDSHARP_NO_TELEMETRY=1` so test-spawned CLI
runs never reach the production bug-report API or usage stats. The same wiki step runs in
`release.yml` for tags, so code and wiki stay in sync.

`.github/workflows/pages.yml` owns the documentation site: it builds the Jekyll guides plus the
DocFX API reference (`/api/`, from `CHDSharpLib` XML docs, DocFX pinned in
`.config/dotnet-tools.json`, driven by `scripts/build-api-docs.ps1`) and deploys the combined
artifact with `actions/deploy-pages`. GitHub Pages is configured with `build_type: workflow`;
there is no legacy `pages-build-deployment` build any more.

## Security

- CodeQL (`.github/workflows/codeql.yml`), Dependency Review
  (`.github/workflows/dependency-review.yml`), and OpenSSF Scorecard
  (`.github/workflows/scorecard.yml`) run in CI; Dependabot is configured in
  `.github/dependabot.yml`. Dependency Review self-skips with a warning when the repository
  dependency graph is disabled (GitHub exposes no API to enable it for user-owned repos - it is a
  Settings > Code security and analysis toggle); the enforcement returns as soon as it is on.
- Repository settings: Dependabot alerts/security updates, secret scanning with push protection,
  private vulnerability reporting, read-only default workflow permissions, and mandatory
  full-SHA action pinning with GitHub-owned/verified actions only.
- `SECURITY.md` is the vulnerability-reporting policy. Never commit secrets; keep the CLI and
  tests opt-out-aware (`CHDSHARP_NO_BUG_REPORTS`, `CHDSHARP_NO_TELEMETRY`).
- `NuGetAuditMode=all` in `Directory.Build.props` plus `-warnaserror` in CI fails the build on
  known vulnerable direct or transitive packages.
