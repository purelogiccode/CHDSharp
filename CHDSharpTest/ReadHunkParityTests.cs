using CHDSharp.Encoder;
using CHDSharp.Encoder.Models;
using EncoderMapEntry = CHDSharp.Encoder.Models.MapEntry;

namespace CHDSharp.Tests;

/// <summary>
///     Regression tests for chdman <c>read_hunk</c> parity in the synchronous read path
///     (<see cref="ChdFile.ReadHunk(uint, byte[], CancellationToken)" /> and
///     <see cref="ChdEncoder.Copy" />):
///     <list type="bullet">
///         <item>
///             A COMPRESSION_SELF entry is resolved to the entry it references, exactly like
///             chdman's recursive <c>read_hunk</c>: the target's type (including PARENT) and its
///             checksum apply. chdman supports a SELF entry that points at a PARENT entry; CHDSharp
///             used to fall through to "decompression failed" for that map.
///         </item>
///         <item>
///             A file I/O failure while reading compressed hunk data must surface as
///             <see cref="ChdError.Chderrreaderror" /> (chdman propagates its <c>file_read</c>
///             error), not as <see cref="ChdError.Chderrdecompressionerror" />.
///         </item>
///         <item>
///             <see cref="ChdEncoder.Copy" /> must name the codec and the codec-level diagnostic so
///             a bug report distinguishes corrupt data from a disk failure.
///         </item>
///     </list>
/// </summary>
public class ReadHunkParityTests : IDisposable
{
    private const uint HunkBytes = 4096;
    private const uint UnitBytes = 512;

    private readonly string _dir;

    /// <summary>Creates the per-test temporary directory.</summary>
    public ReadHunkParityTests()
    {
        _dir = Path.Combine(
            Path.GetTempPath(),
            "chdsharp_self_parity_" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_dir);
    }

    /// <summary>Removes the per-test temporary directory.</summary>
    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            /* best-effort cleanup */
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     A SELF hunk must use the referenced hunk's checksum: when the target's compressed payload
    ///     is altered (and still decodes), reading the SELF hunk must fail the target's CRC16 check.
    /// </summary>
    [Fact]
    public void ReadHunk_SelfReferenceUsesTargetHunkChecksum()
    {
        var chdPath = Path.Combine(_dir, "self-crc.chd");

        // Low-alphabet data guarantees the Huffman codec is chosen and that a single flipped
        // payload byte still decodes to a valid (different) symbol stream: only the hunk CRC16
        // can detect it, so this isolates the SELF/CRC behaviour.
        var data = new byte[HunkBytes * 3];
        for (var i = 0; i < HunkBytes; i++)
            data[i] = (byte)(i % 4);
        Array.Copy(data, 0, data, HunkBytes, HunkBytes); // hunk 1 is a duplicate -> SELF
        for (var i = 0; i < HunkBytes; i++)
            data[i + (2 * HunkBytes)] = (byte)((i % 4) + 4);

        using (var source = new MemoryStream(data))
        {
            ChdEncoder.EncodeRaw(
                source,
                chdPath,
                HunkBytes,
                UnitBytes,
                [CodecTags.Huff]
            );
        }

        var (offset, length, selfIndex) = ReadFirstStoredHunkAndSelfIndex(chdPath);
        Assert.NotEqual(uint.MaxValue, selfIndex);

        Assert.Equal(ChdError.Chderrnone, ChdFile.Open(chdPath, out var chd));
        using (chd)
        {
            var buffer = new byte[HunkBytes];
            Assert.Equal(ChdError.Chderrnone, chd!.ReadHunk(0, buffer));
            Assert.Equal(ChdError.Chderrnone, chd.ReadHunk(selfIndex, buffer));
        }

        // Flip a payload byte (past the tree header) without touching the map.
        using (var fs = new FileStream(chdPath, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = (long)offset + (length / 2);
            var value = fs.ReadByte();
            fs.Position--;
            fs.WriteByte((byte)(value ^ 0x5A));
        }

        Assert.Equal(ChdError.Chderrnone, ChdFile.Open(chdPath, out var corrupted));
        using (corrupted)
        {
            var buffer = new byte[HunkBytes];
            Assert.Equal(
                ChdError.Chderrdecompressionerror,
                corrupted!.ReadHunk(0, buffer)
            );
            Assert.Equal(
                ChdError.Chderrdecompressionerror,
                corrupted.ReadHunk(selfIndex, buffer)
            );
        }
    }

    /// <summary>
    ///     chdman's <c>read_hunk</c> recurses through a SELF reference, so a SELF entry may point at
    ///     a PARENT entry. CHDSharp used to fall through to "decompression failed" for that map.
    ///     This test rewrites the child's second PARENT entry into a SELF reference to the first
    ///     PARENT entry and expects the parent's data back.
    /// </summary>
    [Fact]
    public void ReadHunk_SelfReferenceToParentEntry_ResolvesLikeChdman()
    {
        var parentPath = Path.Combine(_dir, "self-parent.chd");
        var childPath = Path.Combine(_dir, "self-parent-child.chd");
        var data = new byte[HunkBytes * 2];
        for (var i = 0; i < HunkBytes; i++)
            data[i] = (byte)((i * 29 + 7) & 0xFF);
        Array.Copy(data, 0, data, HunkBytes, HunkBytes); // identical hunks -> PARENT entries

        using (var source = new MemoryStream(data))
        {
            ChdEncoder.EncodeRaw(source, parentPath, HunkBytes, UnitBytes, [CodecTags.Zlib]);
        }

        using (var source = new MemoryStream(data))
        {
            ChdEncoder.EncodeRaw(
                source,
                childPath,
                HunkBytes,
                UnitBytes,
                [CodecTags.Zlib],
                new ChdEncodeOptions { ParentPath = parentPath }
            );
        }

        var header = ReadHeader(childPath);
        Assert.Equal(CompressionType.Compressionparent, header.Map[0].Comptype);
        Assert.Equal(CompressionType.Compressionparent, header.Map[1].Comptype);

        RewriteMapEntryAsSelf(childPath, 1, 0);

        Assert.Equal(ChdError.Chderrnone, ChdFile.Open(childPath, parentPath, out var child));
        using (child)
        {
            var buffer = new byte[HunkBytes];
            Assert.Equal(ChdError.Chderrnone, child!.ReadHunk(1, buffer));
            Assert.Equal(data.AsSpan(0, (int)HunkBytes).ToArray(), buffer);
        }
    }

    /// <summary>
    ///     A simulated disk read failure while loading compressed hunk data must return
    ///     <see cref="ChdError.Chderrreaderror" />, matching chdman's propagation of the
    ///     underlying <c>file_read</c> error instead of blaming the codec.
    /// </summary>
    [Fact]
    public void ReadHunk_CompressedDataIoFailure_ReturnsReadError()
    {
        var chdPath = Path.Combine(_dir, "io-error.chd");
        var data = new byte[HunkBytes * 2];
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)(i * 17);

        using (var source = new MemoryStream(data))
        {
            ChdEncoder.EncodeRaw(source, chdPath, HunkBytes, UnitBytes, [CodecTags.Zlib]);
        }

        var (offset, length, _) = ReadFirstStoredHunkAndSelfIndex(chdPath);
        var bytes = File.ReadAllBytes(chdPath);

        using var faulty = new FaultingReadStream(bytes, (long)offset, (long)offset + length);
        Assert.Equal(ChdError.Chderrnone, ChdFile.Open(faulty, false, out var chd));
        using (chd)
        {
            var buffer = new byte[HunkBytes];
            Assert.Equal(ChdError.Chderrreaderror, chd!.ReadHunk(0, buffer));
        }
    }

    /// <summary>
    ///     <see cref="ChdEncoder.Copy" /> must surface the codec name and the codec-level
    ///     diagnostic (here a CRC16 mismatch) instead of a bare error code, so the caller can tell
    ///     a corrupt hunk from a disk failure.
    /// </summary>
    [Fact]
    public void Copy_CorruptHunk_ReportsCodecAndCrcDetail()
    {
        var chdPath = Path.Combine(_dir, "copy-detail.chd");
        var outputPath = Path.Combine(_dir, "copy-detail-out.chd");
        var data = new byte[HunkBytes * 2];
        for (var i = 0; i < HunkBytes; i++)
            data[i] = (byte)(i % 4);
        for (var i = 0; i < HunkBytes; i++)
            data[i + HunkBytes] = (byte)((i % 9) & 0xFF);

        using (var source = new MemoryStream(data))
        {
            ChdEncoder.EncodeRaw(source, chdPath, HunkBytes, UnitBytes, [CodecTags.Huff]);
        }

        var (offset, length, _) = ReadFirstStoredHunkAndSelfIndex(chdPath);
        using (var fs = new FileStream(chdPath, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = (long)offset + (length / 2);
            var value = fs.ReadByte();
            fs.Position--;
            fs.WriteByte((byte)(value ^ 0x5A));
        }

        var ex = Assert.Throws<InvalidDataException>(() =>
            ChdEncoder.Copy(chdPath, outputPath)
        );

        Assert.Contains("huff", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CRC16", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Reads the CHD header and returns the first stored hunk's file offset and length, plus
    ///     the index of the first SELF entry (or <see cref="uint.MaxValue" /> when there is none).
    /// </summary>
    /// <param name="chdPath">CHD file to inspect.</param>
    /// <returns>The first stored hunk location and the first SELF hunk index.</returns>
    private static (ulong Offset, uint Length, uint SelfIndex) ReadFirstStoredHunkAndSelfIndex(
        string chdPath
    )
    {
        var header = ReadHeader(chdPath);

        var stored = header.Map[0];
        Assert.True(stored.Length > 0);

        var selfIndex = uint.MaxValue;
        for (uint i = 0; i < header.Map.Length; i++)
        {
            if (header.Map[i].Comptype == CompressionType.Compressionself)
            {
                selfIndex = i;
                break;
            }
        }

        return (stored.Offset, stored.Length, selfIndex);
    }

    /// <summary>Parses the V5 header and hunk map of a CHD.</summary>
    /// <param name="chdPath">CHD file to read.</param>
    /// <returns>The parsed header, including the decoded map.</returns>
    private static ChdHeader ReadHeader(string chdPath)
    {
        using var fs = File.OpenRead(chdPath);
        Assert.True(Chd.CheckHeader(fs, out _, out var version));
        Assert.Equal(ChdError.Chderrnone, ChdHeaders.ReadHeaderByVersion(fs, version, out var header));
        return header;
    }

    /// <summary>
    ///     Rewrites one hunk-map entry into a SELF reference to <paramref name="targetHunkIndex" />,
    ///     re-compresses the whole map and repoints the header's <c>mapoffset</c>. Used to build the
    ///     SELF-to-PARENT map chdman accepts but CHDSharp previously rejected.
    /// </summary>
    /// <param name="chdPath">CHD file to modify in place.</param>
    /// <param name="entryIndex">Map entry to replace.</param>
    /// <param name="targetHunkIndex">Hunk index the SELF entry should reference.</param>
    private static void RewriteMapEntryAsSelf(
        string chdPath,
        int entryIndex,
        ulong targetHunkIndex
    )
    {
        using var fs = new FileStream(chdPath, FileMode.Open, FileAccess.ReadWrite);
        Assert.True(Chd.CheckHeader(fs, out _, out var version));
        Assert.Equal(ChdError.Chderrnone, ChdHeaders.ReadHeaderByVersion(fs, version, out var header));

        var entries = new EncoderMapEntry[header.Map.Length];
        for (var i = 0; i < header.Map.Length; i++)
        {
            var source = header.Map[i];
            entries[i] = new EncoderMapEntry
            {
                Compression = (byte)source.Comptype,
                CompLength = source.Length,
                Offset = source.Offset,
                Crc16 = source.Crc16 ?? 0
            };
        }

        entries[entryIndex] = new EncoderMapEntry
        {
            Compression = EncoderMapEntry.CompressionSelf,
            CompLength = 0,
            Offset = targetHunkIndex,
            Crc16 = 0
        };

        var map = MapCompressor.Compress(
            entries,
            header.Totalblocks,
            header.Blocksize,
            header.Unitbytes
        );

        var mapOffset = (ulong)fs.Length;
        fs.Position = fs.Length;
        fs.Write(map, 0, map.Length);

        // V5 header: mapoffset is the big-endian u64 at byte 40.
        var patch = new byte[8];
        for (var i = 0; i < patch.Length; i++)
            patch[i] = (byte)(mapOffset >> (56 - (8 * i)));
        fs.Position = 40;
        fs.Write(patch, 0, patch.Length);
    }

    /// <summary>
    ///     A seekable, read-only stream over an in-memory CHD that throws <see cref="IOException" />
    ///     when a read touches the configured byte range, simulating a failing disk or network
    ///     share without needing one.
    /// </summary>
    private sealed class FaultingReadStream : Stream
    {
        private readonly long _faultEnd;
        private readonly long _faultStart;
        private readonly MemoryStream _inner;

        /// <summary>Initializes the stream over the supplied bytes.</summary>
        /// <param name="data">The complete CHD bytes.</param>
        /// <param name="faultStart">First byte offset that fails.</param>
        /// <param name="faultEnd">Offset just past the failing range.</param>
        internal FaultingReadStream(byte[] data, long faultStart, long faultEnd)
        {
            _inner = new MemoryStream(data, false);
            _faultStart = faultStart;
            _faultEnd = faultEnd;
        }

        /// <inheritdoc />
        public override bool CanRead => true;

        /// <inheritdoc />
        public override bool CanSeek => true;

        /// <inheritdoc />
        public override bool CanWrite => false;

        /// <inheritdoc />
        public override long Length => _inner.Length;

        /// <inheritdoc />
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count)
        {
            var position = _inner.Position;
            if (position >= _faultStart && position < _faultEnd)
                throw new IOException("simulated disk read failure");

            // Never let a read start before the fault range and run into it.
            var beforeFault = _faultStart - position;
            if (beforeFault > 0 && count > beforeFault)
                count = (int)beforeFault;

            return _inner.Read(buffer, offset, count);
        }

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        /// <inheritdoc />
        public override void Flush()
        {
        }

        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();

            base.Dispose(disposing);
        }
    }
}
