# CHDSharp Release Notes

## CHDSharp v1.7.10

Pooled zlib deflate-state cleanup release on top of v1.7.9. Makes `DeflateState` buffer release
idempotent so a reused state cannot return the same pooled arrays twice, clears the stream state
on initialization failure, and updates the build-time analyzer dependency. No public API
signatures or normal encoder outputs changed.

**Released:** 2026-12-25 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.10) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.10) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.10)

### Pooled deflate buffers are released safely

`DeflateEnd` returned the rented `window`, `prev`, `head` and `pending_buf` arrays to
`ArrayPool<T>.Shared` without clearing the references on the pooled `DeflateState`. If a later
`DeflateInit` reusing that state failed partway through allocation, its cleanup path returned
the same arrays a second time, corrupting the shared pool; the error path also left
`strm.DeflateState` pointing at a state already returned to the object pool.

- `Deflater.ReturnBuffers` centralizes returning the four rented buffers and nulls each
  reference, making the release idempotent for `DeflateEnd` and the `DeflateInit` error path.
- The `DeflateInit` error path now clears `strm.DeflateState` after returning the state.
- Added `RawDeflateTests.ReturnBuffers_ClearsRentedBuffersAndIsIdempotent`; `VendoredZLib`
  exposes its internals to `CHDSharpEncoderTest` for the regression test.

### Build and dependencies

- Bumped the build-time `Meziantou.Analyzer` package from 3.0.357 to 3.0.362 across every
  project and vendored library.

### Tests and verification

- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,250 passed and encoder tests: 467 passed on `net8.0`, `net9.0`, `net10.0`
  and `net11.0` (18,868 total).
- Full battle harness: 3,174/3,174 checks against `chdman` 0.289, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.

## CHDSharp v1.7.9

Input-validation, CLI error-handling and deep robustness review release on top of v1.7.8. Fixes
the v1.7.8 unhandled empty-input CLI regression, hardens the reader and encoder against malformed
inputs, and removes crash/leak/parity edge cases. No public API signatures or normal encoder
outputs changed.

**Released:** 2026-12-21 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.9) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.9) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.9)

### CLI input validation and error handling

- `createraw`, `createhd` (input mode), and `createdvd` catch `InvalidDataException` /
  `FileNotFoundException` / input `ArgumentException` as user errors (exit code 1, no output or
  fatal report). `createdvd` opens the source once and reports unreadable/unavailable media as a
  user error. `createhd` (blank) and `createld` pass the output parent to verification.
- `createraw` / `createdvd` / `createhd` validate slices against the actual input size and
  reject overlong/misaligned slices instead of clamping; `createraw` inherits parent unit size,
  validates missing/corrupt parents, and applies `--dvd` before hunk computation. `createdvd`
  and `createraw` honour `--inputhunks`/`--inputstarthunk`; blank `createhd` rejects slice
  options like `chdman`.
- `ParseInput` is option-aware for mixed positional/named arguments; flag-only `verify`/`info`/
  `list` report usage errors; `dumpmeta` requires a 4-char tag and writes raw stdout payload;
  `addmeta` requires a value; `hash` validates hash selection/sfv and returns failure exit codes;
  `batch` supports `--numprocessors` and catches directory errors; `extractraw` cleans staging
  files on all failure paths and validates hunk arithmetic; `extractcd` handles malformed paths.

### Reader robustness

- `CheckFile`/`VerifyDeep` validate `SELF` links (cycle/long-chain safe); codec weight and map
  bounds/hash access are bounds-safe.
- V3 exposes stored SHA-1 in `Sha1` and `RawSha1`; combined metadata validation applies to
  V4/V5 only and runs in `CheckFileWithParent`. `CheckFileAndRepair` no longer rewrites V5
  uncompressed zero-hash headers and fails on uncomputable combined hashes.
- Header parsing requires complete fixed fields, validates hash lengths, rejects arithmetic
  overflow/zero-block/invalid unit geometry and non-frame-aligned CD-codec hunks; GDDD metadata
  trims trailing NULs. Deleting the last metadata entry sets `metaoffset=0`; malformed CD/GD
  metadata degrades safely; metadata I/O/truncation errors map to `ChdError`.
- Fixed parent-stream leaks, `Offset+Length` overflow, AVHuff/FLAC output bounds, `ChdImageStream`
  seek overflow, and `ReadSectorMsf` invalid BCD handling.

### Encoder robustness

- Legacy GD-ROM copy swaps only audio tracks; NRG excludes pregap from `Frames`, validates
  DAOX/index ordering/bounds, and rejects non-advancing chunks; AVLD metadata links to the
  metadata chain tail; FLAC/CD FLAC select a dividing block size or fail cleanly; codec
  exceptions fall back to the next codec.
- Hardened AVHuff/AVAV and `ExtractLaserDisc` headers/bounds, GDI/TOC/CUE parsing (track limits,
  numeric validation, Motorola files, GD-ROM gaps), AVI chunk bounds/stream disposal, metadata
  payload/chain serialization, map/hunk-count and CHS overflow, OS-aware source file lookup, and
  copy metadata ordering.

### Tests and verification

- Added `ReviewBugfixTests` (reader/encoder regressions), `BoundsValidationTests` self-cycle
  regression, and CLI validation tests in `CliIntegrationTests`.
- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,250 passed and encoder tests: 466 passed on `net8.0`, `net9.0`, `net10.0`
  and `net11.0` (18,864 total).
- Full battle harness: 3,174/3,174 checks against `chdman` 0.289, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.

## CHDSharp v1.7.8

Raw-image and CUE validation release on top of v1.7.7. Rejects empty raw/DVD/HDD inputs and
CUE sheets whose TRACK command precedes every FILE command instead of writing a
logical-size-0 CHD with an unreadable map or throwing an empty-path `ArgumentException`. No
public API signatures or normal encoder outputs changed.

**Released:** 2026-12-21 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.8) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.8) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.8)

### Empty raw images are rejected

An empty (0-byte) raw/DVD/HDD source previously produced a one-entry compressed map for a
logical size of zero. The decoder computes zero hunks, so the CRC check rejected the map
(`Header/map read failed: Chderrdecompressionerror`) and the encoder fell back to an
uncompressed CHD that failed verification as an empty image.

- `ChdEncoder.EncodeRaw` rejects a zero-length input slice with an `InvalidDataException`
  (`Input image contains no data (0 bytes)`) before any output file is created.
- `EncodeCore` and `EncodeUncompressed` no longer force a zero-hunk image to one hunk.

### CUE TRACK order is validated

A CUE sheet with a `TRACK` line before any `FILE` line previously reached length resolution
with an empty file name and threw `ArgumentException: The path is empty. (Parameter 'path')`
from `FileInfo`.

- `CueParser` rejects a TRACK command with no preceding FILE command with a clear
  `InvalidDataException` naming the offending line.

### Tests and verification

- Added `CueParserTests.ParseCue_TrackWithoutFile_ThrowsInvalidData` and
  `CdEncoderValidationTests.EncodeRaw_EmptyStream_ThrowsAndLeavesNoOutput` /
  `EncodeRaw_EmptyFile_ThrowsAndLeavesNoOutput`.
- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,232 passed and encoder tests: 466 passed on `net8.0`, `net9.0`, `net10.0`
  and `net11.0` (18,792 total).
- Full battle harness: 3,174/3,174 checks against `chdman` 0.289, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.

## CHDSharp v1.7.7

CD descriptor validation release on top of v1.7.6. Rejects missing, empty or sub-sector track
files instead of writing a logical-size-0 CHD with an unreadable hunk map. No public API
signatures or normal encoder outputs changed.

**Released:** 2026-12-17 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.7) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.7) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.7)

### Empty and truncated track files are rejected

A CUE sheet referencing an existing zero-length BIN file previously produced a CHD with
logical size 0 and an unreadable hunk map (`Header/map read failed: Decompression failed`).
Track files shorter than one CD sector had the same result.

- `CueParser` treats a zero-length track file as missing, matching MAME `chdman`'s
  `couldn't find bin file` rejection.
- `ChdEncoder.EncodeCd` rejects descriptors whose track files produce zero logical frames with
  an `InvalidDataException` before creating any output file, for both compressed and
  uncompressed codec settings.

### Tests and verification

- Added `CueParserTests.ZeroLengthBinFile_ThrowsFileNotFound`,
  `CueParserTests.UnindentedLineFeedCue_IsParsed`, and `CdEncoderValidationTests` covering
  zero-length and sub-sector track files with no output artifact left behind.
- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,232 passed and encoder tests: 463 passed on `net8.0`, `net9.0`, `net10.0`
  and `net11.0` (18,780 total).
- Full battle harness: 3,174/3,174 checks against `chdman` 0.289, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.

## CHDSharp v1.7.6

Encoder safety release on top of v1.7.5. Fixes FLAC Rice-code and pooled zlib `DeflateState`
defects that could corrupt or crash hunk compression with `IndexOutOfRangeException`
(`Index was outside the bounds of the array.`) during `createcd` encoding. No public API
signatures or normal encoder outputs changed.

**Released:** 2026-12-17 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.6) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.6) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.6)

### FLAC Rice-coding safety

The vendored FLAC encoder accumulated Rice partition residual sums in 32-bit integers for
16-bit subframes. A wrapped partition sum of 0 or 1 selected Rice parameter 0 for residuals
with a folded magnitude of `2^31` or more, and the bit writer could then receive a negative or
overflowing bit count and index its buffer with a negative offset, throwing
`IndexOutOfRangeException` (`Index was outside the bounds of the array.`).

- `PrecomputePartitionSums` now always accumulates partition sums in 64 bits.
- `SetPartitionedRice` computes partition bit estimates in 64 bits and saturates at
  `uint.MaxValue` instead of wrapping.
- `LibFlacBitWriter` rejects invalid bit counts and out-of-range Rice code quotients instead of
  casting them to negative counts or array indices.

### Pooled zlib deflate state safety

`VendoredZLib` reuses pooled `DeflateState` instances across compressions. Three state fixes
stop stale pooled state from corrupting later Huffman trees:

- `Tree.GenBitLen` clears all 16 `bl_count` entries, including the 15-bit bin that was left
  stale and could make a later tree's recompute loop walk past the heap.
- `DeflateResetKeep` resets `PendingOutOffset` along with `Pending` and `PendingOut`.
- `ObjectPool.Return` returns immediately after enqueuing within capacity instead of
  decrementing the retained-item count after every enqueue.

### Regression tests and verification

- `RawDeflateTests.RepeatedCompression_TreeLengthOverflow_ReusesPooledStateSafely` uses the
  committed 18,816-byte `raw_deflate_tree_overflow.bin` trigger block; repeated compressions
  round-trip safely.
- `VendoredFlacBitWriterTests` covers invalid writer bit counts, huge Rice codes and wrapped
  partition sums.
- Canonical Ape Escape (USA) and Alundra 2 (USA) `createcd` encodes remain byte-identical
  before and after the fixes.
- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,232 passed and encoder tests: 459 passed on `net8.0`, `net9.0`, `net10.0`
  and `net11.0` (18,764 total).
- Full battle harness: 3,174/3,174 checks against `chdman` 0.289, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.

## CHDSharp v1.7.5

`chdman`-parity and concurrent-read performance release on top of v1.7.4. No public API
signatures or `chdman` encoder outputs changed.

**Released:** 2026-12-14 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.5) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.5) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.5)

### CUE/GDI track numbering matches chdman

MAME `chdman` numbers generated CUE/GDI tracks, extracted track filenames (`%t`), and subcode
warnings by sequence position (`tracknum + 1`), independent of the `TRACK:` number stored in the
CHD metadata (`chdman.cpp:1536`, `:1567`, `:2774`). CHDSharp previously used
`track.TrackNumber` from the metadata. A CHD whose metadata has a gap (for example 1, 2, 4)
produced a GDI with header `3` but track lines `1`, `2`, `4`; re-encoding that descriptor failed
with `Track 4 is out of expected range of 1 to 3`.

`GenerateCueSheet`, `GenerateGdRomCueSheet`, `GenerateGdiDescriptor`, GD-ROM extraction
filenames and `TrackExtractResult.TrackNumber`, CLI GDI / split-bin / GD-ROM CUE extraction,
and the three subcode-warning messages now use the track's sequence number (`index + 1`) like
`chdman`. Gapped metadata now produces a valid descriptor with header `N` and track lines
`1..N`, and round-trips through extraction and re-encoding. Regression tests cover CUE, GDI,
GD-ROM split CUE, extraction, and `TrackExtractResult` numbering.

### Parallel reads of SELF-referenced blocks

Concurrent (`ReadHunkConcurrent`), read-ahead and asynchronous (`ReadHunkAsync`) reads of
`COMPRESSION_SELF` hunks no longer serialize on the referenced source block when a
caller-supplied compressed input buffer is present. Readers decompress in parallel and only
cache publication/release serialize on the map-entry lock, using `Volatile` reads/writes and
atomic `UseCount` updates. Sequential reads keep the locked path; output bytes and error codes
are unchanged. Contributed by Ricardo Escobar Barrios (#16).

### Documentation and tooling

- Removed the duplicated historical "What's New" blocks from `README.md` and `CHDSharpLib/README.md`;
  latest highlights live in [WhatsNew.md](https://github.com/purelogiccode/CHDSharp/blob/main/WhatsNew.md)
  and the full history in this file.
- Added a reference to [CHDStudio](https://github.com/purelogiccode/CHDStudio), the companion
  cross-platform desktop GUI for converting, extracting, verifying and exploring CHD images.
- Documented sequential track numbering in
  [`docs/extraction.md`](https://github.com/purelogiccode/CHDSharp/blob/main/docs/extraction.md).
- Updated DocFX to 2.82.0, refreshed SHA-pinned GitHub Actions (`github/codeql-action` 4.39.6,
  `ruby/setup-ruby` 1.349.0), and refreshed NuGet dependencies: `System.IO.Hashing` and
  `Microsoft.Extensions.Logging.Abstractions` 11.0.1, `Microsoft.SourceLink.GitHub` 11.0.101,
  `Serilog` 4.4.2, `Serilog.Extensions.Logging` 11.0.1, `Serilog.Sinks.Console` 6.1.2,
  `Serilog.Sinks.File` 8.0.0, `Serilog.Sinks.Debug` 3.0.1, `xunit.v3` 4.0.4,
  `xunit.runner.visualstudio` 4.0.2, `Microsoft.NET.Test.Sdk` 18.13.0,
  `Meziantou.Analyzer` 3.0.355, `Roslynator.Analyzers` 5.1.0 and `InlineMethod.Fody` 0.8.9.

### Verification

- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,228 passed and encoder tests: 458 passed on `net8.0`, `net9.0`, `net10.0`
  and `net11.0` (18,744 total).
- Quick battle harness: 905/905 checks against `chdman` 0.289.

### Upgrade notes

Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on macOS.
Linux users may need `chmod +x CHDSharp` after extracting; macOS users should copy `CHDSharp`
out of the mounted disk image. Existing `CHDSharp.Cli` installations update with
`dotnet tool update --global CHDSharp.Cli`. The CLI update check expects the same asset names as
v1.7.4, with the version bumped to v1.7.5.

## CHDSharp v1.7.4

Read-path parity bug-fix release on top of v1.7.3. No public API or encoder-output changes.

**Released:** 2026-12-09 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.4) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.4) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.4)

### SELF hunks that reference a PARENT hunk

chdman's `read_hunk` resolves a `COMPRESSION_SELF` entry by recursing into the referenced hunk, so
a SELF entry may point at any hunk type - including `COMPRESSION_PARENT`. CHDSharp used to resolve
the SELF link only for compressed targets: a SELF-to-PARENT map fell through to the read switch's
default and returned `Chderrdecompressionerror`, surfacing as:

```text
Failed to read hunk N from source CHD: Decompression failed (Chderrdecompressionerror)
```

A `chdman copy` of the same file succeeds (`chdman` 0.289). `ReadHunk`, `ReadHunkAsync` and
`ReadHunkConcurrent` now follow the SELF chain to the referenced entry and dispatch on its actual
type, exactly like chdman. The regression test builds a child CHD whose second PARENT entry is
rewritten to a SELF reference to the first PARENT entry; the old code fails with
`Chderrdecompressionerror`, the new code returns the parent's data, and `chdman copy` accepts the
same file.

### Compressed-data I/O failures are read errors

A file read failure while loading a hunk's compressed bytes is now reported as
`Chderrreaderror` instead of `Chderrdecompressionerror`, matching chdman's propagation of its
`file_read` error. This distinguishes a failing disk or network share from a corrupt codec stream
in logs and bug reports, in the synchronous, asynchronous and concurrent read paths.

### Actionable copy failures

`ChdEncoder.Copy` now includes the failing hunk's codec name and the codec-level diagnostic
(`ChdDiagnostics`, for example `hunk CRC16 mismatch: expected ... computed ...`) in its
`InvalidDataException`, so a caller can tell corrupt source data from a disk failure without
reading the log.

### Verification

- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,227 passed and encoder tests: 456 passed on `net8.0`, `net9.0`, `net10.0` and
  `net11.0` (18,732 total).
- Quick battle harness: 905/905 checks against `chdman` 0.289.
- Real-corpus check: 12 chdman-created CD/DVD CHDs (PS2 DVD and PSX CD, including cdfl) verify and
  copy identically with `chdman` and CHDSharp.

### Upgrade notes

Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on macOS.
Linux users may need `chmod +x CHDSharp` after extracting; macOS users should copy `CHDSharp` out
of the mounted disk image. Existing `CHDSharp.Cli` installations update with
`dotnet tool update --global CHDSharp.Cli`. The CLI update check expects the same asset names as
v1.7.3, with the version bumped to v1.7.4.

## CHDSharp v1.7.3

Tooling release on top of v1.7.2. No public API or encoder-output changes.

**Released:** 2026-11-26 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.3) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.3) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.3)

### CLI as a .NET tool

The CLI is also published as the `CHDSharp.Cli` .NET tool:

```bash
dotnet tool install --global CHDSharp.Cli
chdsharp help
```

The package targets `net8.0`, `net9.0`, `net10.0` and `net11.0`, bundles every managed dependency
under `tools/<tfm>/any`, and exposes the `chdsharp` command. Update or remove it with
`dotnet tool update --global CHDSharp.Cli` and `dotnet tool uninstall --global CHDSharp.Cli`.
The release workflow packs both packages, pushes each version independently (skipping versions
already on nuget.org), and attests the resulting `.nupkg` files.

> The earlier `CHDSharp.Cli` 1.7.2 package was a manual bootstrap publication created before the
> tool packaging landed. v1.7.3 is the first CLI package packed, published and attested by the
> tagged release workflow.

### Windows winget manifest

The Windows CLI bundle has a winget manifest (`PureLogicCode.CHDSharp`) generated from the
release assets and submitted to `microsoft/winget-pkgs`.
`winget install PureLogicCode.CHDSharp` becomes available after Microsoft's review.

### CI and test stability

- The package job verifies both NuGet packages, checks the tool layout for `net8.0`, `net9.0`,
  `net10.0` and `net11.0`, and smoke-installs the freshly packed tool before uploading it.
  This also fixes the `unzip` glob that matched both `CHDSharp.*.nupkg` and
  `CHDSharp.Cli.*.nupkg`.
- The logger-capture tests now run in a non-parallel xUnit collection behind a process-wide gate,
  so replacing `Chd.LoggerFactory` cannot race another test (the Ubuntu `net10.0` flake).
- The incidental `InlineMethod.Fody` bump was reverted so the vendored codec projects stay frozen.

### Verification

- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,223 passed and encoder tests: 456 passed on each of `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (18,716 total).
- CI quick battle harness: passed, byte-identical `chdman` output.

### Upgrade notes

Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on
macOS. Linux users may need `chmod +x CHDSharp` after extracting; macOS users should copy
`CHDSharp` out of the mounted disk image. The CLI update check expects the same asset names as
v1.7.2, with the version bumped to v1.7.3. Existing `CHDSharp.Cli` installations can be updated
with `dotnet tool update --global CHDSharp.Cli`.

## CHDSharp v1.7.2

Bug-fix release on top of v1.7.1. No public API or encoder-output changes.

**Released:** 2026-11-24 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.2) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.2)

### Expected input diagnostics stay out of the Bug Report API

Verifying a directory that contains child CHDs and damaged images produced warning-level library
diagnostics that the CLI forwarded to the Bug Report API, even though every file was handled
exactly as expected:

- `Child CHD found, cannot be processed` - a differential CHD opened without its parent
  (`Chderrrequiresparent`).
- `Header/map read failed: Chderrdecompressionerror` - a corrupt or truncated header/map.
- `Unknown version` - a file whose header advertises an unsupported CHD version.

The library now writes these diagnostics inside a `UserError` logging scope
(`ChdLogger.BeginUserErrorScope`). Serilog's Microsoft.Extensions.Logging bridge turns the scope
into the same `UserError` event property that the CLI and Tester bug-report sinks already check,
so the warnings stay visible in the console and rolling file log but are no longer POSTed as
application defects. Decompression and full-image hash failures remain reportable, so genuine
codec defects are not hidden.

Regression tests: `CheckFile_ChildChd_TagsWarningAsUserError` and
`CheckFile_UnreadableMap_TagsWarningAsUserError`.

### Tooling

- `Meziantou.Analyzer` 3.0.341 -> 3.0.342.
- GitHub Actions: `ruby/setup-ruby` 1.342.0, `actions/dependency-review-action` 5.0.1 and
  `ossf/scorecard-action` 2.6.0.

### Verification

- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,223 passed and encoder tests: 456 passed on each of `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (18,716 total).
- CI quick battle harness: passed, byte-identical `chdman` output.

### Upgrade notes

Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on
macOS. Linux users may need `chmod +x CHDSharp` after extracting; macOS users should copy
`CHDSharp` out of the mounted disk image. The CLI update check expects the same asset names as
v1.7.1, with the version bumped to v1.7.2.

## CHDSharp v1.7.1

Bug-fix release on top of v1.7.0. No public API or encoder-output changes.

**Released:** 2026-11-18 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.1) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.1)

### Empty CLI paths report the usage error

`extractcd -o ""` passed the old null check, reached
`Path.GetDirectoryName("")` / `Directory.CreateDirectory("")` and crashed with an unhandled
`ArgumentException`. `ParseCreateArgs` now treats an explicitly empty `--input` or `--output`
as a missing path for every command that shares the parser, so the CLI prints the normal
`... requires --input <file> --output <file>` usage text and exits with code 1.

Regression test: `Extractcd_reports_usage_error_for_an_empty_output_path`.

### FLAC frames have enough header room

`CdflCodec` reserved only 64 bytes per FLAC frame for the frame header, subframe headers,
Rice partition parameters and footer. Real CD audio using Fixed subframes can need 67 bytes,
so a valid one-frame-per-hunk source failed with
`FLAC frame too large: 2419 bytes (buffer 2416)`.

- `CdflCodec` now reserves 512 bytes of metadata per frame.
- `AvHuffEncoder` does the same for each laserdisc audio channel's mono FLAC frame.
- The allowance is only headroom: encoded bytes are unchanged for every hunk that already
  compressed, and the existing `total >= hunk size` check still decides whether a hunk is
  stored compressed.

Regression test: `CdflCodec_OneFrameHunk_EncodesWithoutOverflowingTheFrameBuffer`.

### Tooling

- `Meziantou.Analyzer` 3.0.339 -> 3.0.341.
- `coverlet.collector` 10.1.0 -> 10.1.1.
- `Serilog.Extensions.Logging` 10.0.0 -> 11.0.0.

### Verification

- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Library tests: 4,221 passed and encoder tests: 456 passed on each of `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (18,708 total).
- CI quick battle harness: passed, byte-identical `chdman` output.

### Upgrade notes

Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on
macOS. Linux users may need `chmod +x CHDSharp` after extracting; macOS users should copy
`CHDSharp` out of the mounted disk image. The CLI update check expects the same asset names as
v1.7.0, with the version bumped to v1.7.1.

## CHDSharp v1.7.0

Platform and packaging release on top of v1.6.3. No public API or encoder-output changes.

**Released:** 2026-11-13 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.7.0) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.7.0)

### .NET 11 and C# 15

All projects now multi-target `net8.0;net9.0;net10.0;net11.0` (`net11.0-windows` for the WPF
tester) and compile with `LangVersion 15`. The package includes `lib/net11.0` assemblies for
`CHDSharpLib` and every vendored codec, and CI, CodeQL, DocFX and the release pipeline run on the
.NET 11 SDK.

The runtime packages (`Microsoft.Extensions.Logging.Abstractions`, `System.IO.Hashing`) and
SourceLink are at 11.0.0/11.0.100 for every target. The runtime packages officially target
net10+, but ship `netstandard2.0` assets, so `net8.0`/`net9.0` remain functional; their advisory
TFM-support warnings are suppressed centrally in `Directory.Build.props`.

### Platform-native CLI bundles

- Windows remains `.zip`.
- Linux is now `.tar.gz`.
- macOS is now `.dmg`.
- `VersionCheckService` resolves the extension for the running platform, and the release
  workflow builds Linux, Windows and macOS bundles on their native runners before a final
  release job attests and publishes all six assets.
- `scripts/package-release.ps1` enforces that `.dmg` bundles are built on macOS, preserves the
  executable bit for Unix binaries and updates the bundle `README.txt` accordingly.

### Fixes from the release review

- The Pages workflow now installs .NET 11; DocFX targets `net11.0`, so running it on the .NET 10
  SDK would have failed.
- `VersionCheckService` no longer looks up a `.zip` asset on Linux and macOS, where the new
  bundles are `.tar.gz` and `.dmg`.
- Runtime package versions are unified at 11.0.0; their `netstandard2.0` assets keep the
  `net8.0`/`net9.0` targets functional, and the advisory TFM-support warnings are suppressed
  centrally instead of leaking into every project build.
- Documentation test counts, target-framework lists, bundle names and the supported-version table
  were corrected.

### Tooling

Dependabot updates: GitHub Actions (`setup-dotnet 6.1.0`, `github/codeql-action 4.39.3`,
`ruby/setup-ruby 1.338.0`), `Meziantou.Analyzer 3.0.339` and `xunit.v3 4.0.3`.

### Verification

- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode --severity=WARNING --exclude="Vendored*/**"`: 0 findings.
- Library tests: 4,220 passed and encoder tests: 455 passed on each of `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (18,700 total).
- Quick battle harness on `net11.0`: 905/905 checks, byte-identical `chdman` output.

### Upgrade notes

Use the bundle matching your platform: `.zip` on Windows, `.tar.gz` on Linux and `.dmg` on macOS.
Linux users may need `chmod +x CHDSharp` after extracting; macOS users should copy `CHDSharp` out
of the mounted disk image. The CLI update check expects the new asset names.

## CHDSharp v1.6.3

Diagnostics and documentation release on top of v1.6.2. No public API or encoder-output changes.

**Released:** 2026-11-03 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.6.3) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.6.3)

### Expected `createcd` input failures stay out of the Bug Report API

A report showed `--createcd failed: "Unrecognized ISO sector size (1866629376 bytes is not a
multiple of 2048, 2336 or 2352)"` being filed as an application defect. The input is correctly
rejected by `chdman` too (`cdrom.cpp:2078`, `parse_iso`): the file is not a valid raw ISO.

- `createcd` now logs `InvalidDataException` (malformed ISO/CUE/GDI/TOC, truncated BIN/WAV,
  invalid source layout) and `FileNotFoundException` (missing referenced file) through
  `logger.UserError(...)`. The event stays at warning level in the console/file logs and the
  console text and exit code are unchanged, but it is no longer POSTed to the Bug Report API.
- `ArgumentException`, `IOException` and `UnauthorizedAccessException` failures still go through
  `logger.Warning(...)` and are still reported.
- Regression test `Createcd_rejects_iso_size_that_is_not_sector_aligned` covers the reported path.

### Vendored codecs are documented as frozen

`AGENTS.md` now has a dedicated **Vendored codecs (frozen)** section: `VendoredFlac`,
`VendoredLZMA`, `VendoredZLib` and `VendoredZSTD` stay byte-for-byte verbatim for `chdman` parity
and may only be edited when strictly necessary, never to satisfy an analyzer, formatter or
InspectCode finding. The existing InspectCode and `.editorconfig` exclusions remain in place.

### Verification

- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode --severity=WARNING --exclude="Vendored*/**"`: 0 findings; vendored sources were
  not modified.
- Library tests: 4,220 passed and encoder tests: 455 passed on each of `net8.0`, `net9.0` and
  `net10.0`.
- Quick battle harness: 905/905 checks, byte-identical `chdman` output.

## CHDSharp v1.6.2

Diagnostics and extraction-robustness release on top of v1.6.1. No public API changes.

**Released:** 2026-11-02 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.6.2) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.6.2)

### Extraction failures keep their real cause

Every exception raised while writing extracted data was folded into
`ChdError.Chderrwriteerror`, so a codec, path, permission or disk failure all looked the same and
callers could not tell a damaged CHD from an unwritable output volume.

- `TryWriteCdCooked`, `TryWriteTrackCooked`, `TryWriteGdRomTrackCooked`, `TryWriteTrackToFile`,
  `ExtractToc` and the descriptor writers now log the exception at warning level.
- A data/codec exception (`InvalidDataException`) maps to `Chderrdecompressionerror`; output I/O
  maps to `Chderrwriteerror`, preserving the caller's ability to classify the failure.
- Regression test `ExtractionFailureLoggingTests` pins the warning and the returned code.

### Read-ahead teardown race

`ReadAheadManager.TryGet` and `Clear` can run while `Dispose` releases the semaphore. A permit
release after disposal is now ignored, so teardown cannot surface an unobserved
`ObjectDisposedException`.

### Damaged GD-ROM metadata

`ExtractToDirectoryWithReporting` returns `Chderrinvaliddata` when a GD-ROM CHD has no readable
tracks instead of dereferencing a null track list.

### Verification

- 4,219 library tests + 455 encoder tests.
- Quick battle harness: 3,174/3,174 checks, byte-identical `chdman` output.
- `jb inspectcode`: 0 findings.
- CD (V3/V4/V5, cdfl/cdlz/cdzl/cdzs/default) and synthetic GD-ROM GDI extraction compared
  byte-for-byte with `chdman extractcd`.
## CHDSharp v1.6.1

Bug-fix and documentation release on top of v1.6.0. No public API changes.

**Released:** 2026-11-02 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.6.1) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.6.1)

### Bug-report API no longer receives expected user errors

Every one of the 383 `CHDSharpCli` reports in the Bug Report API was a normal validation outcome
rather than a defect: 382 `Data size ... is not divisible by sector size 2048` and one
`createdvd requires --input <file> --output <file>`. Both paths already matched `chdman`
(`chdman.cpp:2263`, `chdman.cpp:2088`): identical console text, exit code `1`, no output file.
They were logged at `Warning`, and `BugReportSink` forwards every `Warning+` event.

- `BugReportSink` now skips events tagged with the `UserError` property.
- New `ILogger.UserError(...)` extension (`CHDSharpCli/UserErrorLogging.cs`) keeps the event at
  `Warning` for the console and file sinks but tags it, so nothing is hidden locally and nothing is
  posted.
- 216 usage/validation call sites were reclassified: unknown options, invalid numeric arguments,
  missing paths, sector-misaligned input, an existing output file without `--force`, overridden
  format options and unsupported option combinations.
- Genuine runtime failures stay on `logger.Warning(...)` and are still reported: `Open failed`,
  `* failed: {Message}`, verification failures, TOC/track extraction failures and access-denied.
- Console text and exit codes are unchanged; the quick battle harness stays at 905/905 checks.
- Regression tests cover the two reported paths in `CliIntegrationTests`.

### Generated API reference

- DocFX (pinned in `.config/dotnet-tools.json`) generates the per-member reference from the
  `CHDSharpLib` XML documentation; `scripts/build-api-docs.ps1` drives metadata, build and the
  theme step locally and in CI.
- New `Pages` workflow builds the Jekyll guides plus the DocFX reference into a single artifact and
  deploys it; GitHub Pages now uses `build_type: workflow`, and the wiki jobs no longer request a
  legacy Pages rebuild.
- The reference is published at
  [purelogiccode.github.io/CHDSharp/api/](https://purelogiccode.github.io/CHDSharp/api/) and uses
  the same GitHub-dark palette as the guides, with a sidebar link from the main site.
- Removed 14 duplicate `<param>` XML-documentation blocks in `CHD.cs`; DocFX metadata now builds
  with 0 warnings.

### Verification

- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.
- Quick battle harness: 905/905 checks, byte-identical `chdman` output.
- `CI gate`: three-OS build/test across `net8.0`/`net9.0`/`net10.0`, InspectCode, packaging,
  coverage, Jekyll + DocFX docs build and the `chdman` parity smoke.

## CHDSharp v1.6.0

Reliability and supply-chain release on top of v1.5.2. No public API changes.

**Released:** 2026-10-29 - [NuGet](https://www.nuget.org/packages/CHDSharp/1.6.0) -
[CLI bundles](https://github.com/purelogiccode/CHDSharp/releases/tag/v1.6.0)

### Read-ahead teardown

`ChdFile.Dispose()` and `ConfigureReadAhead(0)` no longer wait for in-flight read-ahead reads.
The manager cancels, returns immediately, and lets the last background task dispose its semaphore
and token source. This avoids stalling teardown on a stream read that ignores cancellation while
still preventing `Release()` on a disposed semaphore. In-flight hunks are deduplicated, so two
tasks can no longer race to cache the same hunk and leak a semaphore permit, and shutdown
cancellation is no longer logged as a decompression failure.

### Truncated CD diagnostics

A short read while encoding a CD now reports the track, frame within the track, logical frame,
source offset (hex and decimal), sector size, bytes needed/read and the file length. Split-pregap
reads name the next track's file only when that file was actually used. The new
`EncodeCd_TruncatedWav_ReportsTrackFrameAndOffset` test covers the shape of a truncated WAV rip.

### CI, security and release automation

- `ci.yml` now has a single `CI gate` over: three-OS build/test across .NET 8/9/10, InspectCode,
  NuGet packaging and workflow linting, merged coverage, a Jekyll docs build, and a quick
  `chdman` parity battle. The wiki/Pages sync runs after the gate on `main`.
- CodeQL analyzes C# (`security-extended`) and GitHub Actions; Dependency Review blocks
  moderate-or-higher vulnerable dependencies on pull requests; OpenSSF Scorecard publishes to the
  public API and code scanning.
- Dependabot keeps NuGet and Actions current; `NuGetAuditMode=all` plus `-warnaserror` fails the
  build on known vulnerable direct or transitive packages.
- Repository hardening: secret scanning with push protection, private vulnerability reporting,
  read-only workflow permissions, mandatory full-SHA action pinning, selected actions, external
  contributor approval, and branch/tag rulesets. Release bundles and the NuGet package carry
  GitHub artifact provenance attestations.
- `SECURITY.md` documents the reporting process, scope and release verification.

### Verification

- Full `dotnet test` across `net8.0`/`net9.0`/`net10.0`: **14,013 passed, 0 failed**
  (4,216 library tests + 455 encoder tests per target framework).
- Full battle harness: **3,174/3,174 checks**, byte-identical `chdman` output.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.

## CHDSharp v1.5.2

Maintenance release on top of v1.5.1: the solution is now clean under the ReSharper inspector,
CI deploys the wiki and documentation site, and the docs/READMEs were refreshed. No public API
changes.

### Code quality

The whole solution is clean under the ReSharper command-line inspector: `jb inspectcode
CSharp_CHDSharp.sln --severity=WARNING` reports **zero warnings or errors** (it reported 308
before the cleanup). The root `.editorconfig` records the policy:

- The four vendored codec projects (`VendoredZLib`, `VendoredLZMA`, `VendoredFlac`,
  `VendoredZSTD`) are third-party ports kept verbatim. Their style/quality inspections are
  disabled there because byte-for-byte `chdman` parity depends on the code staying untouched.
- Consumer-facing models (public library records, the JSON corpus manifest, the WPF data models)
  are exempt from "never used" inspections: their members are read by callers, serializers and
  XAML bindings.
- First-party findings were fixed, including redundant null checks in the CLI encode paths, a
  write-only AVI stream field, and dead tester state (`LogEntry`/`LogEntries` and the unread
  `PerFileResult.FilePath`).

### CI, wiki & Pages

- `ci.yml` gained a `docs` job: after the three-OS build/test matrix passes on a push to `main`,
  it regenerates the GitHub wiki from `docs/` and requests a Pages rebuild. The tag-triggered
  `release.yml` does the same on every release, so code, wiki and site stay in sync.
- The documentation site keeps its dark-by-default palette with a persisted light/dark toggle.
- Every README (root, library, CLI, tests, generator, tester, benchmarks and `docs/`) starts with
  its badge row.

### Verification

- Full `dotnet test` across `net8.0`/`net9.0`/`net10.0`: 14,004 passed, 0 failed.
- Full battle harness: 3,174/3,174 checks, byte-identical `chdman` output.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: 0 findings.

## CHDSharp v1.5.1

Two cue-layout divergences from `chdman` that made real multisession rips fail are fixed. Both
were found through bug reports against CHDStudio (which uses this library as its built-in
encoder) and are now covered by `chdman createcd` byte-parity fixtures.

### Fixed: `REM LEAD-OUT` at or before the session's last track

`CueParser.ResolveTrackLengths` computed `endFrames = leadOut - index00` and compared it with the
track's frame count using two `int` values. MAME compares a `uint32_t` frame count against a
signed `int32_t` end frame (`cdrom.cpp:2748`), so a negative end frame converts to a huge unsigned
value and the trim is skipped. Cues that declare `REM LEAD-OUT 00:00:00` (or any address at or
before the last track) therefore failed with:

```
Track 2: the session lead-out values leave a negative length (-11400 frames); the cue's
REM SESSION/LEAD-OUT values do not match the image.
```

while `chdman createcd` encoded the same cue successfully (the no-op lead-out leaves the cue's
INDEX positions in charge). The parser now performs the same unsigned comparison, so the layout -
and the CHD bytes - match chdman.

### Fixed: a pad larger than its track zeroed the whole track

`ChdEncoder.ReadCdHunk` treated the last `PadFrames` frames of a track as zero-filled padding. In
chdman the pad start is an unsigned offset from the track start (`chdman.cpp:471-472`); when the
pad is larger than the track the offset wraps below the track start, the pad region is
unreachable, and every frame is read from the source file. The encoder now mirrors that rule
instead of writing a fully zeroed track, and the GD-ROM data/pad/split ordering follows the same
frame layout (`splitStart = frames - splitFrames`, `padStart = splitStart - padFrames`).

### Verification

- New `chdman createcd` byte-parity fixtures: zero lead-out, lead-out before the track, and the
  pad-larger-than-track layout.
- Parser regression tests for both lead-out shapes.
- `CHDSharpEncoderTest` 454/454, `CHDSharpTest` 4214/4214, battle harness `--quick` 905/905 checks.

## CHDSharp v1.5.0

First release produced end-to-end by GitHub Actions: one tag builds the six platform bundles, creates the GitHub release, publishes the NuGet package, and syncs the wiki and documentation site.

### Release pipeline (`.github/workflows/release.yml`)

Tag-triggered (`v*`), with a guard that fails when the tag does not match `Directory.Build.props`. Three jobs:

- **Bundles & GitHub release** - `scripts/package-release.ps1` publishes the CLI for `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64` and `osx-arm64` as **framework-dependent single-file binaries** (the .NET runtime is not embedded), appends `LICENSE.txt`, `README.md`, `README.txt` and `WhatsNew.md`, zips them as `CHDSharp_<rid>_v<version>.zip`, and attaches them to the GitHub release.
- **NuGet publish** - packs `CHDSharpLib` and pushes to nuget.org; skips versions that are already published (idempotent re-runs).
- **Wiki & Pages** - regenerates the wiki pages from `docs/` via `scripts/prepare-wiki.ps1` (including the wiki side menu) and pushes them to the wiki repository; requests a Pages rebuild.

GitHub releases now ship **only the CLI**; the WPF Tester remains source-only.

### Fixed: CLI update check resolves the platform bundle

`VersionCheckService` built the expected release-asset name from the *currently running* version and mapped every OS to `win-*`, so the direct download link could never match (historical assets were also named `CHDSharpCli_...`). It now looks up `CHDSharp_{os}-{arch}_v{releaseVersion}.zip` - the exact names the release ships - and falls back to the releases page when the platform has no bundle.

### Documentation

- The `docs/` folder is deployed twice: as the Jekyll site (GitHub Pages) and as the GitHub wiki, with a shared side-menu structure.
- Dark theme by default on the documentation site (persisted light/dark toggle).

### Housekeeping

- Test-spawned CLI runs set `CHDSHARP_NO_BUG_REPORTS=1` / `CHDSHARP_NO_TELEMETRY=1` (CI workflow and the test harness), so local full-suite runs no longer file bug reports.
- Badges (CI, release, NuGet, platform, parity, license) on every README.

### Download

| Bundle | Platform | Architecture |
|--------|----------|--------------|
| `CHDSharp_win-x64_v1.5.0.zip` | Windows | x64 |
| `CHDSharp_win-arm64_v1.5.0.zip` | Windows | ARM64 |
| `CHDSharp_linux-x64_v1.5.0.zip` | Linux | x64 |
| `CHDSharp_linux-arm64_v1.5.0.zip` | Linux | ARM64 |
| `CHDSharp_osx-x64_v1.5.0.zip` | macOS | x64 (Intel) |
| `CHDSharp_osx-arm64_v1.5.0.zip` | macOS | ARM64 (Apple Silicon) |

Framework-dependent single-file builds; requires the .NET 10 runtime.

### NuGet Package

```
dotnet add package CHDSharp --version 1.5.0
```

Targets `net8.0`, `net9.0`, `net10.0`. Pure C# - zero native dependencies.

## CHDSharp v1.4.5

Ports MAME's multisession cue handling (REM SESSION / LEAD-IN / LEAD-OUT / session pregap) — the older IsoBuster/ImgBurn/DiscImageCreator layout rules — so multisession cues that chdman converts produce the same CHD through the built-in encoder.

### Multisession cue parity (IsoBuster / ImgBurn / Redump / DiscImageCreator)

Cues describing more than one session (`REM SESSION n`) carry session lead-out/lead-in times and sometimes a session `REM PREGAP`. MAME's `parse_cue` uses them to lay the image out — the built-in parser previously ignored them, so those cues could be encoded with a different track layout than chdman.

- `CueParser` now parses the REM session extensions; tracks carry `Session`, `LeadIn` and `LeadOut` (MAME's `track_input_info`), and `CdTocFlags.Multisession` mirrors `CD_FLAG_MULTISESSION`.
- **Single-bin layouts** (IsoBuster/ImgBurn): an absolute `REM LEAD-OUT` trims the session's last track and the inter-session dummy data becomes zero-filled pad frames; the lead-out is rewritten to the duration to the next track.
- **Multi-bin layouts** (Redump/DiscImageCreator): the standard lead-out (6750 frames for the first session, 2250 afterwards) and lead-in (4500 frames) are synthesized when the cue omits them; a session `REM PREGAP` is folded into the new session's lead-in.
- The `.img` extension heuristic is replicated: DiscImageCreator images have no dummy data, so the gap stays part of the next track's data.
- Malformed lead-out values that MAME's math would turn into negative lengths are rejected with a clear `InvalidDataException` instead of being encoded as a silently wrong image.
- Verified byte-identical to `chdman createcd` for single-bin `.bin`, single-bin `.img` and multi-bin synthetic fixtures (`MultisessionCueChdmanValidationTests`); full suite 451/451.

### NuGet Package

```
dotnet add package CHDSharp --version 1.4.5
```

Targets `net8.0`, `net9.0`, `net10.0`. Pure C# - zero native dependencies.

> **NuGet:** published - `dotnet add package CHDSharp --version 1.4.5`.

## CHDSharp v1.4.4

Two field-reported cdrdao/Redump descriptor divergences from MAME fixed; the built-in encoder now converts those files byte-identically to `chdman`.

### Redump multi-cue Dreamcast (`is_gdicue`) parity

A Redump Dreamcast `.cue` stores the single-density and high-density images in one descriptor, separated by `REM SINGLE-DENSITY AREA` / `REM HIGH-DENSITY AREA` comments. MAME's `parse_cue` detects this (`is_gdicue`), moves each track's pregap onto the previous track as a split region, and pads the last single-density track up to LBA 45000; chdman marks the result with `CHGD` GD-ROM metadata. The built-in cue parser ignored the comments, producing a plain-CD TOC with wrong frame counts, logical size and metadata.

- `CueParser` now applies the full `is_gdrom` layout fixups; `CdTrack` carries `SplitFrames` (pregap sectors stored ahead of their own file) and `MulticueArea` (density area).
- `EncodeCd` reads split frames from the next track's file start without the current track's file offset, keeping the current track's audio swap — exactly like MAME's `chd_cd_compressor::read_data`.
- Verified on a real *18 Wheeler — American Pro Trucker (USA)* Redump multi-cue (1.19 GB): byte-identical CHD to `chdman createcd` (same SHA-1, same `CHGD` metadata), and `chdman extractcd` on our output restores all three original track files byte-for-byte.

### cdrdao `START` parity

cdrdao emits a bare `START` (no time) in its documented TOC examples. MAME's `parse_toc` tokenizes the missing time as an empty token and `msf_to_frames("")` is 0, so `chdman` converts those files with no pregap. The built-in `TocParser` rejected the line with `Malformed START command: START`, failing every `.toc` that chdman accepts.

- A bare `START` now sets `Pregap = 0` (identical to `START 00:00:00`), matching MAME 0.289's `cdrom.cpp` `parse_toc` exactly.
- Regression tests pin the parse (`Toc_BareStart_MeansZeroPregap`) and full byte parity with `chdman createcd` for both `START` forms (SHA-256 comparison in `TocParserChdmanValidationTests`).

### Verification status

- `CHDSharpEncoderTest`: 441/441 (parsers, encoder, codec and chdman-validation suites).

### NuGet Package

```
dotnet add package CHDSharp --version 1.4.4
```

Targets `net8.0`, `net9.0`, `net10.0`. Pure C# - zero native dependencies.

## CHDSharp v1.4.3

Consolidates all changes since v1.4.2. Closes the partial-tail raw-encode corruption and the last FLAC byte-parity divergence. Battle harness green: **3174/3174 synthetic** vs MAME 0.289.

### Partial-tail raw-encode corruption fix

`EncodeRaw`/`createraw` on inputs of ≥ 513 hunks whose length is not a hunk multiple could produce a self-consistent-but-wrong CHD: stale compression ring-buffer slots from the previous fill cycle leaked into partial final hunks. The fix landed alongside guardrail tests so the class of bug cannot silently return:

- a synthetic partial-tail probe that pins the exact stale-slot bytes,
- partial-last-hunk unit tests per codec,
- a resized long-tail case in the battle harness (`raw-encode long-tail x flac/zlib/zstd`).

### FLAC encoder byte parity

The vendored FLAC encoder now matches `chdman` byte-for-byte on the remaining divergence: the fixed-predictor analysis window and the tukey window's `cosf` rounding (native `cosf` semantics replicated). Verified byte-identical on:

- the 7.8 GB *Perfect Dark Zero* XGD2 image (1,912,816 hunks, chdman default codec list),
- a 100 MB partial-tail slice of the same source,
- three single-hunk repro cases.

### Byte-parity fixes earlier in the cycle

- Stale work-buffer tail + LZMA match-finder insert parity (raw encode).

### Diagnostics and output

- Detailed decompression-failure messages: hunk index, codec, CRC/truncation reasons.
- chdman-style progress + speed-meter output.

### Verification status

- `CHDSharpTest`: 12,648/12,648 (436/436 per TFM on net8.0/net9.0/net10.0 → 1,308/1,308 aggregate via the console runners).
- `CHDSharpEncoderTest`: 1,308/1,308.
- `CHDSharpBattleTest`: 3174/3174, including `raw-encode long-tail x *` for all three codecs.

### NuGet Package

```
dotnet add package CHDSharp --version 1.4.3
```

Targets `net8.0`, `net9.0`, `net10.0`. Pure C# - zero native dependencies.

## CHDSharp v1.4.2

Final byte-parity gaps closed against MAME 0.289. Battle harness stays green: **2907/2907 synthetic + 3003/3003 real-world checks**.

### LZMA raw-encode byte parity — MAME compression work-buffer replication

The raw encoder now replicates `chd.cpp`'s 1 MiB compression work buffer (`RingBufferedRawReader`): a 256-hunk ring filled in 128-hunk batches (`async_read`), where ring slots past EOF or past a short final batch keep the stale bytes of the cycle that previously occupied them. Hunks are compressed from the ring — stale tail bytes included — while the raw SHA-1 folds only the valid bytes, exactly like `m_compsha1.append(dest, numbytes)`. This fixes the LZMA byte-parity hash-update-order bug: `createraw` on inputs whose length is not a multiple of the hunk size now produces byte-identical files and identical SHA-1 to `chdman`. Companion fixes in `FlacLpcMath`, `LibFlacEncoder`, `LzBinTree` and `LzmaEncoder` keep the remaining codec paths byte-exact.

### `createhd` size / CHS quirks (D-parity)

- Size parsing now matches `chdman.cpp:2035` — `sscanf("%I64u")` reads leading digits only and silently ignores trailing characters (`"512K"` = 512 bytes).
- Small sizes are rounded **up** to the guessed-CHS product (`guess_chs` parity): the CHD logical size is exactly `cylinders * heads * sectors * bytes_per_sector`, and hunks past the source's data are encoded from the work buffer's stale slots (see above), matching `chdman createhd -i`.
- `InfoTest`/`VerifyTest` now receive the full arg list so strict option validation (duplicate `-i/--input` detection etc.) matches `chdman`'s `core_options` parser; `info` returns exit code 1 on failure.

### Laserdisc AVI byte parity

`createld` / `extractld` AVI output is now byte-identical to `chdman` (`AviWriter` fixes).

### DVD metadata payload correction

`DVD ` metadata is written as exactly one NUL byte (length 1), not an empty payload — `chd.h:351`'s `std::string` overload passes `input.length() + 1`, so `write_metadata(DVD_METADATA_TAG, 0, "")` stores a single NUL. This corrects the v1.4.1 note (which documented an empty payload).

### CLI fixes

- `createraw` accepts `--hunk-size` / `--unit-size` aliases alongside `--hunksize` / `--unitsize` / `-hs` / `-us`.
- `extractcd` `%t` filename-template regex rewritten with named groups (escaped `%%` and width/sign specifiers handled correctly).
- `hash` command help text corrected (`--result text|json|sfv`, `--tracks`, no phantom `count` argument).
- New `ChdEncodeOptions.LogicalLengthBytes` override for byte-parity encoding of over-/under-sized `createhd` sources.

### Tooling and testing

- `CHDSharpBattleTest` multi-targets `net8.0;net9.0;net10.0` with `LangVersion=latest` and copies the built CLI next to the battle exe for self-contained parity runs (`BattleHarness.CliFull.cs` — full `chdman` CLI suite, 2463 lines).
- Formatting and style pass across CLI, encoder, and vendored codecs; analyzer warnings silenced (MA0008 StructLayout, unused-variable suppressions).
- `divergency.md` removed; `Missmatch.md` now records the battle result: **2907 checks — 2907 passed, 0 failed**.

### Documentation

- New `docs/cli-commands.md` (413 lines) — full `chdman`/CHDSharp argument tables for every command; `CHDSharpCli/README.md` expanded.
- CHD format history added to `docs/chd-format.md`; language simplified and stale DVD metadata notes corrected.
- Wiki home (`docs/README.md`) rewritten with CHD history; `ReleaseNotes` added to sidebar and `_config.yml`; docs site URL fixed; Peterson Fernandes added to key contributors.

### NuGet Package

```
dotnet add package CHDSharp --version 1.4.2
```

Targets `net8.0`, `net9.0`, `net10.0`. Pure C# — zero native dependencies.

### CLI Binaries

Pre-built self-contained single-file executables (binary: `CHDSharp`):

| Binary | Platform | Architecture |
|--------|----------|-------------|
| `CHDSharp_win-x64_v1.4.2.zip` | Windows | x64 |
| `CHDSharp_win-arm64_v1.4.2.zip` | Windows | ARM64 |
| `CHDSharp_linux-x64_v1.4.2.zip` | Linux | x64 |
| `CHDSharp_linux-arm64_v1.4.2.zip` | Linux | ARM64 |
| `CHDSharpTester_win-x64_v1.4.2.zip` | Windows | x64 |
| `CHDSharpTester_win-arm64_v1.4.2.zip` | Windows | ARM64 |

---

## CHDSharp v1.4.1

Complete `chdman` parity — 16 audited discrepancies (D1–D16) plus EdgeGaps §1–§3 fixed and verified against MAME 0.289. All 2907/2907 synthetic + 3003/3003 real-world battle checks pass.

### Fixed `createhd -i` missing `GDDD` metadata (D2)

`CHDSharp createhd -i image.img -o out.chd` now synthesizes the `GDDD` hard-disk geometry tag
(`CYLS:…HEADS:…SECS:…BPS:…`) via `MetadataWriter.BuildHardDiskMetadata`, matching
`chdman createhd -i` byte-for-byte. The 51-byte delta on all 3 HDD test images is gone and
`chdman info` shows identical `GDDD` on both products. Honours `-isb`/`-ish`/`-ib`/`-ih` slicing when present.

### Fixed `extractcd` cooked vs raw frame convention (D1)

`CHDSharpLib.ChdFile.ExtractToDirectory(..., cooked: true)` now writes cooked sectors
(`track.DataSize` per frame, 2048/2352/…, subcode omitted, audio byte-swapped) and
`CHDSharp extractcd` defaults to cooked (with `--raw`/`--raw-frames` to keep 2448-byte frames).
The 43 CD + 3 GD-ROM `extractcd` battleground cases flip from `0/43` to `43/43` parity
and `disc.bin` sizes match `chdman` (e.g. Akai Shizuku `8,773,030 B`).

### Documented `createcd -c cdzl` compressed-bytes divergence (D3) — closed in v1.4.3

`cdzl`/`cdfl` on audio-bearing discs historically picked different FLAC subframes than
MAME's native `libFLAC` (container bytes differed while Data SHA-1/overall SHA-1 and
`chdman verify` stayed identical). v1.4.3 fixed the two root causes — the fixed-predictor
analysis window and the tukey-window `cosf` rounding — and `createcd`/`copy` with `flac`
in the codec list is now byte-identical to `chdman` (verified on the 56-file corpus and a
7.8 GB dual-layer XGD2 image).

### GD-ROM Redump parity (D12)

Ported `chdman has_physical_pregap` / `padframes` / `splitframes` fixup for GD-ROM Redump CUE/BIN.
`ChdTrackInfo` now exposes `SplitFrames` / `PhysFrameOfs`, `CHDFile` adds `TryWriteGdRomTrackCooked` with cross-track reads and the 45000-frame high-density boundary skip, and `extractcd` emits `REM SINGLE-DENSITY AREA` / `REM HIGH-DENSITY AREA`. `MODE_GDI` (pad-aware LBA) vs `MODE_CUEBIN` (split CUE with pad/split) are now handled per `chdman` (`is_splitbin = mode==GDI || --splitbin || (is_gdrom && mode==CUEBIN)`).

### CLI strictness parity (D13)

Option parsing now matches `chdman` verbatim: unknown / duplicate / missing-parameter errors, per-command valid sets (`createraw` rejects `-tp`/`-d`, etc.), `isb`/`ish`/`ib`/`ih` mutual exclusion (`Start offset cannot be in both…`), and `parse_number` trailing-`B` handling (`10MB`). Error phrasing (`Required parameters missing`, `Multiple parameters…`) matches `chdman.cpp`.

### `copy` per-type defaults and parent handling (D14–D16, EdgeGaps 1.1–1.3)

- `copy` now uses `get_compression_defaults:2426` per media type — HDD/DVD → `lzma,zlib,huff,flac`, CD/GD → `cdlz,cdlz,cdfl`, laserdisc → `avhu` (`ChdEncoder.GetDefaultCopyCodecs`).
- Parent hunk-size inheritance and factor check (`parse_hunk_size:1331`, `hunk % input && input % hunk`) for `createraw`/`createhd`/`createcd`/`createdvd`/`createld`/`copy`.
- `createhd` template+parent / `chs`+parent guards (`do_create_hd:1980/1998`), `IDENT` CHS extraction from ATA bytes 2/6/12 (`>=16_514_064 → cyl=0`), `GDDD` fallback, `filesize % sectorsize` check and `guess_chs` parity.
- `info --verbose` now shows per-codec `SELF`/`PARENT`/`MINI` hunk buckets and `verify` throttles to 0.5 s with `Error:` to `stderr` (`report_error:950` parity).

### DVD empty payload, extraction buffering and audio-swap parity

- `MetadataWriter.BuildDvdMetadata` now returns an empty payload (length 0) per `chdman write_metadata(DVD_METADATA_TAG,0,"")` instead of a single `0x00` byte.
- `CHDFile` extraction now uses a 32 MiB temp buffer aligned to `outputFrameSize` with batch writes, correct audio byte-swap (CUEBIN always, GDI only `Version>4` per `chdman 2959/2994`), and proper subcode preservation for `MODE_NORMAL` (`.toc`) vs warn/omit for `CUEBIN`/`GDI`.

### Hard-disk templates and defaults (D4–D11)

- `listtemplates` now shows all 17 templates (added 4× Quantum Fireball CR).
- `createraw`/`createhd` defaults now correctly use `s_default_raw_compression` / `s_default_hd_compression` (`lzma,zlib,huff,flac`) and enforce blank HD `none` only.
- `createraw` unit-size / hunk-size defaults, 16 B–1 MiB limits and granularity checks match `chdman`.
- `addmeta --valuetext` no longer appends a trailing NUL (`text.size()` parity) and `extractcd --outputbin` now requires `%t` when `is_splitbin`.

### New CHD Deep Reference

New `docs/chd-deep-reference.md` — audited expansion of `References/CHDInfo.md` against MAME 0.289 (`chd.h`/`chd.cpp`/`chdcodec.h`) and `CHDSharpLib` (`CHDHeaders.cs`/`CHDBlockRead.cs`/`MapCompressor.cs`). 9 inline `⚠ Correction`s (ZLIB_PLUS secondary codec, `cdzs` subcode `zstd`, work buffer 256 vs 257, RLE thresholds `4–19`/`20–275`, promotion before RLE, implicit `datastart` offset, DVD empty payload, uncompressed-map `offsetWord`, `hunkbytes` limits) and a full V1–V5, codec, and map-encoding reference. Sidebar updated. `docs/chd-format.md` corrected to 0.289 and RLE description fixed.

### Tooling

Added `Meziantou.Analyzer 3.0.190` to every project (was `3.0.177` centrally) and fixed all analyzer warnings. Zero build warnings. `VendoredZSTD`/`VendoredZLib` style cleanups only — no codec behaviour change.

### NuGet Package

```
dotnet add package CHDSharp --version 1.4.1
```

Targets `net8.0`, `net9.0`, `net10.0`. Pure C# — zero native dependencies.

### CLI Binaries

Pre-built self-contained single-file executables (binary: `CHDSharp`):

| Binary | Platform | Architecture |
|--------|----------|-------------|
| `CHDSharp_win-x64_v1.4.1.zip` | Windows | x64 |
| `CHDSharp_win-arm64_v1.4.1.zip` | Windows | ARM64 |
| `CHDSharp_linux-x64_v1.4.1.zip` | Linux | x64 |
| `CHDSharp_linux-arm64_v1.4.1.zip` | Linux | ARM64 |
| `CHDSharpTester_win-x64_v1.4.1.zip` | Windows | x64 |
| `CHDSharpTester_win-arm64_v1.4.1.zip` | Windows | ARM64 |

---

## CHDSharp v1.4.0

### Full chdman CLI argument parity

The CLI (binary renamed `CHDSharp`) now accepts **every `chdman` subcommand** with the same
option names and exit-code conventions:

`info`, `verify`, `createraw`, `createhd`, `createcd`, `createdvd`, `createld`,
`extractraw`, `extracthd`, `extractcd`, `extractdvd`, `extractld`, `copy`, `addmeta`,
`delmeta`, `dumpmeta`, `listtemplates`.

Common options mirror `chdman` (`--input/-i`, `--output/-o`, `--inputparent/-ip`,
`--outputparent/-op`, `--compression/-c`, `--hunksize/-hs`, `--unitsize/-us`,
`--numprocessors/-np`, `--force/-f`, `--verbose/-v`, `--chs`, `--sectorsize/-ss`, …) and the
convenience commands from earlier versions (directory scan, `--list`, `--random`, `--parent`,
`--toc`, `--cue`, `--classify`, `--detect`, `--hash`, `--batch`) are all still available.

### Full chdman battle-test parity (2611/2611)

The new `CHDSharpBattleTest` harness exhaustively cross-checks the CHDSharpLib **decoder**
and the CHDSharp.Encoder **encoder** against MAME's `chdman.exe` on a deterministic corpus
of raw and CD images — `chdman create*`, `verify`, `info`, extract parity, and **byte-identical
encode** checks for every writable codec, plus delta/parent, CD, and A/V laserdisc scenarios.
The full suite passes **2611/2611 checks** (synthetic corpus); a real-world scan of 56 CHDs
passes **3003/3003 checks**. It can also scan real-world `*.chd` folders
(`--real <dir>`) to battle-test any collection. See [Testing](testing.md).

### Byte-for-byte parity with chdman for all codecs

Every encoder output now matches MAME's `chdman` byte-for-byte, closing the three
previously non-exact paths:

- **`createld` (laserdisc AVHuff)** — fixed an off-by-four AVCC `idx1` base offset that
  shifted audio by one sample and misaligned video; the AVHuff codec now correctly
  compresses zero-padded single-frame hunks; and the mono-FLAC encoder now evaluates
  every fixed-predictor order per frame (matching libFLAC 1.4.3's behaviour for the
  mono/48 kHz avhu path).
- **`cdzs` (CD Zstandard)** — the in-repo `VendoredZSTD` port (ZstdSharp 0.7.6 source, a C-to-C# port of the
  zstd 1.5.5 tree that MAME bundles) now emits frames byte-identical to C zstd for the
  same hunk buffers, replacing the previous NuGet `ZstdSharp.Port` dependency.
- **`zstd` (raw Zstandard)** — same fix as `cdzs`; the encoder's `zstd` output is now
  byte-identical to `chdman createraw -c zstd`.

### VendoredZSTD replaces ZstdSharp.Port NuGet dependency

The `ZstdSharp.Port` NuGet package has been replaced by an in-repo `VendoredZSTD` project
containing a full C-to-C# port of the zstd 1.5.5 source tree (the same version MAME
bundles). Both the encoder and decoder are included. Every codec is vendored in-repo
(no native dependencies); the only runtime NuGet dependencies are the optional
`Microsoft.Extensions.Logging.Abstractions` logging abstraction and `System.IO.Hashing`.

### 38 bugs fixed from deep code review

A deep code review across the CLI, library, and battle harness fixed 38 bugs. Highlights:

- **Exit codes & error handling** — the CLI now returns proper exit codes (`0/1/3`),
  `CheckFile(Stream)` catches `IOException`, and `VerifyList` logs the exception type verbatim.
- **Encoding fixes** — `createcd` defaults to `cdlz,cdzl,cdfl`; `createhd --input` routes to
  `EncodeRaw`; `verify --inputparent` is passed to `CheckFileWithParent`; all create/copy
  commands require `--force` to overwrite; `dumpmeta --force` is implemented; `extractcd
  --splitbin` delegates to the library's per-track writer and `--outputbin` updates `.gdi`
  for GD-ROM; `LzmaStream.Seek` returns the correct position.
- **Concurrency** — the parallel-verification master error is now thread-safe
  (`StrongBox` + `Interlocked`), `DisposeAsync` drains per-thread codec states, and the
  read-ahead manager no longer over-releases its semaphore.
- **Robustness** — `ReadHunk(Span)` caches hunks on success, `FindRepeatedBlocks` validates
  map offset bounds, `ValidateSizeLimits` rejects `Unitbytes == 0`, `MemoryMappedFile` is
  disposed when view creation fails, and `extractraw` writes to a temp file before renaming.
- **Diagnostics** — progress callbacks use `Interlocked`, version display uses `Build` instead
  of `MinorRevision`, bug reports scrub PII, and API keys are no longer stored in plain text.
- **CLI helpers** — `--batch` filters by correct extensions, `Checkdir` filters exact `.chd`
  extension and skips symlinks, `help` covers all missing commands, and `addmeta` rejects
  non-ASCII tag names.

### Flaky-test fixes for .NET 8/9/10

Stabilized flaky tests so the full suite passes consistently on every target framework.

### Cleaner vendored code

Resolved all compiler, analyzer, and Rider-inspection warnings across `VendoredZSTD`
and `VendoredZlib`, including XML doc-comment and constant compile errors, and removed the
outdated `References/MissingFeatures.md`.

### Breaking changes

- **CLI binary renamed** — the CLI executable is now `CHDSharp` (e.g. `CHDSharp.exe`) instead
  of `CHDSharpCli`. Subcommand syntax changed to the `chdman` style (`CHDSharp createcd -o
  out.chd -i in.cue`); the old `--create/--createcd/--createhd/--copy` forms are replaced.
- **`ZstdSharp.Port` package removed** — code that referenced it directly must now use the
  library's own codecs; no action is needed for normal library use.

### NuGet Package

```
dotnet add package CHDSharp --version 1.4.0
```

### CLI Binaries

Pre-built self-contained single-file executables (binary renamed from `CHDSharpCli` to `CHDSharp`):

| Binary | Platform | Architecture |
|--------|----------|-------------|
| `CHDSharp_win-x64_v1.4.0.zip` | Windows | x64 |
| `CHDSharp_win-arm64_v1.4.0.zip` | Windows | ARM64 |
| `CHDSharp_linux-x64_v1.4.0.zip` | Linux | x64 |
| `CHDSharp_linux-arm64_v1.4.0.zip` | Linux | ARM64 |
| `CHDSharpTester_win-x64_v1.4.0.zip` | Windows | x64 |
| `CHDSharpTester_win-arm64_v1.4.0.zip` | Windows | ARM64 |

---

# CHDSharp v1.3.0 Release Notes

## Overview

CHDSharp v1.3.0 merges the encoder subsystem into the main library, adds hard disk metadata support, hardens security, and fixes critical decoder bugs. The library now provides full CHD read/write capabilities in a single NuGet package with zero native dependencies.

## What's New

### Merged Encoder into CHDSharpLib

The `CHDSharpEncoder` project has been merged into `CHDSharpLib`. The library now includes full CHD creation/encoding capabilities (`ChdEncoder`) alongside the existing reader. No separate package needed.

- **Raw binary encoding** -- `ChdEncoder.EncodeRaw()` with auto or custom hunk/unit sizes
- **CD image encoding** -- `ChdEncoder.EncodeCd()` from CUE, GDI, ISO, TOC, or NRG
- **Blank HD creation** -- `ChdEncoder.CreateBlank()` / `CreateBlankWithChs()` for zero-filled images
- **Re-compression** -- `ChdEncoder.Copy()` re-compresses existing CHDs with new codecs
- **Delta/parent CHDs** -- Create differential CHDs against a parent
- **All 10 codecs** -- zlib, zstd, lzma, huff, flac, cdzl, cdlz, cdzs, cdfl, none; best-per-hunk selection
- **Parallel encoding** -- 1-64 workers, deterministic output regardless of worker count
- **100% chdman match** -- Byte-identical output vs `chdman` for all codecs

### Hard Disk Metadata Support

- **IDNT metadata** -- Read/write `IDNT` metadata (ATA IDENTIFY DEVICE response, 512 bytes) preserving original drive model, serial, CHS geometry, and firmware revision. Access via `ChdFile.IdentData` property. `--ident <path>` flag on `createhd` CLI command.
- **KEY metadata** -- Read/write `KEY ` metadata (encryption key) used by OG Xbox and other platforms with encrypted HDD contents. Access via `ChdFile.KeyData` property.
- **CIS metadata** -- Read/write `CIS ` metadata (Card Information Structure) used by PC Engine CD and other PCMCIA platforms. Access via `ChdFile.PcmciaCisData` property.

### Security Hardening

- **Bounded metadata string parsing** -- Hardened track metadata parsing against crafted payloads. TYPE/SUBTYPE/PGTYPE/PGSUB fields are capped at 15 characters. Track metadata payloads > 4 KiB are rejected. Embedded null bytes in payloads are rejected. Metadata entries > 64 KiB are rejected at the storage layer.
- **Deflate decoder infinite-loop guard** -- Added `here.bits == 0` guards in the inflate state machine. When a Huffman table entry has `bits=0`, the decoder transitions to `Bad` mode and returns `Z_DATA_ERROR` instead of looping indefinitely.

### New APIs

- **`ChdImageStream`** -- `ChdFile.OpenAsStream()` returns a read-only, seekable `Stream` wrapping the decompressed CHD. Supports `Read`, `ReadAsync`, `Seek`, `Position`, and `Length`.
- **`Span<byte>` read overloads** -- `ReadHunk(uint, Span<byte>)` and `Read(ulong, Span<byte>, int)` for zero-copy paths.
- **Threaded read-ahead decompression** -- `ChdFile.ConfigureReadAhead(int)` enables background pre-decompression of upcoming hunks.
- **Lazy parent resolution** -- `ParentResolver` callback resolves parents by SHA1/MD5 hash on first read.
- **CD/GD-ROM track (TOC) parsing** -- Full track layout via `Tracks` property with `ChdTrackInfo`, CUE/GDI generation, and extraction.
- **LBA/MSF sector reads** -- `ReadSector()`, `ReadSectorMsf()`, and `ReadFrame()` for CD/GD-ROM sector access.
- **`UnitBytes` property** -- Derives sector size from metadata for all CHD versions.

### Bug Fixes

- Fixed VendoredZLib `#else` compilation branches using incorrect field names (snake_case vs PascalCase)
- Fixed deflate decoder infinite-loop on crafted input (miniz 3.1.2 fix parity)

## Supported Platforms

- **Target frameworks**: `net8.0`, `net9.0`, `net10.0`
- **Operating systems**: Windows, Linux, macOS
- **Zero native dependencies** -- all codecs implemented in pure C#

## NuGet Package

```
dotnet add package CHDSharp --version 1.3.0
```

## CLI Binaries

Pre-built self-contained single-file executables (binary renamed from `CHDSharpCli` to `CHDSharp`):

| Binary | Platform | Architecture |
|--------|----------|-------------|
| `CHDSharp_win-x64_v1.3.0.zip` | Windows | x64 |
| `CHDSharp_win-arm64_v1.3.0.zip` | Windows | ARM64 |
| `CHDSharp_linux-x64_v1.3.0.zip` | Linux | x64 |
| `CHDSharp_linux-arm64_v1.3.0.zip` | Linux | ARM64 |
| `CHDSharpTester_win-x64_v1.3.0.zip` | Windows | x64 |
| `CHDSharpTester_win-arm64_v1.3.0.zip` | Windows | ARM64 |

## Upgrade Notes

- The `CHDSharpEncoder` project is no longer available as a separate package. All encoder functionality is now in `CHDSharpLib` under the `CHDSharp.Encoder` namespace.
- The `ChdEncoder` class replaces the old `CHDSharpEncoder.ChdEncoder` class.
- All existing reading APIs remain unchanged and fully backward compatible.

## Acknowledgments

- **Peterson Fernandes** -- extended Gordon Jefferyes' original CHD reader into a full-featured library: encoder, CLI, NuGet package, VendoredZSTD, async/stream APIs, parent/child chaining, parallel verification and encoding, V5 compressed maps, DVD/GD-ROM/laserdisc support, 100% `chdman` byte-parity, and a comprehensive test suite
- **Gordon Jefferyes** -- original C# CHDSharp reader (RomVault)
- **MAME** -- CHD format specification and `chdman` reference implementation
- **libchdr** (Romain Tisseraud) -- C reference library
- **ZstdSharp.Port** (Oleg Stepanischev) -- pure C# Zstd port, vendored in-repo as `VendoredZSTD`
- **CUETools.Flake** (Grigory Chudov) -- FLAC encoder (LGPL 2.1)
