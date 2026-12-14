# CHDSharp v1.7.5 - What's New

**Released:** 2026-12-14 - [Full changelog](docs/ReleaseNotes.md) -
[NuGet](https://www.nuget.org/packages/CHDSharp/1.7.5) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.5)

CHDSharp v1.7.5 is a `chdman`-parity and concurrent-read performance release. No public API
signatures or `chdman` encoder outputs changed.

---

## Download (CLI)

| Platform | Bundle |
|----------|--------|
| Windows x64 | [`CHDSharp_win-x64_v1.7.5.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.5/CHDSharp_win-x64_v1.7.5.zip) |
| Windows ARM64 | [`CHDSharp_win-arm64_v1.7.5.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.5/CHDSharp_win-arm64_v1.7.5.zip) |
| Linux x64 | [`CHDSharp_linux-x64_v1.7.5.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.5/CHDSharp_linux-x64_v1.7.5.tar.gz) |
| Linux ARM64 | [`CHDSharp_linux-arm64_v1.7.5.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.5/CHDSharp_linux-arm64_v1.7.5.tar.gz) |
| macOS Intel | [`CHDSharp_osx-x64_v1.7.5.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.5/CHDSharp_osx-x64_v1.7.5.dmg) |
| macOS Apple Silicon | [`CHDSharp_osx-arm64_v1.7.5.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.5/CHDSharp_osx-arm64_v1.7.5.dmg) |

Every bundle contains a **framework-dependent single-file** `CHDSharp` / `CHDSharp.exe`
build (the .NET runtime is **not** embedded) plus `LICENSE.txt`, `README.md`, `README.txt`
and this document. The [.NET 11 runtime](https://dotnet.microsoft.com/download/dotnet/11.0)
is required.

The CLI is also available as a .NET tool on Windows, Linux and macOS:

```bash
dotnet tool install --global CHDSharp.Cli
chdsharp help
```

---

## CUE/GDI track numbering matches chdman

MAME `chdman` numbers the tracks it writes to CUE/GDI descriptors, extracted track filenames
(`%t`), and subcode warnings by **sequence position** (`tracknum + 1`), not by the `TRACK:`
number stored in the CHD metadata (`chdman.cpp:1536`, `:1567`, `:2774`). CHDSharp previously
used `track.TrackNumber` from the CHD metadata.

For a CHD whose metadata has a gap (for example tracks 1, 2, 4), CHDSharp generated a GDI with
a header of `3` but track lines `1`, `2`, `4`; feeding that descriptor back to the encoder
failed with:

```text
Track 4 is out of expected range of 1 to 3
```

`GenerateCueSheet`, `GenerateGdRomCueSheet`, `GenerateGdiDescriptor`, GD-ROM extraction
filenames and `TrackExtractResult.TrackNumber`, CLI GDI / split-bin / GD-ROM CUE extraction,
and the subcode-warning messages now use the track's sequence number (`index + 1`) like
`chdman`. Gapped metadata now produces a valid descriptor with header `N` and track lines
`1..N`, and round-trips through extraction and re-encoding. Regression tests cover CUE, GDI,
GD-ROM split CUE, extraction, and the `TrackExtractResult` numbering.

## Parallel reads of SELF-referenced blocks

Concurrent (`ReadHunkConcurrent`), read-ahead and asynchronous (`ReadHunkAsync`) reads of hunks
stored as `COMPRESSION_SELF` used to serialize on the referenced source block's lock, capping
throughput at serial speed for SELF-heavy CHDs.

When a caller-supplied compressed input buffer is present, concurrent readers now decompress
in parallel; only cache publication and release serialize on the map-entry lock, using
`Volatile` reads/writes and atomic `UseCount` updates. Sequential reads keep the original
locked path, and the output bytes and error codes are unchanged. Contributed by Ricardo
Escobar Barrios (#16).

## Documentation

- `README.md` and `CHDSharpLib/README.md` no longer duplicate the full release history; see
  [WhatsNew.md](WhatsNew.md) for latest highlights and
  [docs/ReleaseNotes.md](docs/ReleaseNotes.md) for the full changelog.
- The READMEs and documentation now reference [CHDStudio](https://github.com/purelogiccode/CHDStudio),
  the cross-platform desktop GUI companion for converting, extracting, verifying and exploring
  CHD images.
- [`docs/extraction.md`](docs/extraction.md) documents the sequential track-numbering behavior.

## Tooling

- DocFX 2.82.0 in `.config/dotnet-tools.json`.
- GitHub Actions refreshed with SHA-pinned updates (`github/codeql-action` 4.39.6,
  `ruby/setup-ruby` 1.349.0).
- NuGet dependencies refreshed: `System.IO.Hashing` and
  `Microsoft.Extensions.Logging.Abstractions` 11.0.1, `Microsoft.SourceLink.GitHub` 11.0.101,
  `Serilog` 4.4.2, `Serilog.Sinks.File` 8.0.0, `xunit.v3` 4.0.4,
  `Microsoft.NET.Test.Sdk` 18.13.0, `Meziantou.Analyzer` 3.0.355,
  `Roslynator.Analyzers` 5.1.0 and `InlineMethod.Fody` 0.8.9.

## Verification

- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.
- Library tests: **4,228 passed** and encoder tests: **458 passed** on `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (**18,744 tests total**).
- Quick battle harness: **905/905 checks** against `chdman` 0.289.
- No public API signatures changed and no encoder-output changes.

## Upgrade notes

- Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on
  macOS. On Linux run `chmod +x CHDSharp` after extracting if needed; on macOS drag `CHDSharp`
  out of the mounted disk image.
- Existing `CHDSharp.Cli` .NET tool installs update with
  `dotnet tool update --global CHDSharp.Cli`.
- The CLI update check expects the same asset names as v1.7.4, with the version bumped to
  v1.7.5. Older releases remain downloadable from the
  [releases page](https://github.com/purelogiccode/CHDSharp/releases).
