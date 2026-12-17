# CHDSharp v1.7.7 - What's New

**Released:** 2026-12-17 - [Full changelog](docs/ReleaseNotes.md) -
[NuGet](https://www.nuget.org/packages/CHDSharp/1.7.7) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.7)

CHDSharp v1.7.7 is a CD descriptor validation release. It rejects track files that are missing,
empty or shorter than one CD sector instead of writing a logical-size-0 CHD with an unreadable
hunk map. No public API signatures or normal encoder outputs changed.

---

## Download (CLI)

| Platform | Bundle |
|----------|--------|
| Windows x64 | [`CHDSharp_win-x64_v1.7.7.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.7/CHDSharp_win-x64_v1.7.7.zip) |
| Windows ARM64 | [`CHDSharp_win-arm64_v1.7.7.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.7/CHDSharp_win-arm64_v1.7.7.zip) |
| Linux x64 | [`CHDSharp_linux-x64_v1.7.7.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.7/CHDSharp_linux-x64_v1.7.7.tar.gz) |
| Linux ARM64 | [`CHDSharp_linux-arm64_v1.7.7.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.7/CHDSharp_linux-arm64_v1.7.7.tar.gz) |
| macOS Intel | [`CHDSharp_osx-x64_v1.7.7.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.7/CHDSharp_osx-x64_v1.7.7.dmg) |
| macOS Apple Silicon | [`CHDSharp_osx-arm64_v1.7.7.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.7/CHDSharp_osx-arm64_v1.7.7.dmg) |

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

## Empty and truncated track files are rejected

A CUE sheet that references an existing zero-length BIN file previously produced a CHD with a
logical size of zero and an unreadable hunk map (`Header/map read failed: Decompression failed`).
Track files shorter than one CD sector had the same result.

- `CueParser` now treats a zero-length track file as missing, matching MAME `chdman`'s
  `couldn't find bin file` rejection.
- `ChdEncoder.EncodeCd` rejects a descriptor whose track files produce zero logical frames with
  a clear `InvalidDataException` before any output file is created, for CUE/GDI/TOC descriptors
  and both compressed and uncompressed codec settings.

## Tests and verification

- Added `CueParserTests.ZeroLengthBinFile_ThrowsFileNotFound`,
  `CueParserTests.UnindentedLineFeedCue_IsParsed`, and `CdEncoderValidationTests` covering
  zero-length and sub-sector track files with no output artifact left behind.
- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.
- Library tests: **4,232 passed** and encoder tests: **463 passed** on `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (**18,780 tests total**).
- Full battle harness vs `chdman` 0.289: **3,174/3,174 checks**, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.
