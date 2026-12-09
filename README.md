[![CI](https://github.com/purelogiccode/CHDSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/purelogiccode/CHDSharp/actions/workflows/ci.yml)
[![CodeQL](https://github.com/purelogiccode/CHDSharp/actions/workflows/codeql.yml/badge.svg)](https://github.com/purelogiccode/CHDSharp/actions/workflows/codeql.yml)
[![OpenSSF Scorecard](https://api.securityscorecards.dev/projects/github.com/purelogiccode/CHDSharp/badge)](https://securityscorecards.dev/viewer/?uri=github.com/purelogiccode/CHDSharp)
[![Security Policy](https://img.shields.io/badge/security-policy-blue)](https://github.com/purelogiccode/CHDSharp/security/policy)
[![Dependabot](https://img.shields.io/badge/dependabot-enabled-brightgreen?logo=dependabot)](https://github.com/purelogiccode/CHDSharp/blob/main/.github/dependabot.yml)
[![GitHub issues](https://img.shields.io/github/issues/purelogiccode/CHDSharp)](https://github.com/purelogiccode/CHDSharp/issues)
[![Last commit](https://img.shields.io/github/last-commit/purelogiccode/CHDSharp)](https://github.com/purelogiccode/CHDSharp/commits/main)
[![GitHub contributors](https://img.shields.io/github/contributors/purelogiccode/CHDSharp)](https://github.com/purelogiccode/CHDSharp/graphs/contributors)
[![GitHub stars](https://img.shields.io/github/stars/purelogiccode/CHDSharp?style=social)](https://github.com/purelogiccode/CHDSharp/stargazers)
[![Release](https://img.shields.io/github/v/release/purelogiccode/CHDSharp?color=blue)](https://github.com/purelogiccode/CHDSharp/releases/latest)
[![NuGet CHDSharp](https://img.shields.io/nuget/v/CHDSharp?label=nuget%20chdsharp&color=blue)](https://www.nuget.org/packages/CHDSharp/)
[![NuGet CHDSharp.Cli](https://img.shields.io/nuget/v/CHDSharp.Cli?label=nuget%20chdsharp.cli&color=blue)](https://www.nuget.org/packages/CHDSharp.Cli/)
[![.NET](https://img.shields.io/badge/.NET-8.0_|_9.0_|_10.0_|_11.0-blueviolet)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows_|_Linux_|_macOS-lightgrey)](#building)
[![chdman parity](https://img.shields.io/badge/chdman%20parity-100%25%20byte--identical-brightgreen)](docs/chdman-parity.md)
[![License](https://img.shields.io/badge/license-MIT_%2B_LGPL--2.1_component-blue)](LICENSE.txt)
[![Tests](https://img.shields.io/badge/tests-xUnit-brightgreen)](#tests)

# CHDSharp

**Pure C# CHD (Compressed Hunks of Data) reader and writer** — the disk-image format used by [MAME](https://www.mamedev.org/) for arcade hard disks, CD/GD-ROMs, DVDs, and laserdisc A/V content.

Supports every CHD format version (V1–V5), all 10 compression codecs, parent/child differential chains, parallel verification, metadata, extraction, and CHD creation — with **zero native dependencies** and a **100% byte-for-byte match with MAME `chdman`**.

> Fork of [RomVault/CHDSharp](https://github.com/RomVault/CHDSharp) by [Gordon Jefferyes](https://github.com/gjefferyes) — extended with Zstd, AVHuff, V5 compressed maps, random access, async APIs, parent/child chaining, parallel verification, seekable stream, span reads, read-ahead decompression, lazy parent resolution, encoding capabilities, and a comprehensive test suite.

---

## What's New in v1.7.4

- **chdman read-path parity** - a `COMPRESSION_SELF` hunk is now resolved recursively like chdman's `read_hunk`, including a SELF entry that references a `PARENT` entry. Such a map previously returned `Chderrdecompressionerror` ("Failed to read hunk N ... Decompression failed") and made a chdman-equivalent copy fail; chdman 0.289 copies the same file successfully.
- **I/O failures are read errors** - a file read failure while loading compressed hunk data now returns `Chderrreaderror` (chdman propagates its `file_read` error) instead of blaming the codec with `Chderrdecompressionerror`, in the sync, async and concurrent paths.
- **Actionable copy failures** - `ChdEncoder.Copy` names the failing hunk's codec and includes the codec diagnostic (for example a CRC16 mismatch) in its `InvalidDataException`, instead of a bare error code.
- **No encoder output changes** - 4,227 library tests + 456 encoder tests on `net11.0`, 905/905 quick `chdman` parity checks, `jb inspectcode` 0 findings.

## What's New in v1.7.3

- **CLI .NET tool** - the CLI is also published as `CHDSharp.Cli`: install it with `dotnet tool install --global CHDSharp.Cli` and run `chdsharp`. The package targets all four TFMs, bundles every managed dependency, and is packed, pushed and attested by the release workflow alongside `CHDSharp`.
- **Windows winget manifests** - `PureLogicCode.CHDSharp` manifests are generated from the Windows bundles and submitted to `microsoft/winget-pkgs`; `winget install PureLogicCode.CHDSharp` becomes available after review.
- **CI and test stability** - the package job verifies both packages, checks the tool layout for every TFM and smoke-installs the tool; the logger-capture tests are serialized, removing the Ubuntu `net10.0` flake.
- **Verification** - 4,223 library tests + 456 encoder tests on each of the four target frameworks (18,716 total), `jb inspectcode` 0 findings, CI `chdman` parity smoke passed. No public API or encoder-output changes.

## What's New in v1.7.2

- **Expected input diagnostics stay out of the Bug Report API** - a child CHD opened without its parent, a corrupt or unsupported header/map, and an unknown version are now tagged with the library's `UserError` scope. The CLI and Tester bug-report sinks skip them, so expected input problems no longer arrive as application defects, while the console and rolling file log keep the warning. Decompression and full-image hash failures remain reportable.
- **Tooling** - `Meziantou.Analyzer 3.0.342` and SHA-pinned GitHub Actions updates for `ruby/setup-ruby`, `actions/dependency-review-action` and `ossf/scorecard-action`.
- **Verification** - 4,223 library tests + 456 encoder tests on each of the four target frameworks (18,716 total), `jb inspectcode` 0 findings, CI `chdman` parity smoke passed. No public API or encoder-output changes.

## What's New in v1.7.0

- **.NET 11 and C# 15** - every project now multi-targets `net8.0`/`net9.0`/`net10.0`/`net11.0` (`net11.0-windows` for the WPF tester) and builds with `LangVersion 15`. The NuGet package includes `net11.0` assemblies for the library and all vendored codecs. Runtime packages (`Microsoft.Extensions.Logging.Abstractions`, `System.IO.Hashing`) are 11.0.0; their `netstandard2.0` assets keep the `net8.0`/`net9.0` targets working.
- **Native CLI bundles** - Windows ships `.zip`, Linux ships `.tar.gz` and macOS ships `.dmg`. The update check resolves the correct extension per platform, and the release workflow builds each platform's bundles on its native runner.
- **Tooling** - Dependabot updates for GitHub Actions, `Meziantou.Analyzer 3.0.339` and `xunit.v3 4.0.3`; the Pages workflow now uses the .NET 11 SDK so DocFX keeps building against `net11.0`.
- **Verification** - 4,220 library tests + 455 encoder tests on each of the four target frameworks (18,700 total), `jb inspectcode` 0 findings, quick battle harness 905/905 checks. No public API or encoder-output changes.

## What's New in v1.6.3

- **Expected `createcd` input errors stay out of the Bug Report API** - malformed ISO/CUE/GDI/TOC files, truncated BIN/WAV sources and missing referenced files are now logged through `logger.UserError(...)`. The console text and exit code are unchanged (the same input is rejected by `chdman` too), but these diagnostics are no longer POSTed as application defects. Other I/O and runtime failures are still reported.
- **Vendored codecs are explicitly frozen** - `AGENTS.md` now states that `VendoredFlac`, `VendoredLZMA`, `VendoredZLib` and `VendoredZSTD` stay byte-for-byte verbatim for `chdman` parity and may only be edited when strictly necessary, never to satisfy an analyzer or InspectCode finding.
- **Verification** - 4,220 library tests + 455 encoder tests on each of `net8.0`/`net9.0`/`net10.0`, `jb inspectcode` 0 findings, quick battle harness 905/905 checks. No public API or encoder-output changes.

## What's New in v1.6.2

- **Extraction failures keep their real cause** - the extraction writers no longer flatten every exception to `Chderrwriteerror`. The underlying exception is logged at warning level, data/codec failures return `Chderrdecompressionerror`, and genuine output I/O failures return `Chderrwriteerror`. This is the fix behind the opaque `track N: Chderrwriteerror` reports.
- **Read-ahead teardown no longer races a cached hunk** - `ReadAheadManager.TryGet` and `Clear` tolerate a semaphore disposed between cache removal and permit release, so teardown cannot throw `ObjectDisposedException`.
- **Damaged GD-ROM metadata returns an error instead of crashing** - `ExtractToDirectoryWithReporting` returns `Chderrinvaliddata` when a GD-ROM CHD yields no tracks.
- **No encoder output changes** - quick battle harness 3,174/3,174 checks, byte-identical to `chdman` 0.289; CD (V3/V4/V5, cdfl/cdlz/cdzl/cdzs/default) and synthetic GD-ROM GDI extraction verified byte-identical to `chdman extractcd`.
- **Verification** - 4,219 library tests + 455 encoder tests, `jb inspectcode` 0 findings.

## What's New in v1.6.1

- **The bug-report API only receives real bugs** - expected user/usage errors are tagged via `logger.UserError(...)` and stay in the console and file logs without being posted as defects. That covers bad flags, invalid numbers, missing paths, sector-misaligned input, an existing output without `--force`, overridden format options and unsupported combinations (216 call sites). Genuine failures (`Open failed`, `* failed: {Message}`, verification and extraction failures) are still reported.
- **Generated API reference** - the docs site now publishes a per-member DocFX reference at [purelogiccode.github.io/CHDSharp/api/](https://purelogiccode.github.io/CHDSharp/api/), rebuilt on every push to `main`, with DocFX pinned in `.config/dotnet-tools.json` and driven by `scripts/build-api-docs.ps1`.
- **Pages deploy via Actions** - a new `Pages` workflow builds the Jekyll guides and the DocFX reference into one artifact and deploys it, replacing the legacy Pages rebuild request.
- **Cleaner XML docs** - 14 duplicate `<param>` blocks in `CHD.cs` were removed; DocFX metadata builds with 0 warnings.
- **Verification** - `CI gate` green across `net8.0`/`net9.0`/`net10.0`, `jb inspectcode` 0 findings, quick battle harness 905/905 checks.

## What's New in v1.6.0

- **Read-ahead teardown is non-blocking** - `Dispose()` and `ConfigureReadAhead(0)` no longer wait for in-flight reads, and duplicate in-flight hunks can no longer leak a semaphore permit. Shutdown cancellation is no longer logged as a decompression failure.
- **Truncated CD sources now identify the failure** - a short read reports the track, frame, logical frame, source offset, sector size, bytes needed/read and the file length.
- **Full CI and supply-chain hardening** - a single `CI gate` adds InspectCode, packaging, coverage, docs build and a `chdman` parity smoke; CodeQL (C# + Actions), Dependency Review, OpenSSF Scorecard, Dependabot, NuGet audit, SHA-pinned actions, secret scanning with push protection, private vulnerability reporting, and provenance-attested releases.
- **Verification** - 14,013/14,013 tests across `net8.0`/`net9.0`/`net10.0` (4,216 library + 455 encoder per target framework); full battle harness 3,174/3,174 checks; `jb inspectcode` 0 findings.

## What's New in v1.5.2

- **Zero code-inspection warnings** - `jb inspectcode` now reports no warnings or errors for the whole solution (308 before). The vendored codec sources are excluded from style inspections in `.editorconfig` and remain untouched for `chdman` parity; the first-party fixes removed redundant null checks and dead tester state.
- **CI deploys the docs** - after the three-OS build/test matrix passes on `main`, CI regenerates the GitHub wiki from `docs/` and requests a Pages rebuild; the tag pipeline does the same on every release.
- **Dark docs theme and badge rows** - the documentation site is dark by default with a persisted light/dark toggle, and every README starts with its badge row.
- **Verification** - full `dotnet test` across `net8.0`/`net9.0`/`net10.0`: 14,004/14,004 passed; full battle harness: 3,174/3,174 checks, byte-identical `chdman` output.

## What's New in v1.5.1

- **Single-bin multisession cues with an unusable lead-out now encode exactly like chdman** - a `REM LEAD-OUT` at or before the session's last track (`REM LEAD-OUT 00:00:00` is common in real IsoBuster/ImgBurn rips) used to trim the track to a negative length and abort (`the session lead-out values leave a negative length (-11400 frames)`). MAME compares a `uint32_t` frame count against a signed `int32_t` end frame, so the negative value wraps and the trim is skipped; the parser now performs the same unsigned comparison. Byte-identical to `chdman createcd` on the three reported failure shapes.
- **A pad larger than its track no longer zeroes the track** - the CD reader now mirrors chdman's unsigned pad offset (`chdman.cpp:471-472`): when the pad is larger than the track the offset wraps below the track start, the pad region is unreachable, and every frame is read from the source file. The GD-ROM data/pad/split ordering now matches chdman as well.
- **Verification** - 3 new `chdman createcd` byte-parity fixtures plus parser regression tests; `CHDSharpEncoderTest` 454/454, `CHDSharpTest` 4214/4214, battle harness `--quick` 905/905 checks.

## What's New in v1.5.0

- **First fully automated release** - one tag builds the six platform bundles, the GitHub release, the NuGet package, the wiki and the docs site (see `.github/workflows/release.yml` and `scripts/package-release.ps1`).
- **Fixed built-in update check** - the CLI now links directly to the bundle for your platform (`CHDSharp_<os>-<arch>_v<version>.zip`); it previously looked up an asset name that could never match and always fell back to the releases page.
- **Download the CLI** - bundles for Windows/Linux/macOS on x64 and ARM64 are attached to every [release](https://github.com/purelogiccode/CHDSharp/releases/latest); each contains a framework-dependent single-file binary plus `LICENSE.txt`, `README.md` and `WhatsNew.md` (requires the .NET 10 runtime).
- **Documentation** - the `docs/` folder is now published twice: as the [documentation site](https://purelogiccode.github.io/CHDSharp/) and as the [GitHub wiki](https://github.com/purelogiccode/CHDSharp/wiki), both with the same side menu; dark theme by default.
- **Housekeeping** - test-spawned CLI runs no longer file bug reports; badges on every README.

## What's New in v1.4.5

- **Multisession cue parity** - ports MAME's `REM SESSION` / `REM LEAD-IN` / `REM LEAD-OUT` / session-pregap layout rules (IsoBuster/ImgBurn single-bin trim + zero-filled inter-session gaps, Redump/DiscImageCreator synthesized lead-in/out and `.img` heuristic). Multisession cues now produce byte-identical CHDs to `chdman createcd`; malformed lead-out values are rejected with a clear error instead of being encoded as a wrong image. Verification: 3 chdman byte-parity fixtures + unit tests, suite 451/451.

## What's New in v1.4.4

- **Redump multi-cue Dreamcast parity** - a `.cue` with `REM SINGLE-DENSITY AREA` / `REM HIGH-DENSITY AREA` markers (MAME's `is_gdicue`) now gets the full GD-ROM layout: pregaps move onto the previous track as split regions, the last single-density track pads up to LBA 45000, and the CHD is written with `CHGD` metadata. Verified byte-identical to `chdman createcd` on a real 1.19 GB Redump multi-cue, with a byte-perfect `chdman extractcd` round-trip of all three tracks.
- **cdrdao TOC `START` parity** - a bare `START` line (cdrdao's documented form) is now accepted as "no pregap", matching MAME 0.289's `parse_toc` exactly (`msf_to_frames("")` is 0). Previously it threw `Malformed START command`, failing cdrdao `.toc` files that `chdman` converts fine. Locked down with a parse regression test and byte-parity tests against `chdman createcd` for both `START` and `START 00:00:00`.

## What's New in v1.4.3

Consolidates all changes since v1.4.2 - the last chdman byte-parity gaps are closed:

- **Partial-tail raw-encode fix** - `EncodeRaw`/`createraw` on inputs of ≥ 513 hunks whose length is not hunk-aligned could produce a self-consistent-but-wrong CHD (stale compression ring-buffer slots). Fixed and locked down with guardrail tests: a synthetic probe, partial-last-hunk unit tests, and a resized long-tail battle case.
- **FLAC encoder byte parity** - fixed-predictor analysis window + native `cosf` tukey-window rounding. The vendored FLAC encode is now byte-identical to `chdman` on the verification corpora: a 7.8 GB XGD2 image (1,912,816 hunks, default codec list), a 100 MB partial-tail slice, and three single-hunk repros.
- **Earlier byte-parity fixes in the cycle** - stale work-buffer tail + LZMA match-finder insert parity.
- **Diagnostics** - detailed decompression-failure messages (hunk index, codec, CRC/truncation reasons) and chdman-style progress + speed-meter output.
- **Tooling** - `CHDBattleTest` merged into a single `CHDSharpBattleTest` harness (3174/3174 vs MAME 0.289); analyzer/style hardening (regex timeouts, `CultureInfo` fixes); new benchmark suite covering all 11 codecs (decode + encode) and a chdman comparison harness.
- **Status** - `CHDSharpTest` 12,648/12,648 (1,308/1,308 per-TFM aggregate), `CHDSharpBattleTest` 3174/3174.

## What's New in v1.4.2

- **Final `chdman` parity** — closes the last byte-parity gaps against MAME 0.289 (battle harness still green, 2907/2907 synthetic + 3003/3003 real-world):
  - LZMA raw-encode now replicates `chd.cpp`'s 1 MiB compression work buffer exactly — partial final hunks keep the stale slot bytes from the previous cycle and fold into the raw SHA-1 (hash-update-order parity).
  - `createhd` size parsing matches `chdman` (`sscanf %I64u` leading digits only — `"512K"` = 512 bytes) and small sizes round **up** to the guessed-CHS product.
  - Laserdisc `createld`/`extractld` AVI output is now byte-identical.
  - Strict `info`/`verify` option validation (duplicate `-i`, per-command sets) with `chdman`-consistent exit codes; DVD metadata corrected to the single-NUL byte payload (std::string `length()+1`).
- **CLI fixes** — `createraw` accepts `--hunk-size`/`--unit-size` aliases, `extractcd` `%t` template regex fixed, corrected `hash` help texts, and a new full CLI reference (`docs/cli-commands.md`).
- **Docs** — CHD format history added to `docs/chd-format.md`, wiki home updated, docs URL fixed.

## What's New in v1.4.1

- **Complete `chdman` parity** — all 16 audited discrepancies (D1–D16) plus EdgeGaps §1–§3 fixed and verified against MAME 0.289. Battle-test still green (2907/2907 synthetic + 3003/3003 real-world). Highlights:
  - `createhd -i` now writes correct `GDDD` geometry, `createhd --ident` CHS extraction, blank `none` enforcement, and `guess_chs` parity.
  - `extractcd` now defaults to cooked sectors and matches `chdman` for all 43 CDs + 3 GD-ROMs; GD-ROM Redump `has_physical_pregap` / `SINGLE-DENSITY` / `HIGH-DENSITY` handling is now exact.
  - `copy` per-type default codecs (`lzma,zlib,huff,flac` vs `cdlz,cdzl,cdfl` vs `avhu`) and parent hunk-size inheritance/factor checks.
  - `DVD ` metadata now empty (length 0), 32 MiB aligned extraction with correct audio byte-swap, and `addmeta --valuetext` no trailing NUL — all matching `chdman`.
  - CLI option parsing is now `chdman`-strict (unknown/duplicate/missing, per-command valid sets, `isb`/`ish`/`ib`/`ih` exclusion, trailing `B` handling).
- **New CHD Deep Reference** — `docs/chd-deep-reference.md` audited against MAME 0.289 and the library, with 9 `⚠ Correction`s vs the old reference.
- **Tooling** — `Meziantou.Analyzer 3.0.190`, zero warnings, targets `net8.0` / `net9.0` / `net10.0`.

## What's New in v1.4.0

- **Full `chdman` CLI argument parity** — the CLI (`CHDSharp`) accepts every `chdman` subcommand: `info`, `verify`, `createraw`, `createhd`, `createcd`, `createdvd`, `createld`, `extractraw`, `extracthd`, `extractcd`, `extractdvd`, `extractld`, `copy`, `addmeta`, `delmeta`, `dumpmeta`, `listtemplates`.
- **Full `chdman` battle-test parity (2611/2611 + 3003/3003)** — the new `CHDSharpBattleTest` harness cross-checks the decoder and encoder against `chdman.exe` on deterministic and real-world CHD corpora.
- **Byte-for-byte parity for *every* codec** — including `createld` (AVHuff), `cdzs`, and `zstd`.
- **Zero native dependencies** — `VendoredZSTD` (a pure C# port of MAME's zstd 1.5.5) replaces the `ZstdSharp.Port` package, and every compression codec is vendored in pure C#. The only runtime NuGet dependency is the optional `Microsoft.Extensions.Logging.Abstractions` logging abstraction.
- **38 bugs fixed** from a deep code review.

See [docs/ReleaseNotes.md](docs/ReleaseNotes.md) for the full changelog.

---

## Installation

```bash
# .NET library
dotnet add package CHDSharp

# CLI as a .NET tool (Windows, Linux, macOS)
dotnet tool install --global CHDSharp.Cli
chdsharp help

# Windows CLI via winget (manifest submitted; available after review)
winget install PureLogicCode.CHDSharp
```

Targets `net8.0`, `net9.0`, `net10.0`, and `net11.0`. Zero native dependencies — every codec (zlib, lzma, huffman, flac, zstd, AVHuff) is implemented in pure C#.

Both packages are published on NuGet: [`CHDSharp`](https://www.nuget.org/packages/CHDSharp/) for the library and [`CHDSharp.Cli`](https://www.nuget.org/packages/CHDSharp.Cli/) for the CLI .NET tool. `CHDSharp.Cli` bundles every managed dependency and runs on Windows, Linux and macOS wherever a compatible .NET runtime is installed.

Prebuilt CLI bundles for Windows, Linux and macOS (x64 + ARM64) are attached to each [release](https://github.com/purelogiccode/CHDSharp/releases/latest) — framework-dependent single-file binaries that require the [.NET 11 runtime](https://dotnet.microsoft.com/download/dotnet/11.0). Windows bundles are `.zip`, Linux bundles are `.tar.gz` and macOS bundles are `.dmg`; each contains `LICENSE.txt`, `README.md`, `README.txt` and `WhatsNew.md`. See [WhatsNew.md](WhatsNew.md) for what changed in the latest release.

---

## Quick Start

### Reading CHDs

```csharp
using CHDSharp;
using CHDSharp.Models;

// Quick check: is this a valid CHD?
if (Chd.IsChdFile("game.chd", out uint version))
    Console.WriteLine($"Detected CHD version {version}");

// Read the header without opening the full file
var headerResult = Chd.ReadHeader("game.chd");
if (headerResult.IsSuccess)
{
    Console.WriteLine($"Version: {headerResult.Header.Version}");
    Console.WriteLine($"Hunk size: {headerResult.Header.HunkBytes} bytes");
    Console.WriteLine($"Total size: {headerResult.Header.TotalBytes} bytes");
    Console.WriteLine($"SHA-1: {headerResult.Header.Sha1Hex}");
}

// Full verification (parallel, deep decompress every hunk)
using var stream = File.OpenRead("game.chd");
var result = Chd.CheckFile(stream, "game.chd", deepCheck: true);
Console.WriteLine(result.IsSuccess
    ? $"V{result.Version}  SHA1: {result.Sha1Hex}"
    : $"Error: {result.Error.GetMessage()}");
```

### Random Access

```csharp
var err = ChdFile.Open("game.chd", out var chd);
using (chd)
{
    // Inspect metadata (game name, disc label, etc.)
    foreach (var meta in chd.Metadata)
        Console.WriteLine(meta);  // e.g. "GAME: gauntlet"

    // Parse CD/GD-ROM track layout (TOC)
    if (chd.Tracks is { } tracks)
        foreach (var track in tracks)
            Console.WriteLine($"Track {track.TrackNumber}: {track.GetTypeString()}");

    // Read hunk #42
    var hunk = new byte[chd.HunkBytes];
    chd.ReadHunk(42, hunk);

    // Read arbitrary byte range (crosses hunk boundaries automatically)
    var buf = new byte[1024];
    chd.Read(offset: 0x10000, buf, 0, buf.Length);

    // Decompress the entire image at once
    chd.ReadAllBytes(out var image);

    // Zero-copy Span<byte> reads
    Span<byte> span = stackalloc byte[512];
    chd.ReadHunk(0, span);
    chd.Read(0x1000, span, span.Length);
}
```

### Seekable Stream

```csharp
var err = ChdFile.Open("game.chd", out var chd);
using (chd)
{
    using var stream = chd.OpenAsStream();
    stream.Seek(0x10000, SeekOrigin.Current);
    var buffer = new byte[4096];
    stream.Read(buffer, 0, buffer.Length);
}
```

### Async API

```csharp
var (_, chd) = await ChdFile.OpenAsync("game.chd");
await using (chd)
{
    var hunk = new byte[chd.HunkBytes];
    await chd.ReadHunkAsync(0, hunk);

    var buf = new byte[1024];
    await chd.ReadAsync(0x10000, buf, 0, buf.Length);
}
```

### Parent/Child CHDs

```csharp
// Verify a child CHD against its parent
var result = Chd.CheckFileWithParent("child.chd", "parent.chd");

// Open with parent
var err = ChdFile.Open("child.chd", out var child, parentPath: "parent.chd");
using (child)
{
    child.ReadAllBytes(out var image);
}

// Lazy parent resolution (resolve by hash on first read)
var (_, lazyChd) = ChdFile.Open("child.chd", out var chd2,
    parentResolver: hash => FindParentByHash(hash));
```

### CD Sector Reads

```csharp
var err = ChdFile.Open("game.chd", out var chd);
using (chd)
{
    // Read by LBA (Logical Block Address)
    var sector = new byte[2352]; // raw CD sector
    chd.ReadSector(0, sector);

    // Read by MSF (Minute:Second:Frame, BCD format)
    chd.ReadSectorMsf(0x000200, sector); // 00:02:00

    // Read full 2448-byte frame (2352 data + 96 subchannel)
    var frame = new byte[2448];
    chd.ReadFrame(0, frame);

    // Convert between MSF and LBA
    int lba = CdRomAddress.MsfToLba(0x000200);
    uint msf = CdRomAddress.LbaToMsf(lba);
}
```

### Progress Reporting & Cancellation

```csharp
using var cts = new CancellationTokenSource();

var progress = new Progress<ChdProgress>(p =>
    Console.WriteLine($"Verified {p.HunksProcessed}/{p.TotalHunks} hunks"));

var result = Chd.CheckFile("game.chd", deepCheck: true,
    progress: progress, cancellationToken: cts.Token);
```

---

## Writing CHDs (Encoding)

The encoder is part of the same library — no separate package needed.

### Raw Binary → CHD

```csharp
using CHDSharp.Encoder;

// Simplest form — default codec (zlib), auto hunk/unit sizes
ChdEncoder.EncodeRaw("game.bin", "game.chd");

// Custom codecs (tried per hunk; smallest output wins)
ChdEncoder.EncodeRaw("game.bin", "game.chd",
    codecTags: ChdCodecs.ParseCodecTags("zlib,zstd,lzma"));

// Custom hunk/unit sizes
ChdEncoder.EncodeRaw("game.bin", "game.chd",
    hunkBytes: 65536, unitBytes: 4096);

// Uncompressed CHD (-c none)
ChdEncoder.EncodeRaw("game.bin", "game.chd",
    codecTags: [CodecTags.None]);
```

### CD Image → CHD

```csharp
// From CUE sheet
ChdEncoder.EncodeCd("game.cue", "game.chd");

// From GDI, ISO, TOC, or NRG
ChdEncoder.EncodeCd("game.gdi", "game.chd");
ChdEncoder.EncodeCd("game.iso", "game.chd");
```

### Blank HD CHD

```csharp
// Zero-filled CHD with auto-derived CHS geometry
ChdEncoder.CreateBlank("blank.chd", 100 * 1024 * 1024UL); // 100 MB

// Explicit CHS geometry
ChdEncoder.CreateBlankWithChs("blank.chd",
    cylinders: 1024, heads: 16, sectors: 63, sectorSize: 512);
```

### Re-compress Existing CHD

```csharp
// Re-compress with Zstd
ChdEncoder.Copy("old.chd", "new.chd",
    codecTags: [CodecTags.Zstd]);

// Preserve legacy metadata (no upgrade)
ChdEncoder.Copy("old.chd", "new.chd",
    codecTags: [CodecTags.Zstd],
    options: new ChdEncodeOptions { NoMetadataUpgrade = true });
```

### Delta (Parent) CHD

```csharp
// Create a differential child against a parent
ChdEncoder.EncodeRaw("game.bin", "game.chd",
    options: new ChdEncodeOptions { ParentPath = "base.chd" });
```

### Progress Reporting During Encoding

```csharp
var options = new ChdEncodeOptions
{
    TaskCount = 8,
    HunkCompleted = p => Console.WriteLine(
        $"hunk {p.HunkIndex,6}/{p.HunkCount}  {p.CodecName,-5} " +
        $"{p.RawBytes,8} -> {p.StoredBytes,8} B  ({p.Ratio:P1})")
};

ChdEncoder.EncodeRaw("game.bin", "game.chd", options: options);
```

### CLI Encoding

```bash
# Raw binary -> CHD
CHDSharp createraw -o out.chd -i in.bin [-c zlib,zstd,lzma,none] [-hs 65536] [-us 4096] [-np 8] [-op parent.chd] [-v]

# CD image -> CHD (CUE/GDI/ISO/TOC/NRG)
CHDSharp createcd -o out.chd -i in.cue [-c zlib,zstd,lzma,none] [-np 8] [-op parent.chd] [-v]

# Blank HD CHD
CHDSharp createhd -o out.chd --size 104857600 [-chs 1024,16,63] [-ss 512] [-c zlib] [-v]

# DVD CHD
CHDSharp createdvd -o out.chd -i in.iso [-c lzma,zlib,huff,flac] [-v]

# Re-compress an existing CHD
CHDSharp copy -o out.chd -i in.chd [-c zlib,zstd,lzma,none] [-np 8] [-ip parent.chd] [-op parent.chd] [-v]
```

`-np N` sets the parallel worker count (1-64, default 8): it tunes encode/verify *speed*
only and never changes the output bytes — any value keeps the byte-for-byte `chdman`
parity. (`chdman`'s own compression queue caps at 16 workers and its `verify` is
single-threaded.)

---

## Features

### Reading

- **Any CHD, any version** — V1–V5 headers, every internal map format (self-hunk dedup, CRC32 maps, CRC16/compressed/RLE maps, uncompressed V5 maps, unit-based parent references)
- **All 10 codecs** — zlib, lzma, huffman, flac, zstd, AVHuff, plus the four CD-aware variants (`cdzl`, `cdlz`, `cdfl`, `cdzs`) with ECC/sync regeneration
- **Random access** — `ReadHunk()`, `Read()` (byte ranges across hunk boundaries), `EnumerateHunks()`, `ReadAllBytes()`
- **LBA/MSF sector reads** — `ReadSector()`, `ReadSectorMsf()`, and `ReadFrame()` address CD/GD-ROM sectors or full 2448-byte frames by logical block address
- **Async API** — `OpenAsync`, `ReadHunkAsync`, `ReadAsync`, `IAsyncDisposable`
- **Seekable stream** — `OpenAsStream()` returns a read-only, seekable `Stream` over the decompressed image
- **Span\<byte\> reads** — `ReadHunk(uint, Span<byte>)` and `Read(ulong, Span<byte>, int)` for zero-copy paths
- **Read-ahead decompression** — `ConfigureReadAhead(int)` enables background pre-decompression of upcoming hunks
- **Lazy parent resolution** — `ParentResolver` callback resolves parents by SHA1/MD5 hash on first read
- **Header DTO without opening** — `Chd.ReadHeader()` returns the full parsed header without keeping the file open
- **Parallel verification** — multi-threaded `CheckFile()` with bounded memory and configurable worker count
- **Parent/child chains** — transparent differential CHD support with wrong-parent detection
- **Metadata** — tag/index query API (`GetMetadata`) plus the full entry list; IDNT (ATA IDENTIFY), KEY (encryption), CIS (PCMCIA) metadata support
- **Track info & extraction** — CD/GD-ROM TOC parsing (`ChdTrackInfo`), CUE/GDI descriptor generation, whole-image extraction (`.bin`/`.cue`, `.iso`, `.img`, `.raw`, `.gdi`)
- **Platform/game detection** — 11 systems (PS1, Saturn, Dreamcast, etc.)
- **Pluggable logging** — `Microsoft.Extensions.Logging` integration, silent by default

### Writing

- **Raw binary → CHD** — `ChdEncoder.EncodeRaw()` with auto or custom hunk/unit sizes
- **CD image → CHD** — `ChdEncoder.EncodeCd()` from CUE, GDI, ISO, TOC, or NRG
- **Blank HD CHD** — `ChdEncoder.CreateBlank()` / `CreateBlankWithChs()` for zero-filled images
- **Re-compression** — `ChdEncoder.Copy()` re-compresses existing CHDs with new codecs
- **Delta children** — create differential CHDs against a parent (`-ip`)
- **All 10 codecs** — zlib, zstd, lzma, huff, flac, cdzl, cdlz, cdzs, cdfl, none; best-per-hunk selection
- **SELF deduplication** — COMPRESSION_SELF with SELF_0/SELF_1 map promotion
- **Metadata cloning** — all source entries preserved during copy
- **Metadata upgrade** — legacy CHCD/CHTR/CHGT → modern CHT2/CHGD during copy (matching chdman)
- **Parallel encoding** — 1–64 workers, deterministic output regardless of worker count
- **100% chdman match** — byte-identical output vs `chdman` for all codecs

---

## Support Matrix

### Format Versions

| Version | Header | Map | Status |
|---------|--------|-----|--------|
| V1 | 76 bytes | Self-hunk dedup | ✅ |
| V2 | 80 bytes | Self-hunk dedup | ✅ |
| V3 | 120 bytes | CRC32 map, self-hunk | ✅ |
| V4 | 108 bytes | CRC32 map, parent chain | ✅ |
| V5 | 124 bytes | CRC16 / compressed / RLE, parent/unit chain | ✅ |

### Codecs

| Codec | FourCC | CD Variant | Read | Write |
|-------|--------|------------|:----:|:-----:|
| Zlib (Deflate) | `zlib` | `cdzl` | ✅ | ✅ |
| LZMA | `lzma` | `cdlz` | ✅ | ✅ |
| Huffman | `huff` | — | ✅ | ✅ |
| FLAC | `flac` | `cdfl` | ✅ | ✅ |
| Zstd | `zstd` | `cdzs` | ✅ | ✅ |
| AVHuff | `avhu` | — | ✅ | ✅ |

---

## vs libchdr

| Feature | libchdr 0.3.0 (C) | CHDSharp (C#) |
|---------|:---:|:---:|
| V1–V5 headers | ✅ | ✅ |
| 9 of 10 codecs | ✅ | ✅ |
| AVHuff (`avhu`) | ❌ | ✅ |
| Parent/child chains | ✅ | ✅ |
| Random access | ✅ | ✅ |
| Byte-range reads | ❌ (hunk-only) | ✅ |
| LBA/MSF sector reads | ❌ | ✅ |
| Full-image verification | ❌ | ✅ parallel |
| Metadata read/write | ✅ / ❌ | ✅ / ✅ |
| Extraction | ❌ | ✅ |
| Async API | ❌ | ✅ |
| CHD creation | ❌ | ✅ |
| Native dependencies | zlib, LZMA SDK, zstd, dr_flac | **none** |

See [docs/libchdr-comparison.md](docs/libchdr-comparison.md) for the full parity analysis.

---

## Library Comparison

CHDSharp vs the two other independent CHD implementations, MAME's reference `chdman` (0.288), and libchdr 0.3.0.

| Capability | CHDSharp | chd-rs 0.3.4 (Rust) | CHDlite 0.2.1 (C++) | `chdman` (MAME) | libchdr 0.3.0 (C) |
|---|:---:|:---:|:---:|:---:|:---:|
| **Reading** | | | | | |
| Read V1–V5 | ✅ | ✅ | 🟡 V3–V5 | ✅ | ✅ |
| All 10 codecs (decode) | ✅ | ✅ | ✅ | ✅ | 🟡 9 of 10 |
| Parent/child chains | ✅ | ✅ | ✅ | ✅ | ✅ |
| Per-hunk CRC verification | ✅ | 🟡 opt-in | ✅ | ✅ | 🟡 |
| Full-image verify | ✅ parallel | 🟡 raw SHA1 | ✅ | ✅ | ❌ |
| Track/TOC parsing | ✅ | 🟡 | ✅ | ✅ | ❌ |
| **Writing** | | | | | |
| Write V5 | ✅ | ❌ | ✅ | ✅ | ❌ |
| All 10 codecs (encode) | ✅ | ❌ | ✅ | ✅ | ❌ |
| Delta/parent CHD | ✅ | ❌ | ✅ | ✅ | ❌ |
| CHD→CHD copy | ✅ | ❌ | ✅ | ✅ | ❌ |
| **API** | | | | | |
| Byte-range reads | ✅ | ✅ | ✅ | — | ❌ |
| LBA/MSF sector reads | ✅ | ❌ | ✅ | — | ❌ |
| Thread-safe random access | ✅ | ❌ | ❌ | — | ❌ |
| Async I/O | ✅ | ❌ | 🟡 | — | ❌ |
| Parallel verification | ✅ | ❌ | ❌ | ❌ | ❌ |
| Parallel encoding | ✅ | ❌ | ✅ | ✅ | ❌ |
| **Extras** | | | | | |
| Extraction | ✅ | 🟡 | ✅ | ✅ | ❌ |
| Platform detection | ✅ | ❌ | ✅ | ❌ | ❌ |
| Native dependencies | **none** | none | zlib-ng/zstd/lzma/flac | zlib/lzma/flac | zlib/LZMA/zstd/flac |

---

## Logging

By default the library is silent. Set `Chd.LoggerFactory` before any other call to enable logging:

```csharp
using Serilog;
using Serilog.Extensions.Logging;

Chd.LoggerFactory = new SerilogLoggerFactory(
    new LoggerConfiguration()
        .MinimumLevel.Debug()
        .WriteTo.Console()
        .CreateLogger());
```

The CLI (`CHDSharpCli`) and WPF tester (`CHDSharpTester`) always configure Serilog (console/debug + rolling-day file under `%LocalAppData%` + automatic `Warning`+ bug reports) — see [Logging](docs/logging.md).

---

## CLI

The CLI tool is named `CHDSharp` (e.g. `CHDSharp.exe` on Windows) and accepts the same subcommands as MAME's `chdman`:

```bash
# Display CHD information
CHDSharp info -i game.chd

# Verify a CHD
CHDSharp verify -i game.chd

# Create CHDs
CHDSharp createraw -o out.chd -i in.bin [-c zlib,zstd,lzma,none] [-hs 65536] [-us 4096] [-np 8] [-op parent.chd] [-v]
CHDSharp createcd -o out.chd -i in.cue [-c zlib,zstd,lzma,none] [-np 8] [-op parent.chd] [-v]
CHDSharp createhd -o out.chd --size N [-c zlib,zstd,lzma,none] [-chs C,H,S] [-ss N] [-np 8] [-v]
CHDSharp createdvd -o out.chd -i in.iso [-c lzma,zlib,huff,flac] [-v]
CHDSharp createld -o out.chd -i in.avi [-c avhu] [-v]

# Extract CHDs
CHDSharp extractraw -o out.bin -i in.chd
CHDSharp extractcd -o out.cue -i in.chd
CHDSharp extractdvd -o out.iso -i in.chd
CHDSharp extractld -o out.avi -i in.chd

# Re-compress
CHDSharp copy -o out.chd -i in.chd [-c zstd] [-ip parent.chd] [-op parent.chd]

# Metadata
CHDSharp addmeta -i game.chd -t GAME -vt "gauntlet"
CHDSharp delmeta -i game.chd -t GAME
CHDSharp dumpmeta -i game.chd -t GAME

# List hard disk templates
CHDSharp listtemplates

# Help
CHDSharp help
CHDSharp help createcd
```

Additional convenience commands (CHDSharp extensions):

```bash
# Verify all .chd files in directories (recursive)
CHDSharp D:\CHD

# Verify paths from a text file
CHDSharp --list chd_paths.txt

# Random-access self-test on a single CHD
CHDSharp --random game.chd

# Verify a child CHD against its parent
CHDSharp --parent child.chd parent.chd

# Print CD/GD-ROM table of contents
CHDSharp --toc game.chd

# Generate CUE sheet for CD CHDs
CHDSharp --cue game.chd

# Classify CHD media type
CHDSharp --classify game.chd

# Detect game platform
CHDSharp --detect game.chd

# Compute content hashes
CHDSharp --hash game.chd --hashes sha1,sha256,crc32 --result json

# Batch extract/create
CHDSharp --batch input-dir output-dir --action extract
```

---

## Documentation

The full wiki lives in [`docs/`](docs/README.md):

| Page | Description |
|------|-------------|
| [Getting Started](docs/getting-started.md) | Install, first program, CLI tour |
| [CHD Format Reference](docs/chd-format.md) | On-disk format: headers, maps, metadata, hashing |
| [Codecs](docs/codecs.md) | All 10 decompression codecs |
| [Architecture](docs/architecture.md) | Solution layout, library design, data flow |
| [API Reference](docs/api-reference.md) | Complete `Chd`, `ChdFile`, and all public models |
| [Encoder](docs/encoder.md) | CHD creation, codecs, dedup, chdman validation |
| [Verification](docs/verification.md) | Full/parallel and header-only verification |
| [Extraction](docs/extraction.md) | TOC parsing, CUE/GDI/ISO extraction |
| [Metadata](docs/metadata.md) | Reading and querying CHD metadata tags |
| [Parent/Child CHDs](docs/parent-child-chds.md) | Differential CHDs, unit-based references |
| [Performance](docs/performance.md) | Throughput, parallelism tuning, caching |
| [Testing](docs/testing.md) | The xUnit suite, corpus, generators |
| [Troubleshooting](docs/troubleshooting.md) | Common errors, known limitations |

---

## Tests

| Project | Type | Description |
|---------|------|-------------|
| `CHDSharpTest` | xUnit | Unit + corpus tests (4,223 tests per TFM, 30 CHD fixtures) |
| `CHDSharpEncoderTest` | xUnit | Encoder tests (456 tests, chdman cross-validation) |
| `CHDSharpBattleTest` | Console | Battle harness: 3,174/3,174 (synthetic) + 3003/3003 (real-world) checks vs `chdman` |
| `CHDSharpTester` | WPF | Interactive batch verification against `chdman` |
| `CHDSharpTestDataGeneration` | Console | Deterministic corpus generator |

```bash
# Run all tests
dotnet test

# Run only encoder tests
dotnet test CHDSharpEncoderTest/

# Run the chdman battle harness (requires chdman.exe)
dotnet run --project CHDSharpBattleTest

# Run large file integration tests
dotnet test CHDSharpEncoderTest/ --filter "FullyQualifiedName~LargeFileValidationTests"

# Regenerate corpus (requires chdman binaries)
dotnet run --project CHDSharpTestDataGeneration
```

---

## Building

```bash
git clone https://github.com/purelogiccode/CHDSharp.git
cd CHDSharp
dotnet build -c Release

# NuGet package
dotnet pack -c Release CHDSharpLib/

# ReSharper inspections (requires the JetBrains `jb` CLI); must report zero findings
jb inspectcode CSharp_CHDSharp.sln --severity=WARNING
```

Requires [.NET 11.0 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) or later. Works on Windows, Linux, and macOS.

---

## Project Layout

```
CHDSharp/
├── CHDSharpLib/            The library (NuGet: CHDSharp)
│   ├── CHD.cs              Main entry point (Chd class)
│   ├── CHDFile.cs          Random-access reader (ChdFile)
│   ├── CHDHeaders.cs       V1–V5 header parsing
│   ├── CHDReaders.cs       Codec decompression
│   ├── CHDMetaData.cs      Metadata read/write
│   ├── ChdTocParser.cs     CD/GD-ROM TOC parsing
│   ├── CueConverter.cs     CUE sheet generation
│   ├── DiscDetector.cs     Platform/game detection
│   ├── Encoder/            CHD creation (ChdEncoder)
│   │   ├── ChdEncoder.cs   Main encoder API
│   │   ├── ChdCodec.cs     Codec implementations
│   │   ├── HunkProcessor.cs Parallel compression pipeline
│   │   ├── MapCompressor.cs V5 compressed map writer
│   │   ├── ParentMap.cs    Delta/parent CHD support
│   │   ├── Models/         Encoder models (ChdEncodeOptions, etc.)
│   │   └── Interfaces/     IChdCodec interface
│   ├── Models/             Public models (ChdHeaderInfo, ChdError, etc.)
│   └── Utils/              Internal utilities (CRC, Huffman, BitStream)
├── CHDSharpCli/            CLI tool (binary: CHDSharp; .NET tool: CHDSharp.Cli)
├── CHDSharpTest/           Unit + corpus tests
├── CHDSharpEncoderTest/    Encoder tests
├── CHDSharpTester/         WPF interactive tester
├── CHDSharpTestDataGeneration/  Corpus generator
├── CHDSharpBench/          Benchmarks
├── CHDSharpBattleTest/     Battle test harness
├── VendoredZLib/           Pure C# zlib port
├── VendoredLZMA/           LZMA SDK C# port
├── VendoredFlac/           Pure C# FLAC encoder/decoder
└── VendoredZSTD/           Pure C# zstd 1.5.5 encoder/decoder (MAME parity)
```

---

## License

This is a combined work: the project code is **MIT**; `VendoredFlac` is **LGPL-2.1**; `VendoredZLib` is **zlib-licensed**; `VendoredLZMA` is **public domain**; `VendoredZSTD` is **MIT** (based on Facebook zstd, BSD-3-Clause). See [LICENSE.txt](LICENSE.txt) for the full third-party notice and obligations.

The `VendoredFlac` component (FLAC encoder/decoder) is based on [CUETools.Flake](https://github.com/gchudov/cuetools.net) and is licensed under the [GNU Lesser General Public License v2.1](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html). See [LICENSE.txt](LICENSE.txt) for full details.

### Special Thanks

**Gordon Jefferyes ([@gjefferyes](https://github.com/gjefferyes))** — the original author of [RomVault/CHDSharp](https://github.com/RomVault/CHDSharp), which this project is forked from. Gordon built the foundational C# CHD reader (V1–V5 headers, zlib/lzma/huffman/flac codecs, and a custom LZMA/FLAC stack).

**Peterson Fernandes ([@purelogiccode](https://github.com/purelogiccode))** — extended Gordon's reader into a full-featured library and toolchain. Peterson added the encoder subsystem, CLI (`CHDSharp`), NuGet package, VendoredZSTD (pure C# zstd 1.5.5), async/stream APIs, parent/child chaining, parallel verification and encoding, V5 compressed maps, DVD/GD-ROM/laserdisc support, platform detection, 100% `chdman` byte-parity (MAME 0.289), and a comprehensive test suite (4200+ unit tests, 2900+ battle checks).

### Acknowledgments

- **[MAME](https://www.mamedev.org/)** — CHD format specification and `chdman` reference implementation
- **[libchdr](https://github.com/rtissera/libchdr)** — C reference library by Romain Tisseraud
- **[ZstdSharp.Port](https://github.com/oleg-st/ZstdSharp)** — pure C# Zstd port by Oleg Stepanischev, vendored in-repo as `VendoredZSTD` (ZstdSharp **0.7.6** = libzstd **1.5.5** source); the port matches MAME's bundled zstd 1.5.5 frames byte-for-byte

---

* **Donate:** [support the developer](https://www.purelogiccode.com/donate)
* **Star this repo on [GitHub](https://github.com/purelogiccode/CHDSharp)**
