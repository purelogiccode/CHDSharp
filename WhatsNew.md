# CHDSharp v1.7.10 - What's New

**Released:** 2026-12-25 - [Full changelog](docs/ReleaseNotes.md) -
[NuGet](https://www.nuget.org/packages/CHDSharp/1.7.10) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.10)

CHDSharp v1.7.10 is a pooled zlib deflate-state cleanup release on top of v1.7.9. It makes the
`DeflateState` buffer release idempotent so a reused state cannot return the same pooled arrays
twice, clears the stream state on initialization failure, and updates the build-time analyzer
dependency. No public API signatures or normal encoder outputs changed.

---

## Download (CLI)

| Platform | Bundle |
|----------|--------|
| Windows x64 | [`CHDSharp_win-x64_v1.7.10.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.10/CHDSharp_win-x64_v1.7.10.zip) |
| Windows ARM64 | [`CHDSharp_win-arm64_v1.7.10.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.10/CHDSharp_win-arm64_v1.7.10.zip) |
| Linux x64 | [`CHDSharp_linux-x64_v1.7.10.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.10/CHDSharp_linux-x64_v1.7.10.tar.gz) |
| Linux ARM64 | [`CHDSharp_linux-arm64_v1.7.10.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.10/CHDSharp_linux-arm64_v1.7.10.tar.gz) |
| macOS Intel | [`CHDSharp_osx-x64_v1.7.10.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.10/CHDSharp_osx-x64_v1.7.10.dmg) |
| macOS Apple Silicon | [`CHDSharp_osx-arm64_v1.7.10.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.10/CHDSharp_osx-arm64_v1.7.10.dmg) |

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

## Pooled deflate buffers are released safely

`DeflateEnd` returned the rented `window`, `prev`, `head` and `pending_buf` arrays to
`ArrayPool<T>.Shared` without clearing the references on the pooled `DeflateState`. If a later
`DeflateInit` reusing that state failed partway through allocation, its cleanup path returned
the same arrays a second time, corrupting the shared pool; the error path also left
`strm.DeflateState` pointing at a state already returned to the object pool.

- `Deflater.ReturnBuffers` now centralizes returning the four rented buffers and nulls each
  reference, making the release idempotent for `DeflateEnd` and the `DeflateInit` error path.
- The `DeflateInit` error path now clears `strm.DeflateState` after returning the state.
- Added `RawDeflateTests.ReturnBuffers_ClearsRentedBuffersAndIsIdempotent`; `VendoredZLib`
  exposes its internals to `CHDSharpEncoderTest` for the regression test.

## Build and dependencies

- Bumped the build-time `Meziantou.Analyzer` package from 3.0.357 to 3.0.362 across every
  project and vendored library.

## Tests and verification

- `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.
- Library tests: **4,250 passed** and encoder tests: **467 passed** on `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (**18,868 tests total**).
- Full battle harness vs `chdman` 0.289: **3,174/3,174 checks**, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.
