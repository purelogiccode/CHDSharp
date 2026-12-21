# CHDSharp v1.7.8 - What's New

**Released:** 2026-12-21 - [Full changelog](docs/ReleaseNotes.md) -
[NuGet](https://www.nuget.org/packages/CHDSharp/1.7.8) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.8)

CHDSharp v1.7.8 is a raw-image and CUE validation release. It rejects empty raw/DVD/HDD inputs
and CUE sheets whose TRACK command precedes every FILE command instead of writing a
logical-size-0 CHD with an unreadable map or throwing an empty-path `ArgumentException`. No
public API signatures or normal encoder outputs changed.

---

## Download (CLI)

| Platform | Bundle |
|----------|--------|
| Windows x64 | [`CHDSharp_win-x64_v1.7.8.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.8/CHDSharp_win-x64_v1.7.8.zip) |
| Windows ARM64 | [`CHDSharp_win-arm64_v1.7.8.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.8/CHDSharp_win-arm64_v1.7.8.zip) |
| Linux x64 | [`CHDSharp_linux-x64_v1.7.8.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.8/CHDSharp_linux-x64_v1.7.8.tar.gz) |
| Linux ARM64 | [`CHDSharp_linux-arm64_v1.7.8.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.8/CHDSharp_linux-arm64_v1.7.8.tar.gz) |
| macOS Intel | [`CHDSharp_osx-x64_v1.7.8.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.8/CHDSharp_osx-x64_v1.7.8.dmg) |
| macOS Apple Silicon | [`CHDSharp_osx-arm64_v1.7.8.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.8/CHDSharp_osx-arm64_v1.7.8.dmg) |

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

## Empty raw images and malformed CUE TRACK order are rejected

An empty (0-byte) raw/DVD/HDD source previously produced a one-entry compressed map for a
logical size of zero; the decoder computes zero hunks, so the CRC check rejected the map
(`Header/map read failed: Chderrdecompressionerror`) and the encoder fell back to an
uncompressed CHD that failed verification as an empty image.

- `ChdEncoder.EncodeRaw` rejects a zero-length input slice with an
  `InvalidDataException` (`Input image contains no data (0 bytes)`) before any output file is
  created; `EncodeCore`/`EncodeUncompressed` no longer force a zero-hunk image to one hunk.

A CUE sheet with a `TRACK` line before any `FILE` line previously reached length resolution
with an empty file name and threw `ArgumentException: The path is empty. (Parameter 'path')`
from `FileInfo`.

- `CueParser` rejects a TRACK command with no preceding FILE command with a clear
  `InvalidDataException` naming the offending line.

## Tests and verification

- Added `CueParserTests.ParseCue_TrackWithoutFile_ThrowsInvalidData` and
  `CdEncoderValidationTests.EncodeRaw_EmptyStream_ThrowsAndLeavesNoOutput` /
  `EncodeRaw_EmptyFile_ThrowsAndLeavesNoOutput`.
- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.
- Library tests: **4,232 passed** and encoder tests: **466 passed** on `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (**18,792 tests total**).
- Full battle harness vs `chdman` 0.289: **3,174/3,174 checks**, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.
