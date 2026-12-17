# CHDSharp v1.7.6 - What's New

**Released:** 2026-12-17 - [Full changelog](docs/ReleaseNotes.md) -
[NuGet](https://www.nuget.org/packages/CHDSharp/1.7.6) -
[NuGet CLI](https://www.nuget.org/packages/CHDSharp.Cli/1.7.6)

CHDSharp v1.7.6 is an encoder safety release. It fixes FLAC Rice-code and pooled zlib
`DeflateState` defects that could corrupt or crash hunk compression with
`IndexOutOfRangeException` (`Index was outside the bounds of the array.`) during `createcd`
encoding. No public API signatures or normal encoder outputs changed.

---

## Download (CLI)

| Platform | Bundle |
|----------|--------|
| Windows x64 | [`CHDSharp_win-x64_v1.7.6.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.6/CHDSharp_win-x64_v1.7.6.zip) |
| Windows ARM64 | [`CHDSharp_win-arm64_v1.7.6.zip`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.6/CHDSharp_win-arm64_v1.7.6.zip) |
| Linux x64 | [`CHDSharp_linux-x64_v1.7.6.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.6/CHDSharp_linux-x64_v1.7.6.tar.gz) |
| Linux ARM64 | [`CHDSharp_linux-arm64_v1.7.6.tar.gz`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.6/CHDSharp_linux-arm64_v1.7.6.tar.gz) |
| macOS Intel | [`CHDSharp_osx-x64_v1.7.6.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.6/CHDSharp_osx-x64_v1.7.6.dmg) |
| macOS Apple Silicon | [`CHDSharp_osx-arm64_v1.7.6.dmg`](https://github.com/purelogiccode/CHDSharp/releases/download/v1.7.6/CHDSharp_osx-arm64_v1.7.6.dmg) |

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

## FLAC encoder Rice-coding safety

The vendored FLAC encoder accumulated Rice partition residuals in 32-bit integers for normal
16-bit subframes. A pathological or extreme residual block could wrap a partition sum to 0 or 1,
making the partition search choose Rice parameter 0 for residuals with a folded magnitude of
`2^31` or more. The bit writer then received a negative or overflowing bit count and indexed its
buffer with a negative offset, throwing `IndexOutOfRangeException: Index was outside the bounds
of the array.` during `cdfl` encoding.

- `PrecomputePartitionSums` now always accumulates the partition sums in 64 bits.
- `SetPartitionedRice` computes the partition bit estimate in 64 bits and saturates instead of
  wrapping the 32-bit bit budget.
- `LibFlacBitWriter` validates bit counts and rejects negative or out-of-range writes and Rice
  code quotients that cannot be represented.

## Pooled zlib deflate state safety

`VendoredZLib` reuses pooled `DeflateState` instances across compressions. Three state fixes
stop stale or overflowing pooled state from corrupting later Huffman trees:

- `Tree.GenBitLen` now clears all 16 `bl_count` entries (`(MaxBits + 1) * sizeof(ushort)`), so
  the 15-bit bin cannot retain stale counts from a previous compression.
- `DeflateResetKeep` resets `PendingOutOffset` together with `Pending` and `PendingOut`.
- `ObjectPool.Return` enqueues within capacity and returns instead of decrementing the item
  count after every enqueue.

The bit-length tree overflow regression input is committed under
`CHDSharpEncoderTest/TestData/raw_deflate_tree_overflow.bin`; repeated compressions of the block
now round-trip safely.

## Regression tests and verification

- Added `RawDeflateTests.RepeatedCompression_TreeLengthOverflow_ReusesPooledStateSafely` and
  `VendoredFlacBitWriterTests` covering invalid writer bit counts, huge Rice codes and wrapped
  partition sums.
- Canonical Ape Escape (USA) and Alundra 2 (USA) `createcd` encodes remain byte-identical
  before and after the fixes.
- `dotnet build -c Release`: 0 warnings, 0 errors.
- `jb inspectcode CSharp_CHDSharp.sln --severity=WARNING`: **0 findings**.
- Library tests: **4,232 passed** and encoder tests: **459 passed** on `net8.0`, `net9.0`,
  `net10.0` and `net11.0` (**18,764 tests total**).
- Full battle harness vs `chdman` 0.289: **3,174/3,174 checks**, byte-identical output.
- No public API signatures changed and normal encoder output is byte-identical.
