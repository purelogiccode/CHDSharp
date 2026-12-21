# CHDSharp v1.7.9 - What's New

**Released:** 2026-12-21 - [Full changelog](docs/ReleaseNotes.md) -
[NuGet](https://www.nuget.org/packages/CHDSharp/1.7.9) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.9)

CHDSharp v1.7.9 is an input-validation, CLI error-handling and deep robustness review release on
top of v1.7.8. It fixes the unhandled `InvalidDataException` regression introduced by the v1.7.8
CLI validation, hardens the reader and encoder against malformed/crafted CHD and disc inputs, and
removes several crash/leak/parity edge cases. No public API signatures or normal encoder outputs
changed.

---

## Download (CLI)

| Platform | Bundle |
|----------|--------|
| Windows x64 | [`CHDSharp_win-x64_v1.7.9.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.9/CHDSharp_win-x64_v1.7.9.zip) |
| Windows ARM64 | [`CHDSharp_win-arm64_v1.7.9.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.9/CHDSharp_win-arm64_v1.7.9.zip) |
| Linux x64 | [`CHDSharp_linux-x64_v1.7.9.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.9/CHDSharp_linux-x64_v1.7.9.tar.gz) |
| Linux ARM64 | [`CHDSharp_linux-arm64_v1.7.9.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.9/CHDSharp_linux-arm64_v1.7.9.tar.gz) |
| macOS Intel | [`CHDSharp_osx-x64_v1.7.9.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.9/CHDSharp_osx-x64_v1.7.9.dmg) |
| macOS Apple Silicon | [`CHDSharp_osx-arm64_v1.7.9.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.9/CHDSharp_osx-arm64_v1.7.9.dmg) |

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

## CLI input failures are clean user errors

- `createraw`, `createhd` (input mode), and `createdvd` now catch
  `InvalidDataException`/`FileNotFoundException`/input `ArgumentException` as user errors (exit
  code 1, no unhandled exception or partial output) instead of reaching the fatal handler.
- `createdvd` opens the source once and reports unreadable/unavailable source media (for example
  a removable drive that disappears after `File.Exists`) as a user error.
- `createraw`/`createdvd`/`createhd` validate input slices against the real input size and reject
  overlong or misaligned slices, instead of silently clamping them; `createraw` inherits a
  parent's unit size and validates missing/corrupt output parents up front.
- `createraw --dvd`, `createdvd --inputhunks`, `createraw --inputstarthunk`/`--inputhunks`,
  and `createhd` blank-image slice rejection now match `chdman` semantics.
- `createhd` (blank) and `createld` pass the output parent to post-create verification.
- `ParseInput` handles mixed named/positional arguments and option values correctly; flag-only
  invocations of `verify`/`info`/`list` report clean usage errors instead of crashing.
- `dumpmeta` requires `--tag` and writes raw metadata bytes to stdout (like `chdman` when `-o`
  is omitted); `addmeta` requires a value text or file; `hash` validates hash selection/sfv and
  returns nonzero on failure; `batch` supports `--numprocessors` and catches directory errors;
  `extractraw` cleans up its staging file on every failure path and checks slice arithmetic;
  `extractcd` handles malformed output paths without a fatal exception.

## Reader robustness

- Rejects `SELF` cycles/long chains consistently in `CheckFile`/`VerifyDeep`, and hardens codec
  weight/parent/self resolution against malformed map entries.
- V3 headers now expose the stored SHA-1 in both `Sha1` and `RawSha1`; combined metadata SHA-1
  validation is limited to V4/V5 and now also runs for `CheckFileWithParent`.
- `CheckFileAndRepair` no longer rewrites V5 uncompressed (zero-hash) headers, and reports an
  error when a combined hash cannot be recomputed instead of falsely reporting success.
- Validates fixed header fields fully (truncated header/hash fields, V1/V2/V3/V4/V5 arithmetic
  overflow, V5 block-count overflow), rejects impossible unit sizes and non-frame-aligned CD-codec
  hunks, and handles GDDD metadata with trailing NULs.
- Deleting the last metadata entry resets `metaoffset` to 0; malformed CD/GD metadata is handled
  without uncaught exceptions; metadata reads map I/O/truncation errors to `ChdError`.
- Fixes parent-stream leaks on standalone/cancelled opens, `Offset + Length` overflow checks in
  map bounds and `ReadRawHunk`, AVHuff/FLAC output bounds checks, `ChdImageStream.Seek` overflow,
  and `ReadSectorMsf` invalid-BCD error returns.

## Encoder robustness

- Legacy GD-ROM copy byte-swaps only audio tracks; NRG uses `Frames` excluding pregap, validates
  DAOX/index ordering and chunk chains, and cannot loop forever on a malformed chunk size.
- AVLD metadata is linked to the tail of the metadata chain (preserving user metadata); FLAC/CD
  FLAC choose a block size that divides the sample count or fail cleanly instead of dropping
  trailing samples; codec exceptions fall back to the next codec like MAME.
- Hardens AVHuff/AVAV headers, `ExtractLaserDisc` bounds, GDI/TOC/CUE parsing (track limits,
  numeric validation, Motorola files, frame ranges, GD-ROM gaps), AVI chunk bounds/stream
  disposal, metadata payload size and chain serialization, map/hunk-count overflow, CHS product
  overflow, and copy metadata ordering.

## Tests and verification

- Added reader/encoder regression tests in `ReviewBugfixTests`, `BoundsValidationTests`, and CLI
  validation tests in `CliIntegrationTests`.
- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.
- Library tests: **4,250 passed** and encoder tests: **466 passed** on `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (**18,864 tests total**).
- Full battle harness vs `chdman` 0.289: **3,174/3,174 checks**, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.
