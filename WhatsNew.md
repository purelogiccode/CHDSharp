# CHDSharp v1.7.4 - What's New

**Released:** 2026-12-09 - [Full changelog](docs/ReleaseNotes.md) -
[NuGet](https://www.nuget.org/packages/CHDSharp/1.7.4) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.4)

CHDSharp v1.7.4 is a read-path parity bug-fix release. No public API or `chdman`-visible encoder
output changed.

---

## Download (CLI)

| Platform | Bundle |
|----------|--------|
| Windows x64 | [`CHDSharp_win-x64_v1.7.4.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.4/CHDSharp_win-x64_v1.7.4.zip) |
| Windows ARM64 | [`CHDSharp_win-arm64_v1.7.4.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.4/CHDSharp_win-arm64_v1.7.4.zip) |
| Linux x64 | [`CHDSharp_linux-x64_v1.7.4.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.4/CHDSharp_linux-x64_v1.7.4.tar.gz) |
| Linux ARM64 | [`CHDSharp_linux-arm64_v1.7.4.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.4/CHDSharp_linux-arm64_v1.7.4.tar.gz) |
| macOS Intel | [`CHDSharp_osx-x64_v1.7.4.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.4/CHDSharp_osx-x64_v1.7.4.dmg) |
| macOS Apple Silicon | [`CHDSharp_osx-arm64_v1.7.4.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.4/CHDSharp_osx-arm64_v1.7.4.dmg) |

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

## SELF hunks that reference a PARENT hunk

chdman's `read_hunk` resolves a `COMPRESSION_SELF` entry by recursing into the referenced hunk, so
a SELF entry may point at any hunk type - including `COMPRESSION_PARENT`. CHDSharp used to resolve
the SELF link only for compressed targets, so a SELF-to-PARENT map fell through to the read
switch's default and returned `Chderrdecompressionerror`:

```text
Failed to read hunk N from source CHD: Decompression failed (Chderrdecompressionerror)
```

`chdman copy` accepts the same file. The synchronous, asynchronous and concurrent read paths now
follow the SELF chain to the referenced entry and dispatch on its actual type, exactly like
chdman. The regression test builds a child CHD whose second PARENT entry is rewritten to a SELF
reference to the first PARENT entry: the old code fails with `Chderrdecompressionerror`, the new
code returns the parent's data, and `chdman copy` 0.289 accepts the same file.

## Compressed-data I/O failures are read errors

A file read failure while loading a hunk's compressed bytes now returns `Chderrreaderror` instead
of `Chderrdecompressionerror`, matching chdman's propagation of its `file_read` error. A failing
disk or network share is no longer reported as a codec problem.

## Actionable copy failures

`ChdEncoder.Copy` now includes the failing hunk's codec name and the codec-level diagnostic
(`ChdDiagnostics`, for example a CRC16 mismatch) in its `InvalidDataException`, so callers can
tell corrupt source data from a disk failure without opening the log.

## Verification

- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.
- Library tests: **4,227 passed** and encoder tests: **456 passed** on `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (**18,732 tests total**).
- Quick battle harness: **905/905 checks** against `chdman` 0.289.
- Real-corpus check: 12 chdman-created CD/DVD CHDs (PS2 DVD and PSX CD, including `cdfl`) verify
  and copy identically with `chdman` and CHDSharp.
- No public API changes and no encoder output changes.

## Upgrade notes

- Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on
  macOS. On Linux run `chmod +x CHDSharp` after extracting if needed; on macOS drag `CHDSharp`
  out of the mounted disk image.
- Existing `CHDSharp.Cli` .NET tool installs update with
  `dotnet tool update --global CHDSharp.Cli`.
- The CLI update check expects the same asset names as v1.7.3, with the version bumped to
  v1.7.4. Older releases remain downloadable from the
  [releases page](https://github.com/purelogiccode/CHDSharp/releases).
