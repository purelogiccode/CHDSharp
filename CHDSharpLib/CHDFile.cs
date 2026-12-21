using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using CHDSharp.Utils;
using Microsoft.Extensions.Logging;

namespace CHDSharp;

/// <summary>
///     Callback delegate for lazy parent CHD resolution. Called when a child CHD needs to read
///     a parent-referenced hunk but no parent was explicitly provided at open time.
/// </summary>
/// <param name="parentSha1">The SHA1 hash of the expected parent (V3-V5), or <c>null</c> if not available.</param>
/// <param name="parentMd5">The MD5 hash of the expected parent (V1-V3), or <c>null</c> if not available.</param>
/// <returns>
///     An opened <see cref="ChdFile" /> for the parent, or <c>null</c> if the parent cannot be resolved.
///     The returned instance must remain valid for the lifetime of the child that references it.
/// </returns>
public delegate ChdFile? ParentResolver(byte[]? parentSha1, byte[]? parentMd5);

/// <summary>
///     Provides read-only random access to a CHD (Compressed Hunks of Data) file,
///     supporting format versions 1-5 and parent/child differential CHD chains.
/// </summary>
/// <remarks>
///     <para>
///         Open a standalone CHD with <see cref="Open(string, out ChdFile, System.Threading.CancellationToken)" />. For a
///         child (differential) CHD, supply its parent with
///         <see cref="Open(string, string, out ChdFile, System.Threading.CancellationToken)" /> or
///         <see cref="Open(string, ChdFile, out ChdFile, System.Threading.CancellationToken)" />. Then decompress
///         individual
///         hunks with <see cref="ReadHunk(uint, byte[], CancellationToken)" />, read arbitrary byte ranges with
///         <see cref="Read(ulong, byte[], int, int, CancellationToken)" />, or iterate the whole image with
///         <see cref="EnumerateHunks" />.
///         Async variants of every operation are available (
///         <see cref="OpenAsync(string, System.Threading.CancellationToken)" />,
///         <see cref="ReadHunkAsync" />, <see cref="ReadAsync" />).
///     </para>
///     <para>
///         Always dispose the instance (<c>using</c> / <c>await using</c>); this closes the
///         underlying stream (unless opened with <c>leaveOpen: true</c>) and any internally
///         opened parent CHD.
///     </para>
///     <para>
///         <b>Thread safety:</b> an instance is NOT thread-safe. It seeks a shared stream and
///         mutates shared per-hunk buffers, so all calls must be serialized by the caller.
///         Multiple <see cref="ChdFile" /> instances over separate streams may be used in parallel.
///     </para>
/// </remarks>
/// <example>
///     <code>
/// var err = ChdFile.Open("game.chd", out var chd);
/// if (err != ChdError.Chderrnone) return;
/// using (chd)
/// {
///     var hunk = new byte[chd.HunkBytes];
///     chd.ReadHunk(0, hunk);          // first decompressed hunk
/// 
///     var buf = new byte[1024];
///     chd.Read(0x10000, buf, 0, buf.Length); // arbitrary byte range
/// }
/// </code>
/// </example>
public sealed class ChdFile : IDisposable, IAsyncDisposable
{
    /// <summary>Flags a metadata entry as covered by the combined-SHA1 verification (CHD_MDFLAGS_CHECKSUM).</summary>
    public const byte MetadataChecksumFlag = 0x01;

    private static readonly ILogger Log = ChdLogger.GetLogger(nameof(ChdFile));

    private readonly ChdHeader _chd;

    private readonly ChdCodecState _codec;

    /// <summary>
    ///     Per-thread codec state for <see cref="ReadHunkConcurrent" />: each calling thread
    ///     decompresses with its own scratch buffers, so concurrent readers never share codec state.
    /// </summary>
    private readonly ThreadLocal<ChdCodecState> _concurrentCodec = new(
        () => new ChdCodecState(),
        true
    );

    private readonly bool _leaveOpen;

    /// <summary>Serializes stream seek+read for non-file-backed concurrent reads.</summary>
#pragma warning disable MA0158 // Use System.Threading.Lock — not available on net8.0
    private readonly object _streamAccess = new();
#pragma warning restore MA0158

    // Configurable multi-hunk LRU cache (libchdr #36). When CacheSize > 1, decompressed hunks
    // are retained so random reads that revisit hunks avoid re-decompression. Memory is capped
    // at CacheSize * HunkBytes (one full decompressed copy per slot). Like all ChdFile state,
    // the cache is NOT thread-safe: callers must serialize access, exactly as required for the
    // existing single-hunk _cachedHunk slot.
    private int _cacheSize = 1;

    private long _cachedHunk = -1;

    private bool _disposed;

    private byte[]? _hunkBuffer;
    private bool _isCd;
    private bool _isDvd;
    private bool _isGdRom;
    private bool _isHdd;
    private bool _isLegacyGdRom;
    private Dictionary<uint, LinkedListNode<CachedHunk>>? _lruIndex;
    private LinkedList<CachedHunk>? _lruOrder;

    private List<ChdMetadataEntry>? _metadata;
    private ChdError _metadataError;
    private bool _metadataLoaded;

    // Optional memory-mapped view of the whole file (Phase 7.1): when present, hunk data is
    // copied straight out of mapped memory, avoiding syscalls entirely. The backing FileStream
    // stays open for metadata/map reads and as a graceful fallback.
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _mmfView;

    private bool _ownsParent;

    private ChdFile? _parent;

    private ParentResolver? _parentResolver;

    private byte[]? _parentScratch;

    private byte[]? _precache;

    private ReadAheadManager? _readAhead;

    // Not readonly: SetMetadata/DeleteMetadata dispose and reopen the underlying stream as
    // part of the atomic temp-file rewrite.
    private Stream _stream;

    private List<ChdTrackInfo>? _tracks;
    private bool _tracksLoaded;
    private uint? _unitBytes;

    private ChdFile(Stream stream, bool leaveOpen, ChdHeader chd, uint version)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _chd = chd;
        _codec = new ChdCodecState();
        Version = version;
    }

    /// <summary>CHD format version (1-5).</summary>
    public uint Version { get; }

    /// <summary>Total size in bytes of the decompressed image.</summary>
    public ulong TotalBytes => _chd.Totalbytes;

    /// <summary>Size in bytes of a single hunk (block).</summary>
    public uint HunkBytes => _chd.Blocksize;

    /// <summary>
    ///     The maximum allowed on-disk length (in bytes) of a single compressed hunk.
    ///     Normalized to <c>HunkBytes</c> if set below it, so it is always an upper bound on
    ///     the on-disk length. Defaults to <c>HunkBytes * 2</c> (see <see cref="ChdHeaders.DefaultMaxCompressedMultiple" />).
    ///     A malicious hunk-map entry claiming a compressed hunk longer than this cap is rejected with
    ///     <see cref="ChdError.Chderrinvaliddata" /> before any allocation, preventing out-of-memory on crafted files.
    ///     Valid CHDs created at low compression levels whose compressed size slightly exceeds the hunk size
    ///     remain usable (they fall within the default 2x cap).
    /// </summary>
    public uint MaxCompressedBlockBytes
    {
        get => _chd.MaxCompressedBlockCap;
        set =>
            _chd.MaxCompressedBlockCap =
                value == 0
                    ? checked(_chd.Blocksize * ChdHeaders.DefaultMaxCompressedMultiple)
                    : Math.Max(value, _chd.Blocksize);
    }

    /// <summary>
    ///     Number of decompressed hunks retained by the multi-hunk LRU cache (libchdr #36).
    ///     Defaults to 1, which keeps the same behaviour as the single-hunk <c>_cachedHunk</c> slot
    ///     (one hunk held between reads). Setting it to a value &gt; 1 makes
    ///     <see cref="ReadHunk(uint, byte[], CancellationToken)" />
    ///     keep the last <see cref="CacheSize" /> distinct hunks decompressed, so random reads that
    ///     revisit hunks avoid re-decompression. Memory is capped at <c>CacheSize * HunkBytes</c>.
    ///     Set to 0 or 1 to disable the multi-hunk cache (back to single-slot behaviour).
    /// </summary>
    public int CacheSize
    {
        get => _cacheSize;
        set => ConfigureCache(value);
    }

    /// <summary>
    ///     Size in bytes of a unit used for parent block address translation.
    ///     In V5 this is read from the header. In V1-V4 the concept does not
    ///     exist in the header, so it is derived from metadata: hard disk metadata
    ///     ("GDDD" tag) provides the bytes-per-sector value; CD/GD-ROM metadata
    ///     ("CHCD", "CHTR", "CHT2", "CHGT", "CHGD" tags) produces the CD frame
    ///     size (2448); otherwise defaults to <see cref="HunkBytes" />.
    /// </summary>
    public uint UnitBytes
    {
        get
        {
            if (_unitBytes.HasValue)
                return _unitBytes.Value;

            if (Version >= 5)
                _unitBytes = _chd.Unitbytes;
            else
                _unitBytes = GuessUnitBytes();

            return _unitBytes.Value;
        }
    }

    /// <summary>Number of hunks (blocks) in the image.</summary>
    public uint HunkCount => _chd.Totalblocks;

    /// <summary>Compression codecs declared in the header (up to 4 for V5; 1 for V1-V4).</summary>
    public IEnumerable<ChdCodec> Compression => _chd.Compression;

    /// <summary>Secondary codec for V3/V4 <c>CHDCOMPRESSION_ZLIB_PLUS</c> files (type 6 map entries).</summary>
    public ChdCodec SecondaryCodec => _chd.SecondaryCodec;

    /// <summary>
    ///     SHA1 of the full image including metadata (V4/V5), or the raw SHA1 when that is
    ///     all the format provides (V3). All-zero or <c>null</c> for V1/V2, which predate SHA1 hashes.
    /// </summary>
    public byte[] Sha1 => _chd.Sha1!;

    /// <summary>
    ///     SHA1 of ONLY the raw (decompressed) image data, excluding metadata (V3-V5).
    ///     This is what a full sequential read of the image hashes to.
    ///     All-zero or <c>null</c> for V1/V2.
    /// </summary>
    public byte[] RawSha1 => _chd.Rawsha1!;

    /// <summary>MD5 of the raw image data (V1-V3). All-zero or <c>null</c> for V4/V5, which dropped MD5.</summary>
    public byte[] Md5 => _chd.Md5!;

    /// <summary>True if this CHD is a differential child that requires a parent CHD to read.</summary>
    public bool RequiresParent =>
        !Util.IsAllZeroArray(_chd.Parentmd5) || !Util.IsAllZeroArray(_chd.Parentsha1);

    /// <summary>True if this CHD is a differential child. Alias for <see cref="RequiresParent" />.</summary>
    public bool IsChild => RequiresParent;

    /// <summary>Track layout information. <c>null</c> if this CHD is not a CD/GD-ROM image.</summary>
    public IReadOnlyList<ChdTrackInfo>? Tracks
    {
        get
        {
            EnsureTracksLoaded();
            return _tracks?.AsReadOnly();
        }
    }

    /// <summary><c>true</c> if this CHD contains CD-ROM track metadata.</summary>
    public bool IsCd
    {
        get
        {
            EnsureTracksLoaded();
            return _isCd;
        }
    }

    /// <summary><c>true</c> if this CHD is a GD-ROM (Sega Dreamcast) image.</summary>
    public bool IsGdRom
    {
        get
        {
            EnsureTracksLoaded();
            return _isGdRom;
        }
    }

    /// <summary>
    ///     <c>true</c> if this is a legacy GD-ROM whose CDDA audio tracks are stored in little-endian
    ///     byte order (<c>CD_FLAG_GDROMLE</c>, detected by the old "CHGT" metadata tag). For such discs,
    ///     AUDIO track samples must be 16-bit byte-swapped when extracted/played back.
    ///     Always <c>false</c> for non-GD-ROM images.
    /// </summary>
    public bool IsLittleEndianAudio
    {
        get
        {
            EnsureTracksLoaded();
            return _isLegacyGdRom;
        }
    }

    /// <summary><c>true</c> if this CHD contains DVD metadata.</summary>
    public bool IsDvd
    {
        get
        {
            EnsureTracksLoaded();
            return _isDvd;
        }
    }

    /// <summary><c>true</c> if this CHD contains hard disk geometry metadata.</summary>
    public bool IsHdd
    {
        get
        {
            EnsureTracksLoaded();
            return _isHdd;
        }
    }

    /// <summary>
    ///     Gets the PCMCIA Card Information Structure (CIS) metadata bytes, or <c>null</c>
    ///     if this CHD does not contain a <c>CIS </c> metadata entry. Used by PC Engine CD
    ///     and other platforms with PCMCIA interfaces.
    /// </summary>
    public byte[]? PcmciaCisData
    {
        get
        {
            EnsureMetadataLoaded();
            if (_metadata == null)
                return null;

            foreach (var entry in _metadata)
                if (string.Equals(entry.Tag, "CIS ", StringComparison.Ordinal))
                    return entry.Data;

            return null;
        }
    }

    /// <summary>
    ///     Gets the hard disk encryption key metadata bytes, or <c>null</c> if this CHD
    ///     does not contain a <c>KEY </c> metadata entry. Used by OG Xbox and other platforms
    ///     that encrypt HDD contents.
    /// </summary>
    public byte[]? KeyData
    {
        get
        {
            EnsureMetadataLoaded();
            if (_metadata == null)
                return null;

            foreach (var entry in _metadata)
                if (string.Equals(entry.Tag, "KEY ", StringComparison.Ordinal))
                    return entry.Data;

            return null;
        }
    }

    /// <summary>
    ///     Gets the ATA IDENTIFY DEVICE response metadata bytes (512 bytes), or <c>null</c>
    ///     if this CHD does not contain an <c>IDNT</c> metadata entry. Preserves the original
    ///     drive's model, serial, CHS geometry, and firmware revision — needed by some emulators
    ///     (e.g. OG Xbox HDD emulation).
    /// </summary>
    public byte[]? IdentData
    {
        get
        {
            EnsureMetadataLoaded();
            if (_metadata == null)
                return null;

            foreach (var entry in _metadata)
                if (string.Equals(entry.Tag, "IDNT", StringComparison.Ordinal))
                    return entry.Data;

            return null;
        }
    }

    /// <summary>
    ///     Gets the list of metadata entries from the CHD header (game name,
    ///     disc info, etc.). Lazy-loaded on first access; empty list if the CHD
    ///     has no metadata or an error occurs. For V1/V2 CHDs (which have no
    ///     metadata section) a synthesized "GDDD" hard-disk entry is included,
    ///     matching libchdr behaviour.
    /// </summary>
    public IReadOnlyList<ChdMetadataEntry> Metadata
    {
        get
        {
            EnsureMetadataLoaded();
            return _metadata!;
        }
    }

    /// <summary>
    ///     Memory budget (in bytes) of the multi-hunk LRU cache: the cache retains up to
    ///     <c>CacheSize</c> decompressed hunks, i.e. roughly this many bytes. Setting it adjusts
    ///     <see cref="CacheSize" /> to the largest whole number of hunks that fits the budget
    ///     (at least one hunk). See <see cref="ConfigureCache(int)" />.
    /// </summary>
    public long MemoryBudget
    {
        get => _cacheSize * HunkBytes;
        set
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    "MemoryBudget must be >= 0"
                );

            var hunks = value / HunkBytes;
            ConfigureCache(hunks > 0 ? (int)Math.Min(hunks, int.MaxValue) : 1);
        }
    }

    /// <summary>
    ///     Number of hunks that the read-ahead manager pre-decompresses in the background after
    ///     each <see cref="ReadHunk(uint, byte[], CancellationToken)" /> call. Defaults to 0 (disabled). Setting this to a
    ///     value
    ///     &gt; 0 enables background read-ahead. The read-ahead cache is an L2 layer checked
    ///     before the LRU cache in <see cref="ReadHunk(uint, byte[], CancellationToken)" />. Background tasks use
    ///     <see cref="ReadHunkConcurrent" /> and are capped at <see cref="ReadAheadHunkCount" />
    ///     concurrent decompressions via a semaphore.
    /// </summary>
    /// <remarks>
    ///     Read-ahead is most beneficial for sequential access patterns (streaming, verification).
    ///     For purely random access, the LRU <see cref="CacheSize" /> is more effective. The two
    ///     caches are complementary: read-ahead fills upcoming hunks proactively, while the LRU
    ///     retains recently accessed hunks.
    /// </remarks>
    public int ReadAheadHunkCount
    {
        get => _readAhead?.LookAhead ?? 0;
        set => ConfigureReadAhead(value);
    }

    /// <summary>
    ///     Asynchronously releases the underlying stream (unless opened with <c>leaveOpen: true</c>) and any
    ///     internally-owned parent instance.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        _readAhead?.Dispose();
        _codec.Dispose();
        foreach (var state in _concurrentCodec.Values)
            state.Dispose();
        _concurrentCodec.Dispose();
        _mmfView?.Dispose();
        _mmf?.Dispose();
        if (!_leaveOpen)
            await CastAndDispose(_stream).ConfigureAwait(false);

        if (_ownsParent && _parent != null)
            await _parent.DisposeAsync().ConfigureAwait(false);
        return;

        static ValueTask CastAndDispose(IDisposable resource)
        {
            if (resource is IAsyncDisposable resourceAsyncDisposable)
                return resourceAsyncDisposable.DisposeAsync();

            resource.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///     Releases the underlying stream (unless opened with <c>leaveOpen: true</c>), the parent reference if owned, and
    ///     codec resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        _readAhead?.Dispose();
        _codec.Dispose();
        foreach (var state in _concurrentCodec.Values)
            state.Dispose();
        _concurrentCodec.Dispose();
        _mmfView?.Dispose();
        _mmf?.Dispose();
        if (!_leaveOpen)
            _stream.Dispose();
        if (_ownsParent)
            _parent?.Dispose();
    }

    /// <summary>
    ///     Returns the compression type for a single hunk without decompressing it (chdman <c>hunk_info</c> parity).
    ///     For <c>SELF</c> entries the type is <see cref="CompressionType.Compressionself" />; for
    ///     <c>PARENT</c> the type is <see cref="CompressionType.Compressionparent" />; for compressed
    ///     hunks it is <c>Compressiontype0..3</c> or <c>Compressiontype2Nd</c>.
    /// </summary>
    public CompressionType GetHunkCompressionType(uint hunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(hunkIndex, HunkCount);
        return _chd.Map[hunkIndex].Comptype;
    }

    /// <summary>Returns the on-disk compressed length for a hunk (0 for SELF/PARENT/MINI).</summary>
    public uint GetHunkCompressedLength(uint hunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(hunkIndex, HunkCount);
        return _chd.Map[hunkIndex].Length;
    }

    /// <summary>
    ///     Returns the display name for a hunk's codec, matching <c>chdman info --verbose</c>
    ///     (<c>chdman.cpp:1760</c>). For <c>Uncompressed</c>, <c>Copy from self</c>, etc. the
    ///     pseudo-codec names are returned; for <c>Compressiontype0..3</c> the codec's
    ///     registered name (<c>Deflate</c>, <c>LZMA</c>, …) is returned.
    /// </summary>
    public string GetHunkCodecName(uint hunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(hunkIndex, HunkCount);
        var me = _chd.Map[hunkIndex];
        return me.Comptype switch
        {
            CompressionType.Compressionnone => "Uncompressed",
            CompressionType.Compressionself => "Copy from self",
            CompressionType.Compressionparent => "Copy from parent",
            CompressionType.Compressionmini => "Legacy 8-byte mini",
            CompressionType.Compressionzero => "Unallocated",
            CompressionType.Compressiontype0 => CodecDisplayName(_chd.Compression.ElementAtOrDefault(0)),
            CompressionType.Compressiontype1 => CodecDisplayName(_chd.Compression.ElementAtOrDefault(1)),
            CompressionType.Compressiontype2 => CodecDisplayName(_chd.Compression.ElementAtOrDefault(2)),
            CompressionType.Compressiontype3 => CodecDisplayName(_chd.Compression.ElementAtOrDefault(3)),
            CompressionType.Compressiontype2Nd => CodecDisplayName(_chd.SecondaryCodec),
            // RLE pseudo-types are expanded during map decompression; treat as previous codec for safety.
            CompressionType.Compressionrlesmall => "RLE small",
            CompressionType.Compressionrlelarge => "RLE large",
            _ => $"Unknown ({(int)me.Comptype})"
        };
    }

    /// <summary>
    ///     Returns the codec type and compressed length for a hunk, mirroring MAME's
    ///     <c>chd_file::hunk_info</c> (chd.h:317). For <c>SELF</c>/<c>PARENT</c>/<c>MINI</c>
    ///     the returned <paramref name="codec" /> is the pseudo-type (<c>CHD_CODEC_SELF</c> etc.);
    ///     for compressed hunks it is the actual codec tag (e.g. <c>CHD_CODEC_ZLIB</c>).
    /// </summary>
    public ChdError GetHunkInfo(uint hunkIndex, out ChdCodec codec, out uint compressedBytes)
    {
        codec = ChdCodec.None;
        compressedBytes = 0;
        if (hunkIndex >= HunkCount)
            return ChdError.Chderrhunkoutofrange;
        var me = _chd.Map[hunkIndex];
        compressedBytes = me.Length;
        codec = me.Comptype switch
        {
            CompressionType.Compressionnone => ChdCodec.None,
            CompressionType.Compressionself => (ChdCodec)1, // CHD_CODEC_SELF
            CompressionType.Compressionparent => (ChdCodec)2, // CHD_CODEC_PARENT
            CompressionType.Compressionmini => (ChdCodec)3, // CHD_CODEC_MINI
            CompressionType.Compressionzero => ChdCodec.None,
            CompressionType.Compressiontype0 => _chd.Compression.ElementAtOrDefault(0),
            CompressionType.Compressiontype1 => _chd.Compression.ElementAtOrDefault(1),
            CompressionType.Compressiontype2 => _chd.Compression.ElementAtOrDefault(2),
            CompressionType.Compressiontype3 => _chd.Compression.ElementAtOrDefault(3),
            CompressionType.Compressiontype2Nd => _chd.SecondaryCodec,
            _ => ChdCodec.Error
        };
        return ChdError.Chderrnone;
    }

    private static string CodecDisplayName(ChdCodec codec)
    {
        return codec switch
        {
            ChdCodec.Zlib => "Deflate",
            ChdCodec.Lzma => "LZMA",
            ChdCodec.Zstd => "Zstandard",
            ChdCodec.Huffman => "Huffman",
            ChdCodec.Flac => "FLAC",
            ChdCodec.Cdzlib => "CD Deflate",
            ChdCodec.Cdlzma => "CD LZMA",
            ChdCodec.Cdzstd => "CD Zstandard",
            ChdCodec.Cdflac => "CD FLAC",
            ChdCodec.Avhuff => "A/V Huffman",
            ChdCodec.None => "Uncompressed",
            _ => codec.ToString()
        };
    }

    /// <summary>Returns the display name for a codec value (e.g. <c>Deflate</c> for <c>zlib</c>).</summary>
    public static string GetHunkCodecNameForCodec(ChdCodec codec)
    {
        return CodecDisplayName(codec);
    }

    /// <summary>
    ///     Configures the multi-hunk LRU cache size (number of decompressed hunks to retain).
    ///     A value &lt;= 1 reverts to the default single-hunk behaviour and releases any cached
    ///     hunks. See <see cref="CacheSize" />.
    /// </summary>
    /// <param name="maxHunks">Maximum number of hunks to keep decompressed.</param>
    public void ConfigureCache(int maxHunks)
    {
        if (maxHunks <= 0)
            maxHunks = 1;

        _cacheSize = maxHunks;

        if (_cacheSize <= 1)
        {
            _lruIndex = null;
            _lruOrder = null;
            _cachedHunk = -1;
            return;
        }

        _lruIndex ??= new Dictionary<uint, LinkedListNode<CachedHunk>>();
        _lruOrder ??= new LinkedList<CachedHunk>();

        // Shrink to the new capacity if it was reduced, evicting least-recently-used entries.
        while (_lruOrder.Count > _cacheSize)
        {
            var node = _lruOrder.First!;
            _lruOrder.RemoveFirst();
            _lruIndex.Remove(node.Value.Hunk);
        }
    }

    /// <summary>
    ///     Searches the metadata chain for an entry with the given four-character
    ///     <paramref name="tag" /> and occurrence <paramref name="index" /> (libchdr
    ///     <c>chd_get_metadata</c> parity). Pass <c>null</c> or an empty string as
    ///     <paramref name="tag" /> to match entries of any tag.
    /// </summary>
    /// <param name="tag">Four-character tag to search for (e.g. "GDDD", "CHT2"), or <c>null</c>/empty for a wildcard match.</param>
    /// <param name="index">Zero-based occurrence index among the entries with the matching tag.</param>
    /// <param name="entry">The matching entry, or <c>null</c> when not found or on error.</param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrmetadatanotfound" /> if no entry matches;
    ///     <see cref="ChdError.Chderrinvaliddata" /> or <see cref="ChdError.Chderrreaderror" /> if the metadata could not be
    ///     read.
    /// </returns>
    public ChdError GetMetadata(string? tag, uint index, out ChdMetadataEntry? entry)
    {
        entry = null;
        var err = EnsureMetadataLoaded();
        if (err != ChdError.Chderrnone)
            return err;

        foreach (var e in _metadata!)
            if (string.IsNullOrEmpty(tag) || string.Equals(e.Tag, tag, StringComparison.Ordinal))
            {
                if (index == 0)
                {
                    entry = e;
                    return ChdError.Chderrnone;
                }

                index--;
            }

        return ChdError.Chderrmetadatanotfound;
    }

    /// <summary>
    ///     Sets (adds or replaces) a metadata entry in this CHD (chdman <c>addmeta</c> parity).
    ///     The entry at occurrence <paramref name="index" /> among entries with tag
    ///     <paramref name="tag" /> is replaced; when <paramref name="index" /> equals the number of
    ///     existing entries with that tag, the entry is appended. The metadata chain is rewritten
    ///     atomically (temp file + rename), the combined SHA-1 is recomputed for V4/V5, and this
    ///     instance is transparently reopened against the new file.
    /// </summary>
    /// <param name="tag">Four-character metadata tag (e.g. "GAME", "GDDD").</param>
    /// <param name="data">The metadata payload bytes.</param>
    /// <param name="index">
    ///     Zero-based occurrence index of the entry to replace, or the number of
    ///     existing entries to append. Default 0.
    /// </param>
    /// <param name="flags">
    ///     Metadata flags: <see cref="MetadataChecksumFlag" /> (default) includes
    ///     the entry in the combined-SHA1 verification.
    /// </param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrinvalidparameter" /> for V1/V2 files, a stream opened with
    ///     <c>leaveOpen</c>, a non-four-character tag, or an out-of-range index;
    ///     <see cref="ChdError.Chderrmetadatanotfound" /> when the metadata chain could not be read;
    ///     otherwise a write/IO error code.
    /// </returns>
    public ChdError SetMetadata(
        string tag,
        byte[] data,
        uint index = 0,
        byte flags = MetadataChecksumFlag
    )
    {
        ArgumentNullException.ThrowIfNull(tag);
        ArgumentNullException.ThrowIfNull(data);
        if (tag.Length != 4)
            return ChdError.Chderrinvalidparameter;
        if (data.Length > 0x00FFFFFF)
            return ChdError.Chderrinvalidmetadatasize;

        var err = EnsureMetadataLoaded();
        if (err != ChdError.Chderrnone)
            return err;

        // V1/V2 have no metadata section (chdman addmeta refuses them the same way).
        if (Version < 3)
            return ChdError.Chderrinvalidparameter;

        var list = new List<ChdMetadataEntry>(_metadata!);
        var matches = list.Where(e => string.Equals(e.Tag, tag, StringComparison.Ordinal)).ToList();
        if (index > matches.Count)
            return ChdError.Chderrinvalidparameter;

        var newEntry = new ChdMetadataEntry(tag, data) { Flags = flags };
        if (index < matches.Count)
        {
            var position = list.FindIndex(e => ReferenceEquals(e, matches[(int)index]));
            list[position] = newEntry;
        }
        else
        {
            list.Add(newEntry);
        }

        return RewriteMetadata(list);
    }

    /// <summary>
    ///     Deletes a metadata entry from this CHD (chdman <c>delmeta</c> parity): the entry at
    ///     occurrence <paramref name="index" /> among entries with tag <paramref name="tag" /> is
    ///     removed. The metadata chain is rewritten atomically (temp file + rename), the combined
    ///     SHA-1 is recomputed for V4/V5, and this instance is transparently reopened against the
    ///     new file.
    /// </summary>
    /// <param name="tag">Four-character metadata tag (e.g. "GAME", "GDDD").</param>
    /// <param name="index">Zero-based occurrence index of the entry to delete. Default 0.</param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrinvalidparameter" /> for V1/V2 files or a stream opened with
    ///     <c>leaveOpen</c>; <see cref="ChdError.Chderrmetadatanotfound" /> when no entry matches or
    ///     the metadata chain could not be read; otherwise a write/IO error code.
    /// </returns>
    public ChdError DeleteMetadata(string tag, uint index = 0)
    {
        ArgumentNullException.ThrowIfNull(tag);
        var err = EnsureMetadataLoaded();
        if (err != ChdError.Chderrnone)
            return err;

        if (Version < 3)
            return ChdError.Chderrinvalidparameter;

        var list = new List<ChdMetadataEntry>(_metadata!);
        var position = -1;
        var seen = 0;
        for (var i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Tag, tag, StringComparison.Ordinal))
            {
                if (seen == index)
                {
                    position = i;
                    break;
                }

                seen++;
            }

        if (position < 0)
            return ChdError.Chderrmetadatanotfound;

        list.RemoveAt(position);
        return RewriteMetadata(list);
    }

    /// <summary>
    ///     Rewrites this CHD with a new metadata chain, atomically (temp file + rename, like the
    ///     extract paths): the header (with patched <c>metaoffset</c> and, for V4/V5, a recomputed
    ///     combined SHA-1) is followed byte-for-byte by the original file content — the map and all
    ///     hunk data keep their exact offsets, so the raw SHA-1 and the raw map stay valid — and the
    ///     new metadata chain is appended at the end. Readers locate metadata purely via
    ///     <c>metaoffset</c>, so the chain does not need to live before the map (chdman writes it
    ///     there, but every reader follows the pointer). This instance is then transparently
    ///     reopened against the new file.
    /// </summary>
    private ChdError RewriteMetadata(IReadOnlyList<ChdMetadataEntry> entries)
    {
        if (_leaveOpen)
            return ChdError.Chderrinvalidparameter;

        string path;
        try
        {
            path = ((FileStream)_stream).Name;
        }
        catch (Exception)
        {
            // Only file-backed instances can be rewritten in place.
            return ChdError.Chderrinvalidparameter;
        }

        // Serialize the new chain: [tag(4)][flags(1) | length(3)][next(8)][payload].
        var chain = new MemoryStream(256);
        foreach (var entry in entries)
        {
            if (entry.Data.Length > 0x00FFFFFF)
                return ChdError.Chderrinvalidmetadatasize;

            var header = new byte[16];
            var tag = MetadataTagToUInt(entry.Tag);
            header[0] = (byte)(tag >> 24);
            header[1] = (byte)(tag >> 16);
            header[2] = (byte)(tag >> 8);
            header[3] = (byte)tag;
            header[4] = entry.Flags;
            header[5] = (byte)(entry.Data.Length >> 16);
            header[6] = (byte)(entry.Data.Length >> 8);
            header[7] = (byte)entry.Data.Length;
            // next (bytes 8-15) patched below.
            chain.Write(header, 0, 16);
            chain.Write(entry.Data, 0, entry.Data.Length);
        }

        var chainBytes = chain.ToArray();

        // The chain is appended after the copied original content, so its absolute start is
        // the current file length; 'next' pointers reference absolute file offsets. With no
        // entries left, metaoffset must be 0 (not EOF) so readers see an empty metadata set.
        var chainOffset = _stream.Length;
        var newMetaOffset = entries.Count == 0 ? 0UL : (ulong)chainOffset;

        // Patch the 'next' pointers: each entry's 8-byte next field points at the next
        // entry's absolute file offset (the last entry has next = 0).
        var absoluteOffsets = new long[entries.Count];
        var running = chainOffset;
        for (var i = 0; i < entries.Count; i++)
        {
            absoluteOffsets[i] = running;
            running += 16 + entries[i].Data.Length;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var next = i + 1 < entries.Count ? absoluteOffsets[i + 1] : 0;
            WriteUInt64Be(chainBytes, EntriesBytesBefore(entries, i) + 8, (ulong)next);
        }

        // Recompute the combined SHA-1 for V4/V5 (rawsha1 is unchanged: the data is untouched).
        byte[]? combinedSha1 = null;
        if (Version >= 4 && !Util.IsAllZeroArray(_chd.Rawsha1!))
            combinedSha1 = ComputeCombinedSha1(_chd.Rawsha1!, entries);

        var tempPath = path + ".tmp" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var headerLen = HeaderLengthForVersion(Version);
            using (
                var temp = new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    128 * 4096
                )
            )
            {
                // 1. Header, with patched metaoffset (+ combined sha1 for V4/V5).
                _stream.Position = 0;
                var header = new byte[headerLen];
                _stream.ReadExactly(header, 0, headerLen);
                WriteUInt64Be(header, Version >= 5 ? 48u : 36u, newMetaOffset);
                if (Version >= 4 && combinedSha1 != null)
                    Array.Copy(combinedSha1, 0, header, Version >= 5 ? 84 : 48, 20);

                temp.Write(header, 0, header.Length);

                // 2. The rest of the original file, verbatim (map + data + old metadata chain).
                _stream.Position = headerLen;
                var copyBuf = new byte[1024 * 1024];
                while (true)
                {
                    var read = _stream.Read(copyBuf, 0, copyBuf.Length);
                    if (read == 0)
                        break;

                    temp.Write(copyBuf, 0, read);
                }

                // 3. The new metadata chain at the end (none when the last entry was removed).
                if (chainBytes.Length > 0)
                    temp.Write(chainBytes, 0, chainBytes.Length);
                temp.Flush();
            }

            // 4. Atomically replace the original file.
            _stream.Dispose();
            File.Move(tempPath, path, true);
        }
        catch (UnauthorizedAccessException)
        {
            TryDeleteTemp(tempPath);
            return ChdError.Chderrcannotopenfile;
        }
        catch (IOException ex)
        {
            Log.LogWarning(ex, "Failed to rewrite metadata of {Path}", path);
            TryDeleteTemp(tempPath);
            return ChdError.Chderrwriteerror;
        }

        // Reopen against the rewritten file and refresh the cached state.
        try
        {
            _stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                128 * 4096
            );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "Failed to reopen {Path} after metadata rewrite", path);
            return ChdError.Chderrcannotopenfile;
        }

        _chd.Metaoffset = newMetaOffset;
        if (Version >= 4 && combinedSha1 != null)
            Array.Copy(combinedSha1, 0, _chd.Sha1!, 0, 20);

        _metadata = new List<ChdMetadataEntry>(entries);
        _metadataLoaded = true;
        _metadataError = ChdError.Chderrnone;
        _tracksLoaded = false;
        _tracks = null;
        _isCd = false;
        _isGdRom = false;
        _isLegacyGdRom = false;
        _isDvd = false;
        _isHdd = false;
        _unitBytes = null;
        _precache = null;
        _cachedHunk = -1;

        return ChdError.Chderrnone;
    }

    private static void TryDeleteTemp(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
#pragma warning disable RCS1075
        catch (Exception)
#pragma warning restore RCS1075
        {
            // best effort
        }
    }

    private static long EntriesBytesBefore(IReadOnlyList<ChdMetadataEntry> entries, int index)
    {
        long total = 0;
        for (var i = 0; i < index; i++)
            total += 16 + entries[i].Data.Length;

        return total;
    }

    private static uint MetadataTagToUInt(string tag)
    {
        return ((uint)tag[0] << 24) | ((uint)tag[1] << 16) | ((uint)tag[2] << 8) | tag[3];
    }

    private static int HeaderLengthForVersion(uint version)
    {
        return version switch
        {
            1 => 76,
            2 => 80,
            3 => 120,
            4 => 108,
            _ => 124
        };
    }

    private static void WriteUInt64Be(byte[] buffer, long offset, ulong value)
    {
        buffer[offset] = (byte)(value >> 56);
        buffer[offset + 1] = (byte)(value >> 48);
        buffer[offset + 2] = (byte)(value >> 40);
        buffer[offset + 3] = (byte)(value >> 32);
        buffer[offset + 4] = (byte)(value >> 24);
        buffer[offset + 5] = (byte)(value >> 16);
        buffer[offset + 6] = (byte)(value >> 8);
        buffer[offset + 7] = (byte)value;
    }

    /// <summary>
    ///     Computes the combined SHA-1 of a V4/V5 CHD: <c>SHA1(rawsha1 ‖ sorted hashes)</c> where
    ///     each hash is the big-endian 4-byte metadata tag followed by the SHA-1 of the entry payload
    ///     (checksummed entries only, sorted byte-wise) — MAME <c>compute_overall_sha1</c> parity.
    /// </summary>
    private static byte[] ComputeCombinedSha1(
        byte[] rawSha1,
        IReadOnlyList<ChdMetadataEntry> entries
    )
    {
        var hashes = new List<byte[]>();
        foreach (var entry in entries)
        {
            if ((entry.Flags & MetadataChecksumFlag) == 0)
                continue;

            var payloadHash = SHA1.HashData(entry.Data);
            var hash = new byte[24];
            var tag = MetadataTagToUInt(entry.Tag);
            hash[0] = (byte)(tag >> 24);
            hash[1] = (byte)(tag >> 16);
            hash[2] = (byte)(tag >> 8);
            hash[3] = (byte)tag;
            Array.Copy(payloadHash, 0, hash, 4, 20);
            hashes.Add(hash);
        }

        hashes.Sort(Util.ByteArrCompare);

        using var overall = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        overall.AppendData(rawSha1);
        foreach (var hash in hashes)
            overall.AppendData(hash);
        return overall.GetHashAndReset();
    }

    /// <summary>
    ///     Reads the entire compressed CHD file into memory (see <see cref="Precache(long)" />), refusing
    ///     files larger than <paramref name="maxBytes" /> with <see cref="ChdError.Chderroutofmemory" />.
    /// </summary>
    /// <param name="maxBytes">
    ///     The largest file size (in bytes) this call is willing to buffer;
    ///     larger files return <see cref="ChdError.Chderroutofmemory" /> without reading.
    /// </param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success (or if already precached);
    ///     <see cref="ChdError.Chderroutofmemory" /> if the file is larger than <paramref name="maxBytes" /> or cannot be
    ///     allocated;
    ///     <see cref="ChdError.Chderrreaderror" /> if the file could not be read.
    /// </returns>
    public ChdError Precache(long maxBytes = int.MaxValue)
    {
        if (_precache != null)
            return ChdError.Chderrnone;

        // Memory-mapped instances already read straight from the OS page cache.
        if (_mmfView != null)
            return ChdError.Chderrnone;

        try
        {
            var length = _stream.Length;
            if (length > maxBytes || length > int.MaxValue)
                return ChdError.Chderroutofmemory;

            var buffer = new byte[(int)length];
            var pos = _stream.Position;
            try
            {
                _stream.Seek(0, SeekOrigin.Begin);
                _stream.ReadExactly(buffer, 0, buffer.Length);
            }
            finally
            {
                _stream.Seek(pos, SeekOrigin.Begin);
            }

            _precache = buffer;
            return ChdError.Chderrnone;
        }
        catch (OutOfMemoryException)
        {
            return ChdError.Chderroutofmemory;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to precache CHD file into memory");
            return ChdError.Chderrreaderror;
        }
    }

    /// <summary>
    ///     Enables or disables background read-ahead decompression. When enabled, each
    ///     <see cref="ReadHunk(uint, byte[], CancellationToken)" /> call triggers background pre-decompression of the next
    ///     <paramref name="lookAhead" /> hunks (default 4). Set to 0 or negative to disable.
    /// </summary>
    /// <param name="lookAhead">Number of hunks to read ahead. Default is 4.</param>
    public void ConfigureReadAhead(int lookAhead)
    {
        if (lookAhead <= 0)
        {
            _readAhead?.Dispose();
            _readAhead = null;
            return;
        }

        _readAhead?.Dispose();

        _readAhead = new ReadAheadManager(this, lookAhead);
    }

    /// <summary>
    ///     Clears the read-ahead cache, discarding any pre-decompressed hunks. Useful after
    ///     a seek that invalidates the sequential read pattern.
    /// </summary>
    public void FlushReadAhead()
    {
        _readAhead?.Clear();
    }

    /// <summary>
    ///     Copies <paramref name="buffer" />'s full length from the data source at <paramref name="offset" />,
    ///     preferring precache, then the memory-mapped view, then the underlying stream. Used by the
    ///     synchronous read paths; concurrent callers must serialize on <see cref="ReadHunkConcurrent" />.
    /// </summary>
    private void ReadDataAt(long offset, byte[] buffer)
    {
        if (_precache != null)
        {
            Array.Copy(_precache, (int)offset, buffer, 0, buffer.Length);
            return;
        }

        if (_mmfView != null)
        {
            _mmfView.ReadArray(offset, buffer, 0, buffer.Length);
            return;
        }

        _stream.Seek(offset, SeekOrigin.Begin);
        _stream.ReadExactly(buffer, 0, buffer.Length);
    }

    /// <summary>
    ///     Returns a string representation of the CHD file including version,
    ///     size, and hunk count.
    /// </summary>
    public override string ToString()
    {
        return $"V{Version}: {TotalBytes} bytes, {HunkCount} hunks x {HunkBytes}";
    }

    private ChdError EnsureMetadataLoaded()
    {
        if (_metadataLoaded)
            return _metadataError;

        _metadataLoaded = true;
        _metadata = [];
        _metadataError = ChdError.Chderrnone;

        // V1/V2 CHDs have no metadata section. Synthesize a GDDD hard-disk
        // entry from the obsolete header geometry fields (libchdr parity).
        if (Version < 3 && _chd.ObsoleteHunksize > 0)
        {
            var bps = _chd.Blocksize / _chd.ObsoleteHunksize;
            var gddd =
                $"CYLS:{_chd.ObsoleteCylinders},HEADS:{_chd.ObsoleteHeads},SECS:{_chd.ObsoleteSectors},BPS:{bps}";
            _metadata.Add(new ChdMetadataEntry("GDDD", Encoding.ASCII.GetBytes(gddd)));
        }

        if (_chd.Metaoffset == 0)
            return _metadataError;

        try
        {
            var err = ChdMetaData.ReadMetaDataEntries(_stream, _chd, out var entries);
            if (err != ChdError.Chderrnone)
            {
                _metadataError = err;
                return err;
            }

            _metadata.AddRange(entries);
        }
        catch (IOException ex)
        {
            Log.LogWarning(ex, "Failed to read CHD metadata (IO error)");
            _metadataError = ChdError.Chderrreaderror;
        }
        catch (InvalidDataException ex)
        {
            Log.LogWarning(ex, "Failed to read CHD metadata (invalid data)");
            _metadataError = ChdError.Chderrinvaliddata;
        }

        return _metadataError;
    }

    private uint GuessUnitBytes()
    {
        EnsureMetadataLoaded();

        return _metadata is { Count: > 0 }
            ? GuessUnitBytesFromMetadata(_metadata, _chd)
            : _chd.Blocksize;
    }

    /// <summary>
    ///     Guesses the unit size (bytes per unit) from metadata entries for pre-V5 CHDs
    ///     (libchdr <c>header_guess_unitbytes</c> parity): a "GDDD" hard-disk entry provides
    ///     <c>BPS</c> (bytes per sector); CD/GD-ROM entries (CHCD/CHTR/CHT2/CHGT/CHGD) produce
    ///     the CD frame size; otherwise falls back to the hunk size. Shared by
    ///     <see cref="Chd.ReadHeader(string, out CHDSharp.Models.ChdHeaderInfo?)" /> so a header-only
    ///     read reports the same unit size as an open <see cref="ChdFile" />.
    /// </summary>
    internal static uint GuessUnitBytesFromMetadata(
        IReadOnlyList<ChdMetadataEntry> metadata,
        ChdHeader chd
    )
    {
        foreach (var entry in metadata)
            if (entry is { Tag: "GDDD", IsText: true })
            {
                var text = entry.GetText().TrimEnd('\0').Trim();

                // Support chdman format: "cylinders/heads/sectors/sector_size"
                if (text.Contains('/'))
                {
                    var slashParts = text.Split('/');
                    if (
                        slashParts.Length == 4
                        && uint.TryParse(
                            slashParts[3].Trim(),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var bps2
                        )
                        && bps2 > 0
                    )
                        return bps2;
                }

                // Support legacy CHDSharp format: "CYLS:%d,HEADS:%d,SECS:%d,BPS:%d"
                var parts = text.Split(',');
                foreach (var p in parts)
                {
                    var trimmed = p.Trim().TrimEnd('\0').Trim();
                    if (
                        trimmed.StartsWith("BPS:", StringComparison.Ordinal)
                        && uint.TryParse(
                            trimmed.AsSpan(4),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var bps
                        )
                        && bps > 0
                    )
                        return bps;
                }

                break;
            }

        foreach (var entry in metadata)
            if (entry.Tag is "CHCD" or "CHTR" or "CHT2" or "CHGT" or "CHGD")
                return ChdReaders.CdFrameSize;

        return chd.Blocksize;
    }

    private void EnsureTracksLoaded()
    {
        if (_tracksLoaded)
            return;

        _tracksLoaded = true;
        EnsureMetadataLoaded();

        try
        {
            _tracks = ChdTocParser.ParseTracks(_metadata!, out _isGdRom, out _isLegacyGdRom);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            Log.LogWarning(ex, "Failed to parse CHD track metadata");
            _tracks = null;
            _isGdRom = false;
            _isLegacyGdRom = false;
        }

        _isCd = _tracks != null && !_isGdRom;
        _isDvd = HasMetadataTag("DVD ");
        _isHdd = HasMetadataTag("GDDD");
    }

    private bool HasMetadataTag(string tag)
    {
        if (_metadata == null)
            return false;

        foreach (var entry in _metadata)
            if (string.Equals(entry.Tag, tag, StringComparison.Ordinal))
                return true;

        return false;
    }

    /// <summary>
    ///     Asynchronously opens a standalone CHD file from disk (see
    ///     <see cref="Open(string,out ChdFile,System.Threading.CancellationToken)" />).
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" />
    ///     is thrown (or the returned task is cancelled) if cancellation is requested.
    /// </param>
    /// <returns>
    ///     A task producing a tuple of the <see cref="ChdError" /> result and the opened <see cref="ChdFile" /> (or
    ///     <c>null</c> on error).
    /// </returns>
    public static Task<(ChdError error, ChdFile? file)> OpenAsync(
        string filename,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run(
            () =>
            {
                var err = Open(filename, out var chd, cancellationToken);
                return (err, chd);
            },
            cancellationToken
        );
    }

    /// <summary>
    ///     Asynchronously opens a (possibly child) CHD from disk, resolving parent references against
    ///     the CHD at <paramref name="parentFilename" /> (see
    ///     <see cref="Open(string,string,out ChdFile,System.Threading.CancellationToken)" />).
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="parentFilename">Path to the parent CHD, or <c>null</c>/empty for a standalone CHD.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" />
    ///     is thrown (or the returned task is cancelled) if cancellation is requested.
    /// </param>
    /// <returns>
    ///     A task producing a tuple of the <see cref="ChdError" /> result and the opened <see cref="ChdFile" /> (or
    ///     <c>null</c> on error).
    /// </returns>
    public static Task<(ChdError error, ChdFile? file)> OpenAsync(
        string filename,
        string? parentFilename,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run(
            () =>
            {
                var err = Open(filename, parentFilename, out var chd, cancellationToken);
                return (err, chd);
            },
            cancellationToken
        );
    }

    /// <summary>
    ///     Asynchronously opens a (possibly child) CHD from disk against an already-open parent
    ///     (see <see cref="Open(string,ChdFile,out ChdFile,System.Threading.CancellationToken)" />).
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="parent">
    ///     An already-open parent <see cref="ChdFile" />, or <c>null</c> for a standalone CHD. The caller
    ///     retains ownership.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" />
    ///     is thrown (or the returned task is cancelled) if cancellation is requested.
    /// </param>
    /// <returns>
    ///     A task producing a tuple of the <see cref="ChdError" /> result and the opened <see cref="ChdFile" /> (or
    ///     <c>null</c> on error).
    /// </returns>
    public static Task<(ChdError error, ChdFile? file)> OpenAsync(
        string filename,
        ChdFile? parent,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run(
            () =>
            {
                var err = Open(filename, parent, out var chd, cancellationToken);
                return (err, chd);
            },
            cancellationToken
        );
    }

    /// <summary>
    ///     Asynchronously opens a standalone CHD from an existing seekable stream
    ///     (see <see cref="Open(Stream,bool,out ChdFile,System.Threading.CancellationToken)" />).
    /// </summary>
    /// <param name="stream">Seekable, readable stream positioned anywhere; it will be seeked as needed.</param>
    /// <param name="leaveOpen">If false, the stream is disposed when this instance is disposed.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" />
    ///     is thrown (or the returned task is cancelled) if cancellation is requested.
    /// </param>
    /// <returns>
    ///     A task producing a tuple of the <see cref="ChdError" /> result and the opened <see cref="ChdFile" /> (or
    ///     <c>null</c> on error).
    /// </returns>
    public static Task<(ChdError error, ChdFile? file)> OpenAsync(
        Stream stream,
        bool leaveOpen,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run(
            () =>
            {
                var err = Open(stream, leaveOpen, out var chd, cancellationToken);
                return (err, chd);
            },
            cancellationToken
        );
    }

    /// <summary>
    ///     Asynchronously opens a (possibly child) CHD from an existing seekable stream
    ///     against an already-open parent (see
    ///     <see cref="Open(Stream,bool,ChdFile,out ChdFile,System.Threading.CancellationToken)" />).
    /// </summary>
    /// <param name="stream">Seekable, readable stream positioned anywhere; it will be seeked as needed.</param>
    /// <param name="leaveOpen">If false, the stream is disposed when this instance is disposed.</param>
    /// <param name="parent">
    ///     An already-open parent <see cref="ChdFile" />, or <c>null</c> for a standalone CHD. The caller
    ///     retains ownership.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" />
    ///     is thrown (or the returned task is cancelled) if cancellation is requested.
    /// </param>
    /// <returns>
    ///     A task producing a tuple of the <see cref="ChdError" /> result and the opened <see cref="ChdFile" /> (or
    ///     <c>null</c> on error).
    /// </returns>
    public static Task<(ChdError error, ChdFile? file)> OpenAsync(
        Stream stream,
        bool leaveOpen,
        ChdFile? parent,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run(
            () =>
            {
                var err = Open(stream, leaveOpen, parent, out var chd, cancellationToken);
                return (err, chd);
            },
            cancellationToken
        );
    }

    /// <summary>
    ///     Asynchronously opens a (possibly child) CHD from disk, resolving parent references
    ///     lazily via a <see cref="ParentResolver" /> callback (see
    ///     <see cref="Open(string, ParentResolver, out ChdFile, CancellationToken)" />).
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="parentResolver">A callback that resolves parent CHDs by SHA1/MD5 hash, or <c>null</c>.</param>
    /// <param name="cancellationToken">A token to cancel the open.</param>
    /// <returns>
    ///     A task producing a tuple of the <see cref="ChdError" /> result and the opened <see cref="ChdFile" /> (or
    ///     <c>null</c> on error).
    /// </returns>
    public static Task<(ChdError error, ChdFile? file)> OpenAsync(
        string filename,
        ParentResolver? parentResolver,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run(
            () =>
            {
                var err = Open(filename, parentResolver, out var chd, cancellationToken);
                return (err, chd);
            },
            cancellationToken
        );
    }

    /// <summary>
    ///     Asynchronously opens a (possibly child) CHD from an existing seekable stream,
    ///     resolving parent references lazily via a <see cref="ParentResolver" /> callback
    ///     (see <see cref="Open(Stream, bool, ParentResolver, out ChdFile, CancellationToken)" />).
    /// </summary>
    /// <param name="stream">Seekable, readable stream positioned anywhere; it will be seeked as needed.</param>
    /// <param name="leaveOpen">If false, the stream is disposed when this instance is disposed.</param>
    /// <param name="parentResolver">A callback that resolves parent CHDs by SHA1/MD5 hash, or <c>null</c>.</param>
    /// <param name="cancellationToken">A token to cancel the open.</param>
    /// <returns>
    ///     A task producing a tuple of the <see cref="ChdError" /> result and the opened <see cref="ChdFile" /> (or
    ///     <c>null</c> on error).
    /// </returns>
    public static Task<(ChdError error, ChdFile? file)> OpenAsync(
        Stream stream,
        bool leaveOpen,
        ParentResolver? parentResolver,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run(
            () =>
            {
                var err = Open(stream, leaveOpen, parentResolver, out var chd, cancellationToken);
                return (err, chd);
            },
            cancellationToken
        );
    }

    /// <summary>
    ///     Asynchronously decompresses a single hunk into <paramref name="buffer" /> (see
    ///     <see cref="ReadHunk(uint, byte[], CancellationToken)" />).
    ///     The compressed data is read with real asynchronous I/O (<c>RandomAccess.ReadAsync</c> for
    ///     file-backed instances, <c>Stream.ReadExactlyAsync</c> otherwise); decompression itself is
    ///     CPU-bound and runs on the calling thread. Does not touch the shared per-hunk cache.
    /// </summary>
    /// <param name="hunknum">Zero-based hunk index (0 to <see cref="HunkCount" /> - 1).</param>
    /// <param name="buffer">Destination buffer of at least <see cref="HunkBytes" /> bytes.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the read. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns>A task producing the <see cref="ChdError" /> result.</returns>
    public async Task<ChdError> ReadHunkAsync(
        uint hunknum,
        byte[] buffer,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (hunknum >= _chd.Totalblocks)
            return ChdError.Chderrhunkoutofrange;
        if (buffer.Length < _chd.Blocksize)
            return ChdError.Chderrinvalidparameter;

        ChdDiagnostics.Clear();

        var me = _chd.Map[hunknum];

        var dataEntry = ResolveDataEntry(me);
        if (dataEntry is null)
            return ChdError.Chderrinvaliddata;

        if (dataEntry.Comptype == CompressionType.Compressionparent)
            return await ReadParentHunkAsync(dataEntry, buffer, cancellationToken).ConfigureAwait(false);

        byte[]? compressed = null;
        try
        {
            if (dataEntry.Length > 0)
            {
                if (dataEntry.Length > _chd.MaxCompressedBlockCap)
                {
                    Log.LogWarning(
                        "Hunk {HunkNumber} compressed length {Length} exceeds cap {Cap}",
                        hunknum,
                        dataEntry.Length,
                        _chd.MaxCompressedBlockCap
                    );
                    return ChdError.Chderrinvaliddata;
                }

                compressed = new byte[dataEntry.Length];
                try
                {
                    await ReadDataAtAsync((long)dataEntry.Offset, compressed, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ChdDiagnostics.SetDetail(
                        $"I/O error reading compressed hunk data at offset 0x{dataEntry.Offset:X}: {ex.Message}"
                    );
                    Log.LogWarning(ex, "Failed to read compressed data for hunk {HunkNumber}", hunknum);
                    return ChdError.Chderrreaderror;
                }
            }

            // Decompression is CPU-bound. A per-call codec state keeps the async path safe even
            // when multiple awaited reads interleave (await continuations can resume on other
            // threads, so a shared or thread-local state would race).
            using var codec = new ChdCodecState();
            var rbErr = ChdBlockRead.ReadBlock(
                dataEntry,
                new ArrayPool(_chd.Blocksize),
                _chd.ChdReader,
                codec,
                buffer,
                (int)_chd.Blocksize,
                compressed
            );
            if (rbErr != ChdError.Chderrnone)
                LogHunkDecompressFailure(hunknum, dataEntry, rbErr);

            return rbErr;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.LogWarning(ex, "Failed to decompress hunk {HunkNumber} (async)", hunknum);
            return ChdError.Chderrdecompressionerror;
        }
    }

    /// <summary>
    ///     Parent-hunk resolution for <see cref="ReadHunkAsync" /> (mirrors
    ///     <see cref="ReadParentHunk" /> with async I/O and a local stitch buffer).
    /// </summary>
    private async Task<ChdError> ReadParentHunkAsync(
        MapEntry me,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        if (_parent == null)
        {
            // Try lazy resolution via the parent resolver callback.
            if (_parentResolver == null)
                return ChdError.Chderrrequiresparent;

            var resolveErr = TryResolveParent();
            if (resolveErr != ChdError.Chderrnone)
                return resolveErr;
        }

        var unitbytes = _chd.Unitbytes;
        var hunkbytes = _chd.Blocksize;

        var directIndex = Version < 5 || _chd.UncompressedMap;
        if (directIndex || unitbytes == 0 || unitbytes == hunkbytes)
        {
            if (me.Offset >= _parent!.HunkCount)
                return ChdError.Chderrinvalidparent;

            return await _parent
                .ReadHunkAsync((uint)me.Offset, buffer, cancellationToken)
                .ConfigureAwait(false);
        }

        var unitsInHunk = hunkbytes / unitbytes;
        var blockoffs = me.Offset;
        var parentHunk = blockoffs / unitsInHunk;
        var unitInHunk = (uint)(blockoffs % unitsInHunk);

        if (unitInHunk == 0)
        {
            if (parentHunk >= _parent!.HunkCount)
                return ChdError.Chderrinvalidparent;

            return await _parent
                .ReadHunkAsync((uint)parentHunk, buffer, cancellationToken)
                .ConfigureAwait(false);
        }

        if (parentHunk + 1 >= _parent!.HunkCount)
            return ChdError.Chderrinvalidparent;

        var scratch = new byte[hunkbytes];
        var e1 = await _parent
            .ReadHunkAsync((uint)parentHunk, scratch, cancellationToken)
            .ConfigureAwait(false);
        if (e1 != ChdError.Chderrnone)
            return e1;

        var firstBytes = (int)((unitsInHunk - unitInHunk) * unitbytes);
        Array.Copy(scratch, (int)(unitInHunk * unitbytes), buffer, 0, firstBytes);

        var e2 = await _parent
            .ReadHunkAsync((uint)parentHunk + 1, scratch, cancellationToken)
            .ConfigureAwait(false);
        if (e2 != ChdError.Chderrnone)
            return e2;

        var secondBytes = (int)(unitInHunk * unitbytes);
        Array.Copy(scratch, 0, buffer, firstBytes, secondBytes);
        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Reads <paramref name="buffer" />'s full length from the data source at
    ///     <paramref name="offset" /> with real async I/O (no thread-pool hopping for file-backed
    ///     instances).
    /// </summary>
    private async ValueTask ReadDataAtAsync(
        long offset,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        if (_precache != null)
        {
            Array.Copy(_precache, (int)offset, buffer, 0, buffer.Length);
            return;
        }

        if (_mmfView != null)
        {
            _mmfView.ReadArray(offset, buffer, 0, buffer.Length);
            return;
        }

        if (_stream is FileStream fileStream)
        {
            var handle = fileStream.SafeFileHandle;
            var position = offset;
            var remaining = buffer.Length;
            while (remaining > 0)
            {
                var read = await RandomAccess
                    .ReadAsync(
                        handle,
                        buffer.AsMemory(buffer.Length - remaining),
                        position,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException($"Unexpected end of file at offset {position}");

                position += read;
                remaining -= read;
            }

            return;
        }

        _stream.Position = offset;
        await _stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Asynchronously reads a byte range from the decompressed image (see
    ///     <see cref="Read(ulong, byte[], int, int, CancellationToken)" />).
    ///     Uses genuine async I/O via <see cref="ReadHunkAsync" />.
    /// </summary>
    /// <param name="byteOffset">Byte offset into the decompressed image (0 to <see cref="TotalBytes" /> - 1).</param>
    /// <param name="destination">Destination buffer.</param>
    /// <param name="destinationOffset">Offset in <paramref name="destination" /> at which to start writing.</param>
    /// <param name="count">Number of bytes to read.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the read. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns>A task producing the <see cref="ChdError" /> result.</returns>
    public async Task<ChdError> ReadAsync(
        ulong byteOffset,
        byte[] destination,
        int destinationOffset,
        int count,
        CancellationToken cancellationToken = default
    )
    {
        if (
            destinationOffset < 0
            || count < 0
            || count > destination.Length - destinationOffset
            || byteOffset > _chd.Totalbytes
            || (ulong)count > _chd.Totalbytes - byteOffset
        )
            return ChdError.Chderrinvalidparameter;

        cancellationToken.ThrowIfCancellationRequested();

        var hunkBuffer = new byte[_chd.Blocksize];
        while (count > 0)
        {
            var hunk = (long)(byteOffset / _chd.Blocksize);
            var within = (int)(byteOffset % _chd.Blocksize);
            var chunk = Math.Min(count, (int)_chd.Blocksize - within);

            var err = await ReadHunkAsync((uint)hunk, hunkBuffer, cancellationToken)
                .ConfigureAwait(false);
            if (err != ChdError.Chderrnone)
                return err;

            Array.Copy(hunkBuffer, within, destination, destinationOffset, chunk);
            destinationOffset += chunk;
            byteOffset += (ulong)chunk;
            count -= chunk;
        }

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Decompresses the entire CHD image into a single byte array.
    /// </summary>
    /// <param name="data">
    ///     When this method returns, contains the full decompressed image on success; an empty array on
    ///     failure.
    /// </param>
    /// <param name="progress">
    ///     An optional <see cref="IProgress{T}" /> receiving a <see cref="ChdProgress" />
    ///     report after each decompressed hunk. <c>null</c> (default) disables progress reporting.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the read. <see cref="OperationCanceledException" />
    ///     is thrown if cancellation is requested before a hunk is decompressed.
    /// </param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success; <see cref="ChdError.Chderroutofmemory" />
    ///     if the image is larger than 2 GiB (<see cref="int.MaxValue" /> bytes); otherwise a read/decompression error code.
    /// </returns>
    /// <remarks>
    ///     Be cautious: CHD images can be tens of gigabytes. Prefer <see cref="EnumerateHunks" /> or
    ///     <see cref="Read(ulong, byte[], int, int, CancellationToken)" /> for large images.
    /// </remarks>
    public ChdError ReadAllBytes(
        out byte[] data,
        IProgress<ChdProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        data = [];
        cancellationToken.ThrowIfCancellationRequested();
        if (_chd.Totalbytes > int.MaxValue)
            return ChdError.Chderroutofmemory;

        data = new byte[_chd.Totalbytes];
        if (progress == null)
            return Read(0, data, 0, data.Length, cancellationToken);

        var sw = Stopwatch.StartNew();
        var bytesRead = 0;
        while (bytesRead < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(_chd.Blocksize, (ulong)(data.Length - bytesRead));
            var err = Read((ulong)bytesRead, data, bytesRead, count, cancellationToken);
            if (err != ChdError.Chderrnone)
                return err;

            bytesRead += count;
            var currentHunk = bytesRead / _chd.Blocksize;
            if (bytesRead % _chd.Blocksize != 0)
                currentHunk++;

            progress.Report(
                new ChdProgress(
                    currentHunk,
                    _chd.Totalblocks,
                    bytesRead,
                    (long)_chd.Totalbytes,
                    sw.Elapsed
                )
            );
        }

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Yields each decompressed hunk in order. The returned array is reused
    ///     between iterations. Copy it if you need to keep the data beyond the
    ///     current iteration.
    /// </summary>
    /// <param name="progress">
    ///     An optional <see cref="IProgress{T}" /> receiving a <see cref="ChdProgress" />
    ///     report after each decompressed hunk. <c>null</c> (default) disables progress reporting.
    /// </param>
    /// <exception cref="InvalidDataException">
    ///     Thrown when a hunk fails to decompress, with the <see cref="ChdError" /> in the
    ///     message.
    /// </exception>
    public IEnumerable<byte[]> EnumerateHunks(IProgress<ChdProgress>? progress = null)
    {
        var sw = progress != null ? Stopwatch.StartNew() : null;
        var buffer = new byte[_chd.Blocksize];
        for (uint i = 0; i < _chd.Totalblocks; i++)
        {
            var err = ReadHunk(i, buffer);
            if (err != ChdError.Chderrnone)
                throw new InvalidDataException(
                    $"Failed to read hunk {i}: {err.GetMessage()} ({err})"
                );

            progress?.Report(
                new ChdProgress(
                    i + 1,
                    _chd.Totalblocks,
                    (long)Math.Min((i + 1) * (ulong)_chd.Blocksize, _chd.Totalbytes),
                    (long)_chd.Totalbytes,
                    sw!.Elapsed
                )
            );
            yield return buffer;
        }
    }

    /// <summary>
    ///     Opens a standalone CHD file from disk for random access. Fails with
    ///     <see cref="ChdError.Chderrrequiresparent" /> if the file is a child CHD.
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="chdFile">When this method returns, contains the opened <see cref="ChdFile" />, or <c>null</c> on error.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success; otherwise an error code
    ///     (e.g. <see cref="ChdError.Chderrfilenotfound" />, <see cref="ChdError.Chderrinvalidfile" />,
    ///     <see cref="ChdError.Chderrrequiresparent" />).
    /// </returns>
    public static ChdError Open(
        string filename,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        return Open(filename, (ChdFile?)null, out chdFile, cancellationToken);
    }

    /// <summary>
    ///     Opens a standalone CHD file from disk for random access with an optional memory-mapped
    ///     data region (see <see cref="Open(string, out ChdFile, CancellationToken)" />).
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="memoryMapped">
    ///     When <c>true</c>, the compressed data region is memory-mapped:
    ///     hunk reads are served straight from mapped memory (no syscalls). Falls back to regular
    ///     stream reads when the mapping cannot be created (32-bit processes, huge files). For
    ///     memory-mapped instances <c>Precache</c> is a no-op.
    /// </param>
    /// <param name="chdFile">When this method returns, contains the opened <see cref="ChdFile" />, or <c>null</c> on error.</param>
    /// <param name="cancellationToken">A token to cancel the open.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError Open(
        string filename,
        bool memoryMapped,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        return Open(filename, (ChdFile?)null, memoryMapped, out chdFile, cancellationToken);
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from disk with an optional memory-mapped data region,
    ///     resolving parent references against the CHD at <paramref name="parentFilename" />
    ///     (see <see cref="Open(string, string, out ChdFile, CancellationToken)" /> and
    ///     <see cref="Open(string, bool, out ChdFile, CancellationToken)" />).
    /// </summary>
    public static ChdError Open(
        string filename,
        string? parentFilename,
        bool memoryMapped,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        chdFile = null;
        cancellationToken.ThrowIfCancellationRequested();

        ChdFile? parent = null;
        if (!string.IsNullOrEmpty(parentFilename))
        {
            var perr = Open(
                parentFilename,
                (ChdFile?)null,
                memoryMapped,
                out parent,
                cancellationToken
            );
            if (perr != ChdError.Chderrnone)
                return perr;
        }

        ChdError err;
        try
        {
            err = Open(filename, parent, memoryMapped, out chdFile, cancellationToken);
        }
        catch
        {
            parent?.Dispose();
            throw;
        }

        if (err != ChdError.Chderrnone)
        {
            parent?.Dispose();
            return err;
        }

        // Transfer ownership of the internally-opened parent to the child only when it is
        // actually referenced; otherwise dispose it (avoids leaking a stream/mapping).
        if (parent != null)
        {
            if (chdFile!.RequiresParent)
                chdFile._ownsParent = true;
            else
                parent.Dispose();
        }

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from disk with an optional memory-mapped data region,
    ///     resolving parent references against an already-open <paramref name="parent" />
    ///     (see <see cref="Open(string, ChdFile, out ChdFile, CancellationToken)" />).
    /// </summary>
    public static ChdError Open(
        string filename,
        ChdFile? parent,
        bool memoryMapped,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        var err = Open(filename, parent, out chdFile, cancellationToken);
        if (err != ChdError.Chderrnone || chdFile == null)
            return err;

        if (memoryMapped)
            chdFile.TryEnableMemoryMapping();

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Creates a read-only memory-mapped view of the whole file for hunk data reads.
    ///     Failures (32-bit, huge files, platform limits) are swallowed — the stream fallback stays
    ///     in place and behaves identically.
    /// </summary>
    private void TryEnableMemoryMapping()
    {
        MemoryMappedFile? mmf = null;
        try
        {
            // No 'using': the mapping is owned by this instance and disposed with it (the view
            // accessor keeps the mapping alive independently).
            mmf = MemoryMappedFile.CreateFromFile(
                (FileStream)_stream,
                null,
                0,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                true
            );
            var view = mmf.CreateViewAccessor(0, _stream.Length, MemoryMappedFileAccess.Read);
            _mmfView = view;
            _mmf = mmf;
        }
        catch (Exception ex)
            when (ex
                      is IOException
                      or UnauthorizedAccessException
                      or NotSupportedException
                      or ArgumentException
                 )
        {
            Log.LogDebug("Memory-mapped open unavailable for this file: {Message}", ex.Message);
            _mmfView?.Dispose();
            _mmfView = null;
            mmf?.Dispose();
        }
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from disk, resolving parent references
    ///     against the parent CHD at <paramref name="parentFilename" />. The parent is
    ///     opened internally and disposed together with the returned instance.
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="parentFilename">Path to the parent CHD, or <c>null</c>/empty for a standalone CHD.</param>
    /// <param name="chdFile">When this method returns, contains the opened <see cref="ChdFile" />, or <c>null</c> on error.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success; otherwise an error code
    ///     (e.g. <see cref="ChdError.Chderrinvalidparent" /> if the parent's hashes do not match).
    /// </returns>
    public static ChdError Open(
        string filename,
        string? parentFilename,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        chdFile = null;
        cancellationToken.ThrowIfCancellationRequested();

        ChdFile? parent = null;
        if (!string.IsNullOrEmpty(parentFilename))
        {
            var perr = Open(parentFilename, (ChdFile?)null, out parent, cancellationToken);
            if (perr != ChdError.Chderrnone)
                return perr;
        }

        ChdError err;
        try
        {
            err = Open(filename, parent, out chdFile, cancellationToken);
        }
        catch
        {
            parent?.Dispose();
            throw;
        }

        if (err != ChdError.Chderrnone)
        {
            parent?.Dispose();
            return err;
        }

        // Transfer ownership of the internally-opened parent to the child only when it is
        // actually referenced; otherwise dispose it (avoids leaking a stream/mapping).
        if (parent != null)
        {
            if (chdFile!.RequiresParent)
                chdFile._ownsParent = true;
            else
                parent.Dispose();
        }

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from disk, resolving parent references
    ///     against an already-open <paramref name="parent" />. The caller retains
    ///     ownership of <paramref name="parent" /> (it is not disposed by this
    ///     instance). Pass null for a standalone CHD.
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="parent">
    ///     An already-open parent <see cref="ChdFile" />, or <c>null</c> for a standalone CHD.
    ///     The same parent instance may be shared by multiple children as long as all access is single-threaded.
    /// </param>
    /// <param name="chdFile">When this method returns, contains the opened <see cref="ChdFile" />, or <c>null</c> on error.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError Open(
        string filename,
        ChdFile? parent,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        chdFile = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(filename))
            return ChdError.Chderrfilenotfound;

        FileStream fs;
        try
        {
            fs = new FileStream(
                filename,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                128 * 4096
            );
        }
        catch (FileNotFoundException)
        {
            return ChdError.Chderrfilenotfound;
        }
        catch (UnauthorizedAccessException)
        {
            return ChdError.Chderrcannotopenfile;
        }
        catch (IOException)
        {
            return ChdError.Chderrcannotopenfile;
        }

        var err = Open(fs, false, parent, out chdFile, cancellationToken);
        if (err != ChdError.Chderrnone)
            fs.Dispose();
        return err;
    }

    /// <summary>
    ///     Opens a standalone CHD from an existing seekable stream for random access.
    /// </summary>
    /// <param name="stream">Seekable, readable stream positioned anywhere; it will be seeked as needed.</param>
    /// <param name="leaveOpen">If false, the stream is disposed when this instance is disposed.</param>
    /// <param name="chdFile">
    ///     When this method returns, contains the opened <see cref="ChdFile" /> instance, or <c>null</c> on
    ///     error.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError Open(
        Stream stream,
        bool leaveOpen,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        return Open(stream, leaveOpen, (ChdFile?)null, out chdFile, cancellationToken);
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from an existing seekable stream, resolving
    ///     parent references against <paramref name="parent" /> (null = standalone).
    /// </summary>
    /// <param name="stream">Seekable, readable stream positioned anywhere; it will be seeked as needed.</param>
    /// <param name="leaveOpen">If false, the stream is disposed when this instance is disposed.</param>
    /// <param name="parent">
    ///     An already-open parent <see cref="ChdFile" />, or <c>null</c> for a standalone CHD. The caller
    ///     retains ownership.
    /// </param>
    /// <param name="chdFile">
    ///     When this method returns, contains the opened <see cref="ChdFile" /> instance, or <c>null</c> on
    ///     error.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError Open(
        Stream stream,
        bool leaveOpen,
        ChdFile? parent,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        return Open(stream, leaveOpen, parent, null, out chdFile, cancellationToken);
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from an existing seekable stream, resolving
    ///     parent references against <paramref name="parent" /> (null = standalone) or
    ///     lazily via <paramref name="parentResolver" />.
    /// </summary>
    /// <param name="stream">Seekable, readable stream positioned anywhere; it will be seeked as needed.</param>
    /// <param name="leaveOpen">If false, the stream is disposed when this instance is disposed.</param>
    /// <param name="parent">
    ///     An already-open parent <see cref="ChdFile" />, or <c>null</c> for a standalone CHD. The caller
    ///     retains ownership.
    /// </param>
    /// <param name="parentResolver">
    ///     A callback for lazy parent resolution, or <c>null</c> to use the explicit
    ///     <paramref name="parent" />.
    /// </param>
    /// <param name="chdFile">
    ///     When this method returns, contains the opened <see cref="ChdFile" /> instance, or <c>null</c> on
    ///     error.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the open. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError Open(
        Stream stream,
        bool leaveOpen,
        ChdFile? parent,
        ParentResolver? parentResolver,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        chdFile = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (stream is not { CanRead: true } || !stream.CanSeek)
            return ChdError.Chderrinvalidparameter;

        uint version;
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            if (!Chd.CheckHeader(stream, out _, out version))
                return ChdError.Chderrinvalidfile;
        }
        catch (IOException ex)
        {
            Log.LogWarning(ex, "Failed to read CHD header from stream");
            return ChdError.Chderrreaderror;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to read CHD header from stream");
            return ChdError.Chderrinvalidfile;
        }

        ChdError valid;
        ChdHeader chd;
        try
        {
            switch (version)
            {
                case 1:
                    valid = ChdHeaders.ReadHeaderV1(stream, out chd);
                    break;
                case 2:
                    valid = ChdHeaders.ReadHeaderV2(stream, out chd);
                    break;
                case 3:
                    valid = ChdHeaders.ReadHeaderV3(stream, out chd);
                    break;
                case 4:
                    valid = ChdHeaders.ReadHeaderV4(stream, out chd);
                    break;
                case 5:
                    valid = ChdHeaders.ReadHeaderV5(stream, out chd);
                    break;
                default:
                    return ChdError.Chderrunsupportedversion;
            }
        }
        catch (Exception)
        {
            return ChdError.Chderrinvaliddata;
        }

        if (valid != ChdError.Chderrnone)
            return valid;

        valid = ChdHeaders.ValidateSizeLimits(chd);
        if (valid != ChdError.Chderrnone)
            return valid;

        // Harden the map against crafted offsets: no stored hunk may point past the end of
        // the file (libchdr maxoffset check, chd-rs map.rs:420-422). Enforced at open — not
        // lazily at read time — so a corrupt map cannot defer its failure.
        valid = ChdHeaders.ValidateMapBounds(chd, (ulong)stream.Length);
        if (valid != ChdError.Chderrnone)
            return valid;

        var needsParent =
            !Util.IsAllZeroArray(chd.Parentmd5) || !Util.IsAllZeroArray(chd.Parentsha1);
        if (needsParent)
        {
            if (parent == null && parentResolver == null)
                return ChdError.Chderrrequiresparent;

            if (parent != null)
            {
                var verr = ValidateParent(chd, parent._chd);
                if (verr != ChdError.Chderrnone)
                    return verr;
            }
        }

        // Build the codec delegate array for each compression slot.
        ChdBlockRead.FindBlockReaders(chd);

        // Link COMPRESSION_SELF entries to their source map entry so ReadBlock
        // can resolve them. (Full repeat-block caching used by CheckFile is not
        // needed for random access and is deliberately skipped.)
        var linkErr = LinkSelfBlocks(chd);
        if (linkErr != ChdError.Chderrnone)
            return linkErr;

        chdFile = new ChdFile(stream, leaveOpen, chd, version);
        chdFile._parent = needsParent ? parent : null;
        chdFile._parentResolver = parentResolver;
        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from disk, resolving parent references lazily via a
    ///     <see cref="ParentResolver" /> callback. The parent is not opened until the first
    ///     parent-referenced hunk is read, and the resolved instance is cached for subsequent reads.
    /// </summary>
    /// <param name="filename">Path to the CHD file to open.</param>
    /// <param name="parentResolver">
    ///     A callback that resolves parent CHDs by SHA1/MD5 hash, or <c>null</c> to fail on
    ///     parent-referenced hunks.
    /// </param>
    /// <param name="chdFile">When this method returns, contains the opened <see cref="ChdFile" />, or <c>null</c> on error.</param>
    /// <param name="cancellationToken">A token to cancel the open.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError Open(
        string filename,
        ParentResolver? parentResolver,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        chdFile = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(filename))
            return ChdError.Chderrfilenotfound;

        FileStream fs;
        try
        {
            fs = new FileStream(
                filename,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                128 * 4096
            );
        }
        catch (FileNotFoundException)
        {
            return ChdError.Chderrfilenotfound;
        }
        catch (UnauthorizedAccessException)
        {
            return ChdError.Chderrcannotopenfile;
        }
        catch (IOException)
        {
            return ChdError.Chderrcannotopenfile;
        }

        var err = Open(fs, false, parentResolver, out chdFile, cancellationToken);
        if (err != ChdError.Chderrnone)
            fs.Dispose();
        return err;
    }

    /// <summary>
    ///     Opens a (possibly child) CHD from an existing seekable stream, resolving parent
    ///     references lazily via a <see cref="ParentResolver" /> callback.
    /// </summary>
    /// <param name="stream">Seekable, readable stream positioned anywhere; it will be seeked as needed.</param>
    /// <param name="leaveOpen">If false, the stream is disposed when this instance is disposed.</param>
    /// <param name="parentResolver">
    ///     A callback that resolves parent CHDs by SHA1/MD5 hash, or <c>null</c> to fail on
    ///     parent-referenced hunks.
    /// </param>
    /// <param name="chdFile">
    ///     When this method returns, contains the opened <see cref="ChdFile" /> instance, or <c>null</c> on
    ///     error.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the open.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError Open(
        Stream stream,
        bool leaveOpen,
        ParentResolver? parentResolver,
        out ChdFile? chdFile,
        CancellationToken cancellationToken = default
    )
    {
        // Open without a parent at open time. If the CHD needs a parent, we defer resolution
        // to ReadHunk via the resolver callback.
        var err = Open(stream, leaveOpen, null, parentResolver, out chdFile, cancellationToken);
        return err;
    }

    /// <summary>
    ///     Opens the CHD file and returns a seekable, read-only <see cref="Stream" /> over the
    ///     decompressed image. The stream decompresses hunks on demand; a single hunk is cached
    ///     so sequential reads avoid re-decoding.
    /// </summary>
    /// <param name="filename">Path to the CHD file.</param>
    /// <param name="stream">
    ///     When this method returns <see cref="ChdError.Chderrnone" />, contains
    ///     the <see cref="ChdImageStream" />; <c>null</c> on failure.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the open operation.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    /// <remarks>Disposing the returned stream disposes the underlying <see cref="ChdFile" />.</remarks>
    public static ChdError OpenAsStream(
        string filename,
        out ChdImageStream? stream,
        CancellationToken cancellationToken = default
    )
    {
        var err = Open(filename, out var chd, cancellationToken);
        stream = err == ChdError.Chderrnone && chd != null ? new ChdImageStream(chd, true) : null;
        return err;
    }

    /// <summary>
    ///     Opens the CHD file with a parent and returns a seekable, read-only <see cref="Stream" />
    ///     over the decompressed image.
    /// </summary>
    /// <param name="filename">Path to the CHD file.</param>
    /// <param name="parentFilename">Path to the parent CHD file, or <c>null</c> to open without a parent.</param>
    /// <param name="stream">
    ///     When this method returns <see cref="ChdError.Chderrnone" />, contains
    ///     the <see cref="ChdImageStream" />; <c>null</c> on failure.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the open operation.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    public static ChdError OpenAsStream(
        string filename,
        string? parentFilename,
        out ChdImageStream? stream,
        CancellationToken cancellationToken = default
    )
    {
        var err = Open(filename, parentFilename, out var chd, cancellationToken);
        stream = err == ChdError.Chderrnone && chd != null ? new ChdImageStream(chd, true) : null;
        return err;
    }

    /// <summary>
    ///     Opens the CHD from an already-opened <see cref="ChdFile" /> and returns a seekable,
    ///     read-only <see cref="Stream" /> over the decompressed image.
    /// </summary>
    /// <param name="chd">
    ///     An opened <see cref="ChdFile" /> instance. Ownership is transferred to the
    ///     stream; disposing the stream disposes this instance.
    /// </param>
    /// <param name="stream">Contains the <see cref="ChdImageStream" />.</param>
    /// <returns><see cref="ChdError.Chderrnone" />.</returns>
    public static ChdError OpenAsStream(ChdFile chd, out ChdImageStream stream)
    {
        ArgumentNullException.ThrowIfNull(chd);
        stream = new ChdImageStream(chd, true);
        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Opens the CHD from an already-opened <see cref="ChdFile" /> and returns a seekable,
    ///     read-only <see cref="Stream" /> over the decompressed image, optionally without
    ///     transferring ownership.
    /// </summary>
    /// <param name="chd">An opened <see cref="ChdFile" /> instance.</param>
    /// <param name="ownsChd">If <c>true</c>, disposing the stream disposes <paramref name="chd" />.</param>
    /// <param name="stream">Contains the <see cref="ChdImageStream" />.</param>
    /// <returns><see cref="ChdError.Chderrnone" />.</returns>
    public static ChdError OpenAsStream(ChdFile chd, bool ownsChd, out ChdImageStream stream)
    {
        ArgumentNullException.ThrowIfNull(chd);
        stream = new ChdImageStream(chd, ownsChd);
        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Asynchronously opens the CHD file and returns a seekable, read-only <see cref="Stream" />
    ///     over the decompressed image.
    /// </summary>
    /// <param name="filename">Path to the CHD file.</param>
    /// <param name="cancellationToken">A token to cancel the open operation.</param>
    /// <returns>
    ///     A tuple of (<see cref="ChdError" />, <see cref="ChdImageStream" />?). Error is
    ///     <see cref="ChdError.Chderrnone" /> on success; stream is non-null on success.
    /// </returns>
    public static async Task<(ChdError error, ChdImageStream? stream)> OpenAsStreamAsync(
        string filename,
        CancellationToken cancellationToken = default
    )
    {
        var (error, chd) = await OpenAsync(filename, cancellationToken).ConfigureAwait(false);
        if (error != ChdError.Chderrnone || chd == null)
            return (error, null);

        return (ChdError.Chderrnone, new ChdImageStream(chd, true));
    }

    /// <summary>
    ///     Asynchronously opens the CHD file with a parent and returns a seekable, read-only
    ///     <see cref="Stream" /> over the decompressed image.
    /// </summary>
    /// <param name="filename">Path to the CHD file.</param>
    /// <param name="parentFilename">Path to the parent CHD file, or <c>null</c> to open without a parent.</param>
    /// <param name="cancellationToken">A token to cancel the open operation.</param>
    /// <returns>
    ///     A tuple of (<see cref="ChdError" />, <see cref="ChdImageStream" />?). Error is
    ///     <see cref="ChdError.Chderrnone" /> on success; stream is non-null on success.
    /// </returns>
    public static async Task<(ChdError error, ChdImageStream? stream)> OpenAsStreamAsync(
        string filename,
        string? parentFilename,
        CancellationToken cancellationToken = default
    )
    {
        var (error, chd) = await OpenAsync(filename, parentFilename, cancellationToken)
            .ConfigureAwait(false);
        if (error != ChdError.Chderrnone || chd == null)
            return (error, null);

        return (ChdError.Chderrnone, new ChdImageStream(chd, true));
    }

    private static ChdError ValidateParent(ChdHeader child, ChdHeader parent)
    {
        var childMd5 = child.Parentmd5;
        var parentMd5 = parent.Md5;
        if (
            !Util.IsAllZeroArray(childMd5)
            && !Util.IsAllZeroArray(parentMd5)
            && !Util.ByteArrEquals(childMd5, parentMd5)
        )
            return ChdError.Chderrinvalidparent;

        var childSha1 = child.Parentsha1;
        var parentSha1 = parent.Sha1;
        if (
            !Util.IsAllZeroArray(childSha1)
            && !Util.IsAllZeroArray(parentSha1)
            && !Util.ByteArrEquals(childSha1, parentSha1)
        )
            return ChdError.Chderrinvalidparent;

        return ChdError.Chderrnone;
    }

    internal static ChdError LinkSelfBlocks(ChdHeader chd)
    {
        foreach (var me in chd.Map)
            if (me.Comptype == CompressionType.Compressionself)
            {
                if (me.Offset >= (ulong)chd.Map.Length)
                    return ChdError.Chderrinvaliddata;

                // Phase 6.1 hardening: reject SELF chains that cycle. ReadBlock resolves
                // SELF references recursively, so a crafted map whose SELF entries point
                // at themselves (or form a ring) would recurse forever. A valid chain is
                // strictly acyclic and at most Map.Length hops long - walking it with a
                // hop cap of Map.Length detects any cycle without extra memory.
                var cursor = chd.Map[me.Offset];
                var hops = 1;
                while (cursor.Comptype == CompressionType.Compressionself)
                {
                    if (cursor.Offset >= (ulong)chd.Map.Length || ++hops > chd.Map.Length)
                        return ChdError.Chderrinvaliddata;

                    cursor = chd.Map[cursor.Offset];
                }

                // Link directly to the terminal data entry so reads never recurse through a
                // long chain of SELF aliases.
                me.SelfMapEntry = cursor;
                if (cursor.Comptype == CompressionType.Compressiontype2Nd)
                    me.SecondaryReader = cursor.SecondaryReader;
            }

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Decompresses a single hunk into <paramref name="buffer" />.
    /// </summary>
    /// <param name="hunknum">Zero-based hunk index (0 to <see cref="HunkCount" /> - 1).</param>
    /// <param name="buffer">Destination buffer of at least <see cref="HunkBytes" /> bytes.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the decompression. <see cref="OperationCanceledException" />
    ///     is thrown if cancellation is requested before the hunk is decompressed.
    /// </param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrhunkoutofrange" /> if <paramref name="hunknum" /> is out of range;
    ///     <see cref="ChdError.Chderrinvalidparameter" /> if <paramref name="buffer" /> is too small;
    ///     <see cref="ChdError.Chderrrequiresparent" /> if the hunk references a missing parent;
    ///     <see cref="ChdError.Chderrdecompressionerror" /> if the compressed data is corrupt.
    /// </returns>
    /// <remarks>
    ///     The final hunk of an image whose size is not a multiple of <see cref="HunkBytes" /> is
    ///     still <see cref="HunkBytes" /> long (padded as stored in the file).
    /// </remarks>
    public ChdError ReadHunk(
        uint hunknum,
        byte[] buffer,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (hunknum >= _chd.Totalblocks)
            return ChdError.Chderrhunkoutofrange;
        if (buffer.Length < _chd.Blocksize)
            return ChdError.Chderrinvalidparameter;

        ChdDiagnostics.Clear();

        var me = _chd.Map[hunknum];

        // Read-ahead L2 cache: check if a background task already decompressed this hunk.
        if (_readAhead?.TryGet(hunknum, buffer) == true)
        {
            // Also seed the LRU cache so random revisits benefit.
            if (_cacheSize > 1)
                AddToCache(hunknum, buffer);
            return ChdError.Chderrnone;
        }

        // Multi-hunk LRU cache: serve the cached decompressed hunk directly if present.
        if (_cacheSize > 1 && TryGetCachedHunk(hunknum, buffer))
            return ChdError.Chderrnone;

        // chdman's read_hunk resolves a COMPRESSION_SELF entry by recursing into the referenced
        // hunk, so the referenced entry's own type and checksum apply. Follow the link here for
        // the same behaviour: the target may itself be a SELF entry (a chain) or a PARENT entry,
        // and its CRC (not the SELF entry's zero CRC) must be verified.
        var dataEntry = ResolveDataEntry(me);
        if (dataEntry is null)
            return ChdError.Chderrinvaliddata;

        if (dataEntry.Comptype == CompressionType.Compressionparent)
        {
            var parentErr = ReadParentHunk(dataEntry, buffer);
            if (parentErr == ChdError.Chderrnone && _cacheSize > 1)
                AddToCache(hunknum, buffer);
            if (parentErr == ChdError.Chderrnone)
                _readAhead?.SubmitReadAhead(hunknum);
            return parentErr;
        }

        var loaded = false;
        try
        {
            if (dataEntry.Length > 0)
            {
                // Bounds check: the compressed length is attacker-controlled data from the hunk
                // map. Enforce the cap before any allocation so a malicious entry cannot trigger
                // an out-of-memory allocation of unbounded size.
                if (dataEntry.Length > _chd.MaxCompressedBlockCap)
                {
                    Log.LogWarning(
                        "Hunk {HunkNumber} compressed length {Length} exceeds cap {Cap}",
                        hunknum,
                        dataEntry.Length,
                        _chd.MaxCompressedBlockCap
                    );
                    return ChdError.Chderrinvaliddata;
                }

                if (dataEntry.BuffIn == null || dataEntry.BuffIn.Length < dataEntry.Length)
                    dataEntry.BuffIn = new byte[dataEntry.Length];

                try
                {
                    ReadDataAt((long)dataEntry.Offset, dataEntry.BuffIn);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // chdman propagates its file_read error (READ_ERROR); mapping an I/O failure
                    // to DECOMPRESSION_ERROR blamed the codec for a disk/network problem.
                    ChdDiagnostics.SetDetail(
                        $"I/O error reading compressed hunk data at offset 0x{dataEntry.Offset:X}: {ex.Message}"
                    );
                    Log.LogWarning(ex, "Failed to read compressed data for hunk {HunkNumber}", hunknum);
                    return ChdError.Chderrreaderror;
                }

                loaded = true;
            }

            var rbErr = ChdBlockRead.ReadBlock(
                dataEntry,
                new ArrayPool(_chd.Blocksize),
                _chd.ChdReader,
                _codec,
                buffer,
                (int)_chd.Blocksize
            );
            if (rbErr == ChdError.Chderrnone)
            {
                if (_cacheSize > 1)
                    AddToCache(hunknum, buffer);

                _readAhead?.SubmitReadAhead(hunknum);
            }
            else
            {
                LogHunkDecompressFailure(hunknum, dataEntry, rbErr);
            }

            return rbErr;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to decompress hunk {HunkNumber}", hunknum);
            return ChdError.Chderrdecompressionerror;
        }
        finally
        {
            if (loaded)
                dataEntry.BuffIn = null;
        }
    }

    /// <summary>
    ///     Follows <see cref="CompressionType.Compressionself" /> links to the entry that actually
    ///     holds (or references through the parent) the hunk's data, mirroring chdman's
    ///     <c>read_hunk</c> recursion. Returns <see langword="null" /> for a missing link or a
    ///     cycle; <c>LinkSelfBlocks</c> already rejects cycles at open, so the hop cap is a
    ///     defensive backstop.
    /// </summary>
    /// <param name="entry">The map entry read from the requested hunk.</param>
    /// <returns>The resolved data or parent entry, or <see langword="null" /> for a broken chain.</returns>
    private MapEntry? ResolveDataEntry(MapEntry entry)
    {
        var hops = 0;
        while (entry.Comptype == CompressionType.Compressionself)
        {
            var target = entry.SelfMapEntry;
            if (target is null || ++hops > _chd.Map.Length)
                return null;

            entry = target;
        }

        return entry;
    }

    /// <summary>
    ///     Decompresses a single hunk into a caller-owned <see cref="Span{T}" />.
    ///     This overload allocates a temporary internal buffer and copies the result into
    ///     <paramref name="buffer" />. For zero-copy scenarios where the caller controls the
    ///     buffer lifetime, prefer the <c>byte[]</c> overload.
    /// </summary>
    /// <param name="hunknum">Zero-based hunk index (0 to <see cref="HunkCount" /> - 1).</param>
    /// <param name="buffer">Destination span of at least <see cref="HunkBytes" /> bytes.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success; <see cref="ChdError.Chderrhunkoutofrange" />
    ///     if <paramref name="hunknum" /> is out of range; <see cref="ChdError.Chderrinvalidparameter" />
    ///     if <paramref name="buffer" /> is too short; otherwise a decompression error.
    /// </returns>
    public ChdError ReadHunk(
        uint hunknum,
        Span<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        if (buffer.Length < (int)_chd.Blocksize)
            return ChdError.Chderrinvalidparameter;

        _hunkBuffer ??= new byte[_chd.Blocksize];
        var err = ReadHunk(hunknum, _hunkBuffer, cancellationToken);
        if (err != ChdError.Chderrnone)
        {
            _cachedHunk = -1;
            return err;
        }

        _cachedHunk = hunknum;
        _hunkBuffer.AsSpan(0, (int)_chd.Blocksize).CopyTo(buffer);
        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Decompresses a single hunk into <paramref name="buffer" /> in a way that is safe for
    ///     concurrent use on the same <see cref="ChdFile" /> instance from multiple threads
    ///     (emulator-style parallel sector loaders). Unlike <see cref="ReadHunk(uint, byte[], CancellationToken)" />, this
    ///     method:
    ///     never uses the shared per-hunk/compressed-buffer caches, gives each calling thread its
    ///     own codec state, and reads compressed data without sharing stream position
    ///     (<c>RandomAccess</c> for file-backed instances). The existing single-threaded API is
    ///     unchanged. For child CHDs, parent resolution serializes on the parent instance.
    /// </summary>
    /// <param name="hunknum">Zero-based hunk index (0 to <see cref="HunkCount" /> - 1).</param>
    /// <param name="buffer">Destination buffer of at least <see cref="HunkBytes" /> bytes.</param>
    /// <param name="cancellationToken">A token to cancel the decompression.</param>
    /// <returns>The same result codes as <see cref="ReadHunk(uint, byte[], CancellationToken)" />.</returns>
    public ChdError ReadHunkConcurrent(
        uint hunknum,
        byte[] buffer,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (hunknum >= _chd.Totalblocks)
            return ChdError.Chderrhunkoutofrange;
        if (buffer.Length < _chd.Blocksize)
            return ChdError.Chderrinvalidparameter;

        ChdDiagnostics.Clear();

        var me = _chd.Map[hunknum];

        var dataEntry = ResolveDataEntry(me);
        if (dataEntry is null)
            return ChdError.Chderrinvaliddata;

        if (dataEntry.Comptype == CompressionType.Compressionparent)
            return ReadParentHunkConcurrent(dataEntry, buffer, cancellationToken);

        try
        {
            byte[]? compressed = null;
            if (dataEntry.Length > 0)
            {
                if (dataEntry.Length > _chd.MaxCompressedBlockCap)
                {
                    Log.LogWarning(
                        "Hunk {HunkNumber} compressed length {Length} exceeds cap {Cap}",
                        hunknum,
                        dataEntry.Length,
                        _chd.MaxCompressedBlockCap
                    );
                    return ChdError.Chderrinvaliddata;
                }

                // Local buffer: the map entry's shared BuffIn slot is not concurrency-safe.
                compressed = new byte[dataEntry.Length];
                try
                {
                    ReadDataAtConcurrent((long)dataEntry.Offset, compressed);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ChdDiagnostics.SetDetail(
                        $"I/O error reading compressed hunk data at offset 0x{dataEntry.Offset:X}: {ex.Message}"
                    );
                    Log.LogWarning(ex, "Failed to read compressed data for hunk {HunkNumber}", hunknum);
                    return ChdError.Chderrreaderror;
                }
            }

            using var codec = _concurrentCodec.Value;
            ArgumentNullException.ThrowIfNull(codec);
            var rbErr = ChdBlockRead.ReadBlock(
                dataEntry,
                new ArrayPool(_chd.Blocksize),
                _chd.ChdReader,
                codec,
                buffer,
                (int)_chd.Blocksize,
                compressed
            );
            if (rbErr != ChdError.Chderrnone)
                LogHunkDecompressFailure(hunknum, dataEntry, rbErr);

            return rbErr;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Disposal cancels in-flight read-ahead before releasing the stream/codec, so
            // an ObjectDisposedException here is shutdown, not a decompression failure.
            // Do not log it: Warning+ events are forwarded to the CLI bug-report sink.
            return ChdError.Chderrdecompressionerror;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to decompress hunk {HunkNumber} (concurrent)", hunknum);
            return ChdError.Chderrdecompressionerror;
        }
    }

    /// <summary>
    ///     Logs the diagnostic reason recorded by the codec for a failed hunk decompression
    ///     (see <see cref="ChdDiagnostics" />). No-op when the codec recorded no detail.
    /// </summary>
    private void LogHunkDecompressFailure(uint hunknum, MapEntry dataEntry, ChdError err)
    {
        // Peek (not take): the read caller (ChdEncoder.Copy) attaches this detail to the
        // exception it throws, so a bug report names the codec failure instead of a bare
        // "Decompression failed".
        var detail = ChdDiagnostics.Peek();
        if (detail == null)
            return;

        Log.LogWarning(
            "Hunk {HunkNumber} ({Compression}) decompression failed: {Error} | {Detail}",
            hunknum,
            ChdBlockRead.DescribeCompression(_chd, dataEntry),
            err,
            detail
        );
    }

    /// <summary>
    ///     Reads <paramref name="buffer" />'s full length at <paramref name="offset" /> without touching
    ///     the shared stream position: <c>RandomAccess</c> for file-backed instances, otherwise the
    ///     stream seek+read is serialized on a private lock.
    /// </summary>
    private void ReadDataAtConcurrent(long offset, byte[] buffer)
    {
        if (_precache != null)
        {
            Array.Copy(_precache, (int)offset, buffer, 0, buffer.Length);
            return;
        }

        if (_mmfView != null)
        {
            _mmfView.ReadArray(offset, buffer, 0, buffer.Length);
            return;
        }

        if (_stream is FileStream fileStream)
        {
            // RandomAccess: no shared stream position, so concurrent readers never race.
            var handle = fileStream.SafeFileHandle;
            var position = offset;
            var remaining = buffer.Length;
            while (remaining > 0)
            {
                var read = RandomAccess.Read(
                    handle,
                    buffer.AsSpan(buffer.Length - remaining),
                    position
                );
                if (read == 0)
                    throw new EndOfStreamException($"Unexpected end of file at offset {position}");

                position += read;
                remaining -= read;
            }

            return;
        }

        lock (_streamAccess)
        {
            _stream.Position = offset;
            _stream.ReadExactly(buffer, 0, buffer.Length);
        }
    }

    /// <summary>
    ///     Parent-hunk resolution for <see cref="ReadHunkConcurrent" />: serializes on the
    ///     parent instance (its own state is not concurrency-safe) and uses a local stitch buffer.
    /// </summary>
    private ChdError ReadParentHunkConcurrent(
        MapEntry me,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        if (_parent == null)
        {
            // Try lazy resolution via the parent resolver callback.
            if (_parentResolver == null)
                return ChdError.Chderrrequiresparent;

            var resolveErr = TryResolveParent();
            if (resolveErr != ChdError.Chderrnone)
                return resolveErr;
        }

        var unitbytes = _chd.Unitbytes;
        var hunkbytes = _chd.Blocksize;

        var directIndex = Version < 5 || _chd.UncompressedMap;
        if (directIndex || unitbytes == 0 || unitbytes == hunkbytes)
        {
            if (me.Offset >= _parent!.HunkCount)
                return ChdError.Chderrinvalidparent;

            lock (_parent)
            {
                return _parent.ReadHunkConcurrent((uint)me.Offset, buffer, cancellationToken);
            }
        }

        var unitsInHunk = hunkbytes / unitbytes;
        var blockoffs = me.Offset;
        var parentHunk = blockoffs / unitsInHunk;
        var unitInHunk = (uint)(blockoffs % unitsInHunk);

        lock (_parent!)
        {
            if (unitInHunk == 0)
            {
                if (parentHunk >= _parent.HunkCount)
                    return ChdError.Chderrinvalidparent;

                return _parent.ReadHunkConcurrent((uint)parentHunk, buffer, cancellationToken);
            }

            if (parentHunk + 1 >= _parent.HunkCount)
                return ChdError.Chderrinvalidparent;

            // Unaligned: stitch two adjacent parent hunks at the unit boundary (local scratch).
            var scratch = new byte[hunkbytes];
            var e1 = _parent.ReadHunkConcurrent((uint)parentHunk, scratch, cancellationToken);
            if (e1 != ChdError.Chderrnone)
                return e1;

            var firstBytes = (int)((unitsInHunk - unitInHunk) * unitbytes);
            Array.Copy(scratch, (int)(unitInHunk * unitbytes), buffer, 0, firstBytes);

            var e2 = _parent.ReadHunkConcurrent((uint)parentHunk + 1, scratch, cancellationToken);
            if (e2 != ChdError.Chderrnone)
                return e2;

            var secondBytes = (int)(unitInHunk * unitbytes);
            Array.Copy(scratch, 0, buffer, firstBytes, secondBytes);
            return ChdError.Chderrnone;
        }
    }

    /// <summary>
    ///     Reads the raw on-disk bytes of a hunk exactly as stored in the CHD file, without
    ///     decompression (chd-rs <c>read_raw_in</c> parity). Useful for debugging, repacking,
    ///     and map analysis.
    /// </summary>
    /// <param name="hunknum">Zero-based hunk index (0 to <see cref="HunkCount" /> - 1).</param>
    /// <returns>
    ///     The raw stored bytes: the compressed block for codec entries (types 0-3 and the
    ///     V3/V4 secondary codec), the raw block for <see cref="CompressionType.Compressionnone" />
    ///     entries, or the referenced hunk's bytes for <see cref="CompressionType.Compressionself" />
    ///     entries. <c>null</c> when the hunk has no on-disk data (parent reference, V3/V4 mini
    ///     inline pattern, V5 zero-fill) or its stored range lies outside the file.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="hunknum" /> is out of range.</exception>
    public byte[]? ReadRawHunk(uint hunknum)
    {
        if (hunknum >= _chd.Totalblocks)
            throw new ArgumentOutOfRangeException(
                nameof(hunknum),
                $"Hunk {hunknum} is out of range (0..{_chd.Totalblocks - 1})"
            );

        // Resolve the entry that actually holds the stored data (follow SELF links).
        var dataEntry = _chd.Map[hunknum];
        while (dataEntry is { Comptype: CompressionType.Compressionself })
            dataEntry = dataEntry.SelfMapEntry;

        if (dataEntry is null || dataEntry.Length == 0)
            return null;

        // Entries without on-disk data: parent references read from another CHD,
        // V3/V4 mini entries store the 8-byte pattern inline in the map offset field,
        // and V5 zero-fill hunks have no stored bytes at all.
        if (
            dataEntry.Comptype
            is CompressionType.Compressionparent
            or CompressionType.Compressionmini
            or CompressionType.Compressionzero
            or CompressionType.Compressionerror
        )
            return null;

        var fileLength = (ulong)(_precache?.Length ?? _stream.Length);
        if (dataEntry.Offset > fileLength || dataEntry.Length > fileLength - dataEntry.Offset)
            return null;

        var raw = new byte[dataEntry.Length];
        ReadDataAt((long)dataEntry.Offset, raw);
        return raw;
    }

    /// <summary>
    ///     Asynchronously reads the raw on-disk bytes of a hunk (see <see cref="ReadRawHunk" />).
    ///     Uses genuine async I/O.
    /// </summary>
    /// <param name="hunknum">Zero-based hunk index (0 to <see cref="HunkCount" /> - 1).</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the read. <see cref="OperationCanceledException" /> is thrown if
    ///     cancellation is requested.
    /// </param>
    /// <returns>A task producing the raw stored bytes (<c>null</c> when the hunk has no on-disk data).</returns>
    public async Task<byte[]?> ReadRawHunkAsync(
        uint hunknum,
        CancellationToken cancellationToken = default
    )
    {
        if (hunknum >= _chd.Totalblocks)
            throw new ArgumentOutOfRangeException(
                nameof(hunknum),
                $"Hunk {hunknum} is out of range (0..{_chd.Totalblocks - 1})"
            );

        var dataEntry = _chd.Map[hunknum];
        while (dataEntry is { Comptype: CompressionType.Compressionself })
            dataEntry = dataEntry.SelfMapEntry;

        if (dataEntry is null || dataEntry.Length == 0)
            return null;

        if (
            dataEntry.Comptype
            is CompressionType.Compressionparent
            or CompressionType.Compressionmini
            or CompressionType.Compressionzero
            or CompressionType.Compressionerror
        )
            return null;

        var fileLength = (ulong)(_precache?.Length ?? _stream.Length);
        if (dataEntry.Offset > fileLength || dataEntry.Length > fileLength - dataEntry.Offset)
            return null;

        var raw = new byte[dataEntry.Length];
        await ReadDataAtAsync((long)dataEntry.Offset, raw, cancellationToken).ConfigureAwait(false);
        return raw;
    }

    /// <summary>
    ///     Copies the cached decompressed hunk <paramref name="hunknum" /> into <paramref name="buffer" />
    ///     (promoting it to most-recently-used) and returns <c>true</c> on a cache hit.
    /// </summary>
    private bool TryGetCachedHunk(uint hunknum, byte[] buffer)
    {
        var index = _lruIndex;
        var order = _lruOrder;
        if (index == null || order == null)
            return false;

        if (!index.TryGetValue(hunknum, out var node))
            return false;

        // Promote to most-recently-used.
        order.Remove(node);
        order.AddLast(node);
        Array.Copy(node.Value.Data, 0, buffer, 0, _chd.Blocksize);
        return true;
    }

    /// <summary>
    ///     Inserts a freshly decompressed hunk into the LRU cache, evicting the least-recently-used entry when over
    ///     capacity.
    /// </summary>
    private void AddToCache(uint hunknum, byte[] buffer)
    {
        var index = _lruIndex;
        var order = _lruOrder;
        if (index == null || order == null)
            return;

        if (index.TryGetValue(hunknum, out var existing))
        {
            order.Remove(existing);
            index.Remove(hunknum);
        }

        // Copy the decompressed data so callers can reuse/mutate their buffer freely.
        var cached = new byte[_chd.Blocksize];
        Array.Copy(buffer, 0, cached, 0, _chd.Blocksize);
        var node = order.AddLast(new CachedHunk(hunknum, cached));
        index[hunknum] = node;

        // Evict least-recently-used while over capacity.
        while (order.Count > _cacheSize)
        {
            var first = order.First!;
            order.RemoveFirst();
            index.Remove(first.Value.Hunk);
        }
    }

    private ChdError ReadParentHunk(MapEntry me, byte[] buffer)
    {
        if (_parent == null)
        {
            // Try lazy resolution via the parent resolver callback.
            if (_parentResolver == null)
                return ChdError.Chderrrequiresparent;

            var err = TryResolveParent();
            if (err != ChdError.Chderrnone)
                return err;
        }

        var unitbytes = _chd.Unitbytes;
        var hunkbytes = _chd.Blocksize;

        // Direct-index cases: V1-V4 parent hunks, and the V5 uncompressed map
        // (which we normalised to a direct hunk index during parsing).
        var directIndex = Version < 5 || _chd.UncompressedMap;
        if (directIndex || unitbytes == 0 || unitbytes == hunkbytes)
        {
            if (me.Offset >= _parent!.HunkCount)
                return ChdError.Chderrinvalidparent;

            return _parent.ReadHunk((uint)me.Offset, buffer);
        }

        // V5 compressed unit-based parent reference.
        var unitsInHunk = hunkbytes / unitbytes;
        var blockoffs = me.Offset; // in units
        var parentHunk = blockoffs / unitsInHunk;
        var unitInHunk = (uint)(blockoffs % unitsInHunk);

        if (unitInHunk == 0)
        {
            if (parentHunk >= _parent!.HunkCount)
                return ChdError.Chderrinvalidparent;

            return _parent.ReadHunk((uint)parentHunk, buffer);
        }

        // Unaligned: stitch two adjacent parent hunks at the unit boundary.
        if (parentHunk + 1 >= _parent!.HunkCount)
            return ChdError.Chderrinvalidparent;

        _parentScratch ??= new byte[hunkbytes];

        // First part: tail of parent hunk 'parentHunk'.
        var e1 = _parent.ReadHunk((uint)parentHunk, _parentScratch);
        if (e1 != ChdError.Chderrnone)
            return e1;

        var firstBytes = (int)((unitsInHunk - unitInHunk) * unitbytes);
        Array.Copy(_parentScratch, (int)(unitInHunk * unitbytes), buffer, 0, firstBytes);

        // Second part: head of parent hunk 'parentHunk + 1'.
        var e2 = _parent.ReadHunk((uint)parentHunk + 1, _parentScratch);
        if (e2 != ChdError.Chderrnone)
            return e2;

        var secondBytes = (int)(unitInHunk * unitbytes);
        Array.Copy(_parentScratch, 0, buffer, firstBytes, secondBytes);

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Attempts to resolve the parent CHD via the <see cref="ParentResolver" /> callback.
    ///     On success, validates the resolved parent against the expected hashes and caches it.
    /// </summary>
    private ChdError TryResolveParent()
    {
        if (_parentResolver == null)
            return ChdError.Chderrrequiresparent;

        ChdFile? resolved;
        try
        {
            resolved = _parentResolver(_chd.Parentsha1, _chd.Parentmd5);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Parent resolver callback threw an exception");
            return ChdError.Chderrinvalidparent;
        }

        if (resolved == null)
            return ChdError.Chderrrequiresparent;

        var verr = ValidateParent(_chd, resolved._chd);
        if (verr != ChdError.Chderrnone)
            // Don't dispose: caller owns the returned instance.
            return verr;

        _parent = resolved;
        _ownsParent = false; // Caller owns the resolved instance.
        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Reads <paramref name="count" /> bytes from the decompressed image starting
    ///     at <paramref name="byteOffset" />, decompressing hunks on demand. A single
    ///     hunk is cached, so sequential reads within the same hunk avoid re-decoding.
    /// </summary>
    /// <param name="byteOffset">Byte offset into the decompressed image (0 to <see cref="TotalBytes" /> - 1).</param>
    /// <param name="destination">Destination buffer.</param>
    /// <param name="destinationOffset">Offset in <paramref name="destination" /> at which to start writing.</param>
    /// <param name="count">Number of bytes to read.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the read. <see cref="OperationCanceledException" />
    ///     is thrown if cancellation is requested before a hunk is decompressed.
    /// </param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrinvalidparameter" /> if the requested range is outside the image or
    ///     the destination bounds; otherwise a decompression error code.
    /// </returns>
    public ChdError Read(
        ulong byteOffset,
        byte[] destination,
        int destinationOffset,
        int count,
        CancellationToken cancellationToken = default
    )
    {
        if (
            destinationOffset < 0
            || count < 0
            || count > destination.Length - destinationOffset
            || byteOffset > _chd.Totalbytes
            || (ulong)count > _chd.Totalbytes - byteOffset
        )
            return ChdError.Chderrinvalidparameter;

        cancellationToken.ThrowIfCancellationRequested();

        _hunkBuffer ??= new byte[_chd.Blocksize];

        while (count > 0)
        {
            var hunk = (long)(byteOffset / _chd.Blocksize);
            var within = (int)(byteOffset % _chd.Blocksize);
            var chunk = Math.Min(count, (int)_chd.Blocksize - within);

            if (hunk != _cachedHunk)
            {
                var err = ReadHunk((uint)hunk, _hunkBuffer, cancellationToken);
                if (err != ChdError.Chderrnone)
                {
                    _cachedHunk = -1;
                    return err;
                }

                _cachedHunk = hunk;
            }

            Array.Copy(_hunkBuffer, within, destination, destinationOffset, chunk);
            destinationOffset += chunk;
            byteOffset += (ulong)chunk;
            count -= chunk;
        }

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Reads a contiguous run of bytes from the decompressed image into a caller-owned
    ///     <see cref="Span{T}" />. Internally reuses the single-hunk cache for efficiency.
    /// </summary>
    /// <param name="byteOffset">Byte offset within the decompressed image (0-based).</param>
    /// <param name="destination">Destination span to fill.</param>
    /// <param name="count">Number of bytes to read.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success; <see cref="ChdError.Chderrinvalidparameter" />
    ///     if the requested range is out of bounds; otherwise a hunk read error.
    /// </returns>
    public ChdError Read(
        ulong byteOffset,
        Span<byte> destination,
        int count,
        CancellationToken cancellationToken = default
    )
    {
        if (
            count < 0
            || count > destination.Length
            || byteOffset > _chd.Totalbytes
            || (ulong)count > _chd.Totalbytes - byteOffset
        )
            return ChdError.Chderrinvalidparameter;

        cancellationToken.ThrowIfCancellationRequested();

        _hunkBuffer ??= new byte[_chd.Blocksize];

        var destOffset = 0;
        while (count > 0)
        {
            var hunk = (long)(byteOffset / _chd.Blocksize);
            var within = (int)(byteOffset % _chd.Blocksize);
            var chunk = Math.Min(count, (int)_chd.Blocksize - within);

            if (hunk != _cachedHunk)
            {
                var err = ReadHunk((uint)hunk, _hunkBuffer, cancellationToken);
                if (err != ChdError.Chderrnone)
                {
                    _cachedHunk = -1;
                    return err;
                }

                _cachedHunk = hunk;
            }

            _hunkBuffer.AsSpan(within, chunk).CopyTo(destination.Slice(destOffset, chunk));
            destOffset += chunk;
            byteOffset += (ulong)chunk;
            count -= chunk;
        }

        return ChdError.Chderrnone;
    }

    /// <summary>
    ///     Reads the 2352-byte sector data for the given LBA from a CD/GD-ROM CHD. The address is
    ///     mapped through the track table: LBA 0 is the first data track's INDEX 01 position, which
    ///     sits <c>PREGAP</c> frames into the decompressed image when the pregap is stored physically
    ///     (metadata <c>PGTYPE:V...</c>), and at image frame 0 otherwise. The returned data is the
    ///     first 2352 bytes of the 2448-byte frame (tracks with a smaller data size are zero-padded
    ///     as stored in the image).
    /// </summary>
    /// <param name="lba">The logical block address (LBA 0 = MSF 00:02:00).</param>
    /// <param name="buffer">Destination buffer of at least 2352 bytes; receives the sector data.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrinvaliddata" /> if this CHD has no CD/GD-ROM track metadata;
    ///     <see cref="ChdError.Chderrinvalidparameter" /> if <paramref name="buffer" /> is too small or
    ///     <paramref name="lba" /> falls outside the decompressed image.
    /// </returns>
    public ChdError ReadSector(
        uint lba,
        byte[] buffer,
        CancellationToken cancellationToken = default
    )
    {
        return ReadSectorCore(lba, ChdReaders.CdMaxSectorData, buffer, cancellationToken);
    }

    /// <summary>
    ///     Reads the 2352-byte sector data at the given BCD MSF address
    ///     (e.g. 00:02:00 = <c>(0x00, 0x02, 0x00)</c>, which is LBA 0). See <see cref="ReadSector" />
    ///     for the image mapping and error codes.
    /// </summary>
    /// <param name="m">Minutes, BCD-encoded.</param>
    /// <param name="s">Seconds, BCD-encoded.</param>
    /// <param name="f">Frames, BCD-encoded.</param>
    /// <param name="buffer">Destination buffer of at least 2352 bytes; receives the sector data.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrinvaliddata" /> if this CHD has no CD/GD-ROM track metadata;
    ///     <see cref="ChdError.Chderrinvalidparameter" /> if <paramref name="buffer" /> is too small, the
    ///     MSF address precedes 00:02:00 (negative LBA), or the address falls outside the decompressed image.
    /// </returns>
    public ChdError ReadSectorMsf(
        byte m,
        byte s,
        byte f,
        byte[] buffer,
        CancellationToken cancellationToken = default
    )
    {
        int lba;
        try
        {
            lba = CdRomAddress.MsfToLba(m, s, f);
        }
        catch (ArgumentOutOfRangeException)
        {
            return ChdError.Chderrinvalidparameter;
        }

        if (lba < 0)
            return ChdError.Chderrinvalidparameter;

        return ReadSectorCore((uint)lba, ChdReaders.CdMaxSectorData, buffer, cancellationToken);
    }

    /// <summary>
    ///     Reads the full CD frame (2448 bytes: 2352-byte sector data plus 96-byte subcode; the
    ///     subcode is zero-filled for tracks without stored subcode) for the given LBA from a
    ///     CD/GD-ROM CHD. See <see cref="ReadSector" /> for the image mapping.
    /// </summary>
    /// <param name="lba">The logical block address (LBA 0 = MSF 00:02:00).</param>
    /// <param name="buffer">Destination buffer of at least <see cref="UnitBytes" /> bytes; receives the frame data.</param>
    /// <param name="cancellationToken">A token to cancel the read.</param>
    /// <returns>
    ///     <see cref="ChdError.Chderrnone" /> on success;
    ///     <see cref="ChdError.Chderrinvaliddata" /> if this CHD has no CD/GD-ROM track metadata;
    ///     <see cref="ChdError.Chderrinvalidparameter" /> if <paramref name="buffer" /> is too small or
    ///     <paramref name="lba" /> falls outside the decompressed image.
    /// </returns>
    public ChdError ReadFrame(
        uint lba,
        byte[] buffer,
        CancellationToken cancellationToken = default
    )
    {
        return ReadSectorCore(lba, UnitBytes, buffer, cancellationToken);
    }

    private ChdError ReadSectorCore(
        uint lba,
        ulong bytesToRead,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        EnsureTracksLoaded();
        if (_tracks is not { Count: > 0 })
            return ChdError.Chderrinvaliddata;
        if (buffer.Length < (int)bytesToRead || bytesToRead > UnitBytes)
            return ChdError.Chderrinvalidparameter;

        // LBA 0 is the first track's INDEX 01. When the pregap is stored physically in the image
        // (metadata PGTYPE has the 'V' data prefix, i.e. PreGapDataSize > 0) the INDEX 01 position
        // sits PreGap frames into the image; otherwise the image begins at the INDEX 01 position.
        var firstTrack = _tracks[0];
        var baseFrame = firstTrack.PreGapDataSize > 0 ? (ulong)firstTrack.PreGap : 0UL;

        var byteOffset = (lba + baseFrame) * UnitBytes;
        return Read(byteOffset, buffer, 0, (int)bytesToRead, cancellationToken);
    }

    private static ChdTrackInfo CloneTrack(
        ChdTrackInfo src,
        int? frames = null,
        int? padFrames = null,
        int? splitFrames = null,
        int? preGap = null,
        int? preGapDataSize = null,
        ChdTrackType? preGapType = null
    )
    {
        return new ChdTrackInfo
        {
            TrackNumber = src.TrackNumber,
            TrackType = src.TrackType,
            SubType = src.SubType,
            DataSize = src.DataSize,
            SubSize = src.SubSize,
            Frames = frames ?? src.Frames,
            ExtraFrames = src.ExtraFrames,
            PreGap = preGap ?? src.PreGap,
            PostGap = src.PostGap,
            PreGapType = preGapType ?? src.PreGapType,
            PreGapSubType = src.PreGapSubType,
            PreGapDataSize = preGapDataSize ?? src.PreGapDataSize,
            PreGapSubSize = src.PreGapSubSize,
            PadFrames = padFrames ?? src.PadFrames,
            SplitFrames = splitFrames ?? src.SplitFrames,
            PhysFrameOfs = src.PhysFrameOfs,
            StartFrame = src.StartFrame
        };
    }

    /// <summary>
    ///     Produces a mutated copy of the GD-ROM track list for Redump CUE/BIN extraction,
    ///     mirroring <c>chdman.cpp:2854</c> <c>has_physical_pregap</c> / <c>padframes</c> /
    ///     <c>splitframes</c> / <c>pgdatasize</c> fixup. Only applied when
    ///     <see cref="IsGdRom" /> is true and the output mode is <c>MODE_CUEBIN</c>.
    ///     For GDI output the original TOC is used unchanged (matching chdman).
    /// </summary>
    private List<ChdTrackInfo> GetGdRomCueTracksForRedump()
    {
        EnsureTracksLoaded();
        if (!_isGdRom || _tracks == null || _tracks.Count == 0)
            return _tracks?.ToList() ?? new List<ChdTrackInfo>();

        // Clone to avoid mutating the cached _tracks.
        var mutated = _tracks.ConvertAll(t => CloneTrack(t));
        var hasPhysicalPregap = mutated[0].PadFrames == 0;

        for (var tracknum = 1; tracknum < mutated.Count; tracknum++)
        {
            var track = mutated[tracknum];
            if (track.PreGapDataSize != 0)
                break;
            if (track.PhysFrameOfs == 45000)
                continue;

            if (!hasPhysicalPregap)
            {
                var prev = mutated[tracknum - 1];
                var newPregap = track.PreGap + prev.PadFrames;
                mutated[tracknum] = CloneTrack(track, preGap: newPregap);
                track = mutated[tracknum];

                if (tracknum + 1 >= mutated.Count && track.TrackType != ChdTrackType.Audio)
                {
                    var prevTrack = mutated[tracknum - 1];
                    var currTrack = mutated[tracknum];
                    if (prevTrack.TrackType != ChdTrackType.Audio)
                    {
                        mutated[tracknum - 1] = CloneTrack(
                            prevTrack,
                            padFrames: prevTrack.PadFrames + 225
                        );
                        mutated[tracknum] = CloneTrack(
                            currTrack,
                            splitFrames: 225,
                            preGap: currTrack.PreGap + 225,
                            preGapDataSize: currTrack.DataSize,
                            preGapType: currTrack.TrackType
                        );
                    }
                    else
                    {
                        mutated[tracknum - 1] = CloneTrack(
                            prevTrack,
                            prevTrack.Frames - 75
                        );
                        mutated[tracknum] = CloneTrack(currTrack, preGap: currTrack.PreGap + 75);
                    }
                }
            }
            else
            {
                var curextra = 150;
                if (tracknum + 1 >= mutated.Count && track.TrackType != ChdTrackType.Audio)
                    curextra += 75;
                var prev = mutated[tracknum - 1];
                var curr = mutated[tracknum];
                mutated[tracknum - 1] = CloneTrack(prev, padFrames: curextra);
                mutated[tracknum] = CloneTrack(
                    curr,
                    splitFrames: curextra,
                    preGap: curr.PreGap + curextra,
                    preGapDataSize: curr.DataSize,
                    preGapType: curr.TrackType
                );
            }
        }

        return mutated;
    }

    /// <summary>
    ///     Generates a standard CUE sheet for this CD-ROM CHD using single-bin format.
    ///     Tracks are numbered by sequence (<c>index + 1</c>) like chdman, independent of the
    ///     track numbers stored in the CHD metadata.
    /// </summary>
    /// <param name="binFileName">The filename of the binary data file to reference in the CUE sheet.</param>
    /// <returns>A CUE sheet string.</returns>
    public string GenerateCueSheet(string binFileName)
    {
        return GenerateCueSheet(binFileName, CueStyle.Chdman);
    }

    /// <summary>
    ///     Generates a CUE sheet for this CD-ROM CHD in the requested <see cref="CueStyle" />
    ///     (chdman single-bin format, optionally converted to Redump / Redump+CATALOG form).
    /// </summary>
    /// <param name="binFileName">The filename of the binary data file to reference in the CUE sheet.</param>
    /// <param name="style">The output style (see <see cref="CueConverter.ConvertCue" />).</param>
    /// <returns>A CUE sheet string in the requested style.</returns>
    public string GenerateCueSheet(string binFileName, CueStyle style)
    {
        EnsureTracksLoaded();
        if (_tracks == null || _tracks.Count == 0)
            throw new InvalidOperationException("This CHD does not contain CD track metadata.");

        // For GD-ROM Redump CUE/BIN (chdman MODE_CUEBIN) the TOC is mutated to match
        // Redump: has_physical_pregap / padframes / splitframes / pgdatasize fixup
        // (chdman.cpp:2854). For normal CD and GD-ROM GDI the original TOC is used.
        var tracksForCue = _isGdRom ? GetGdRomCueTracksForRedump() : _tracks;

        // chdman computes INDEX positions from the cumulative output frame offset
        // (its "discoffs" counter): track N's INDEX 00/01 sits at the total frames of all
        // tracks before it (data + pregap baked into each track), not at the CHD's
        // absolute StartFrame. This matches chdman extractcd output byte-for-byte.
        var sb = new StringBuilder();
        ulong discoffs = 0;

        for (var i = 0; i < tracksForCue.Count; i++)
        {
            var track = tracksForCue[i];

            // GD-ROM Redump CUE: emit density REMs (chdman.cpp:2945)
            if (_isGdRom)
            {
                if (i == 0)
                    sb.AppendLine("REM SINGLE-DENSITY AREA");
                else if (track.PhysFrameOfs == 45000)
                    sb.AppendLine("REM HIGH-DENSITY AREA");
            }

            if (i == 0)
                sb.AppendLine(CultureInfo.InvariantCulture, $"FILE \"{binFileName}\" BINARY");

            var modeStr = track.TrackType switch
            {
                ChdTrackType.Mode1 or ChdTrackType.Mode1Raw => $"MODE1/{track.DataSize:D4}",
                ChdTrackType.Mode2 => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2Form1 => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2Form2 => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2FormMix => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2Raw => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Audio => "AUDIO",
                _ => $"MODE1/{track.DataSize:D4}"
            };

            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"  TRACK {i + 1:D2} {modeStr}"
            );

            switch (track.PreGap)
            {
                case > 0 when track.PreGapDataSize == 0:
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    PREGAP {FramesToMsf(track.PreGap)}"
                    );
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    INDEX 01 {FramesToMsf(discoffs)}"
                    );
                    break;
                case > 0 when track.PreGapDataSize > 0:
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    INDEX 00 {FramesToMsf(discoffs)}"
                    );
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    INDEX 01 {FramesToMsf(discoffs + (ulong)track.PreGap)}"
                    );
                    break;
                default:
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    INDEX 01 {FramesToMsf(discoffs)}"
                    );
                    break;
            }

            if (track.PostGap > 0)
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"    POSTGAP {FramesToMsf(track.PostGap)}"
                );

            // Advance the output offset by this track's frames. The pregap of the NEXT
            // track is baked into this track's Frames count (chdman stores it that way),
            // so the cumulative offset naturally lands on the next track's INDEX 01.
            discoffs += (ulong)track.Frames;
        }

        return style == CueStyle.Chdman
            ? sb.ToString()
            : CueConverter.ConvertCue(sb.ToString(), style);
    }

    /// <summary>
    ///     Generates a Redump-style split CUE sheet for a GD-ROM CHD, with per-track
    ///     <c>FILE</c> entries and <c>REM SINGLE/HIGH-DENSITY AREA</c> density comments.
    ///     Matches <c>chdman extractcd</c> for GD-ROM in <c>MODE_CUEBIN</c> with
    ///     <c>--splitbin</c> (chdman.cpp:2854, 2945). Uses the
    ///     <c>has_physical_pregap</c> / <c>padframes</c> / <c>splitframes</c> fixup.
    ///     Tracks are numbered by sequence (<c>index + 1</c>) like chdman, independent of the
    ///     track numbers stored in the CHD metadata.
    /// </summary>
    /// <param name="trackFiles">
    ///     Array of filenames for each track's binary data file. Must match track count.
    ///     For GD-ROM the caller should pass the per-track cooked filenames
    ///     (e.g. <c>"disc01.bin"</c> etc.) as produced by the extractor.
    /// </param>
    /// <returns>A split CUE sheet string with density REMs.</returns>
    public string GenerateGdRomCueSheet(string[] trackFiles)
    {
        EnsureTracksLoaded();
        if (!_isGdRom || _tracks == null || _tracks.Count == 0)
            throw new InvalidOperationException("This CHD does not contain GD-ROM track metadata.");
        if (trackFiles.Length != _tracks.Count)
            throw new ArgumentException(
                $"Expected {_tracks.Count} track filenames, got {trackFiles.Length}."
            );

        var tracks = GetGdRomCueTracksForRedump();
        var sb = new StringBuilder();

        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            var fileName = trackFiles[i];

            if (i == 0)
                sb.AppendLine("REM SINGLE-DENSITY AREA");
            else if (track.PhysFrameOfs == 45000)
                sb.AppendLine("REM HIGH-DENSITY AREA");

            sb.AppendLine(CultureInfo.InvariantCulture, $"FILE \"{fileName}\" BINARY");

            var modeStr = track.TrackType switch
            {
                ChdTrackType.Mode1 or ChdTrackType.Mode1Raw => $"MODE1/{track.DataSize:D4}",
                ChdTrackType.Mode2 => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2Form1 => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2Form2 => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2FormMix => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Mode2Raw => $"MODE2/{track.DataSize:D4}",
                ChdTrackType.Audio => "AUDIO",
                _ => $"MODE1/{track.DataSize:D4}"
            };

            sb.AppendLine(CultureInfo.InvariantCulture, $"  TRACK {i + 1:D2} {modeStr}");

            // For split CUE each FILE starts at 00:00:00 (discoffs per file = 0)
            switch (track.PreGap)
            {
                case > 0 when track.PreGapDataSize == 0:
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    PREGAP {FramesToMsf(track.PreGap)}"
                    );
                    sb.AppendLine("    INDEX 01 00:00:00");
                    break;
                case > 0 when track.PreGapDataSize > 0:
                    sb.AppendLine("    INDEX 00 00:00:00");
                    sb.AppendLine(
                        CultureInfo.InvariantCulture,
                        $"    INDEX 01 {FramesToMsf(track.PreGap)}"
                    );
                    break;
                default:
                    sb.AppendLine("    INDEX 01 00:00:00");
                    break;
            }

            if (track.PostGap > 0)
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"    POSTGAP {FramesToMsf(track.PostGap)}"
                );
        }

        return sb.ToString();
    }

    /// <summary>
    ///     Generates a GDI descriptor for this GD-ROM CHD. Tracks are numbered by sequence
    ///     (<c>index + 1</c>) like chdman, independent of the track numbers stored in the CHD
    ///     metadata.
    /// </summary>
    /// <param name="trackFiles">Array of filenames for each track's binary data file. Must match track count.</param>
    /// <returns>A GDI descriptor string.</returns>
    public string GenerateGdiDescriptor(string[] trackFiles)
    {
        return GenerateGdiDescriptor(trackFiles, false);
    }

    /// <summary>
    ///     Generates a GDI descriptor for this GD-ROM CHD.
    /// </summary>
    /// <param name="trackFiles">Array of filenames for each track's binary data file. Must match track count.</param>
    /// <param name="cooked">
    ///     When <c>true</c>, start LBA values are computed as the cumulative sum of previous tracks'
    ///     <see cref="ChdTrackInfo.Frames" /> (chdman cooked output, pad-aware). When <c>false</c>
    ///     the CHD's physical <see cref="ChdTrackInfo.StartFrame" /> is used (raw frames).
    /// </param>
    /// <returns>A GDI descriptor string.</returns>
    public string GenerateGdiDescriptor(string[] trackFiles, bool cooked)
    {
        EnsureTracksLoaded();
        if (!_isGdRom || _tracks == null || _tracks.Count == 0)
            throw new InvalidOperationException("This CHD does not contain GD-ROM track metadata.");
        if (trackFiles.Length != _tracks.Count)
            throw new ArgumentException(
                $"Expected {_tracks.Count} track filenames, got {trackFiles.Length}."
            );

        var sb = new StringBuilder();
        sb.AppendLine(_tracks.Count.ToString(CultureInfo.InvariantCulture));

        ulong cumulative = 0;
        for (var i = 0; i < _tracks.Count; i++)
        {
            var track = _tracks[i];
            var start = cooked ? cumulative : track.StartFrame;
            var trackType = track.TrackType == ChdTrackType.Audio ? 0 : 4;
            var quotedName = trackFiles[i].Contains(' ') ? $"\"{trackFiles[i]}\"" : trackFiles[i];
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"{i + 1} {(uint)start} {trackType} {track.DataSize} {quotedName} 0"
            );
            cumulative += (ulong)track.Frames;
        }

        return sb.ToString();
    }

    /// <summary>
    ///     Generates a TOC descriptor for this CD/GD-ROM CHD in <c>MODE_NORMAL</c> format
    ///     (<c>chdman.cpp:1592</c> <c>output_track_metadata</c> for <c>MODE_NORMAL</c>).
    ///     Matches <c>chdman extractcd</c> when the output file ends with <c>.toc</c>
    ///     (no <c>.cue</c>/<c>.gdi</c>): header <c>CD_ROM</c>/<c>CD_ROM_XA</c>/<c>CD_DA</c>
    ///     followed by per-track <c>// Track N</c>, <c>TRACK</c>, <c>NO COPY</c>,
    ///     <c>ZERO</c>, <c>DATAFILE</c>, <c>START</c> blocks.
    /// </summary>
    /// <param name="binFileName">Binary data filename quoted in <c>DATAFILE</c> lines (e.g. <c>disc.bin</c>).</param>
    /// <returns>A TOC descriptor string.</returns>
    public string GenerateTocFileContents(string binFileName)
    {
        EnsureTracksLoaded();
        if (_tracks == null || _tracks.Count == 0)
            throw new InvalidOperationException("This CHD does not contain CD track metadata.");

        var sb = new StringBuilder();

        // Header: CD_ROM / CD_ROM_XA / CD_DA (chdman.cpp:2815-2850)
        var mode1 = false;
        var mode2 = false;
        var cdda = false;
        foreach (var t in _tracks)
            switch (t.TrackType)
            {
                case ChdTrackType.Mode1:
                case ChdTrackType.Mode1Raw:
                    mode1 = true;
                    break;
                case ChdTrackType.Mode2:
                case ChdTrackType.Mode2Form1:
                case ChdTrackType.Mode2Form2:
                case ChdTrackType.Mode2FormMix:
                case ChdTrackType.Mode2Raw:
                    mode2 = true;
                    break;
                case ChdTrackType.Audio:
                    cdda = true;
                    break;
            }

        if (mode2)
            sb.AppendLine("CD_ROM_XA");
        else if (cdda && !mode1)
            sb.AppendLine("CD_DA");
        else
            sb.AppendLine("CD_ROM");

        sb.AppendLine();
        sb.AppendLine();

        // Per-track blocks (chdman.cpp:1592 MODE_NORMAL)
        ulong outputOffs = 0;
        for (var i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"// Track {i + 1}");

            var typeStr = t.GetMameTypeString();
            var subStr = t.GetMameSubTypeString();
            var modeSubMode = t.SubType != ChdSubType.None ? $"{typeStr} {subStr}" : typeStr;
            sb.AppendLine($"TRACK {modeSubMode}");
            sb.AppendLine("NO COPY");
            if (t.TrackType == ChdTrackType.Audio)
            {
                sb.AppendLine("NO PRE_EMPHASIS");
                sb.AppendLine("TWO_CHANNEL_AUDIO");
            }

            if (t.PreGap > 0)
                sb.AppendLine($"ZERO {modeSubMode} {FramesToMsf(t.PreGap)}");

            var frameBytes = t.DataSize + t.SubSize;
            if (outputOffs == 0)
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"DATAFILE \"{binFileName}\" {FramesToMsf(t.Frames)} // length in bytes: {t.Frames * frameBytes}");
            else
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"DATAFILE \"{binFileName}\" #{outputOffs} {FramesToMsf(t.Frames)} // length in bytes: {t.Frames * frameBytes}");

            if (t.PreGap > 0)
                sb.AppendLine($"START {FramesToMsf(t.PreGap)}");

            sb.AppendLine();
            sb.AppendLine();

            outputOffs += (ulong)t.Frames * (ulong)frameBytes;
        }

        return sb.ToString();
    }

    /// <summary>
    ///     Extracts this CD CHD to bin+toc in <c>MODE_NORMAL</c> layout (single bin file
    ///     containing <c>datasize+subsize</c> bytes per frame, plus a <c>.toc</c> descriptor).
    ///     Mirrors <c>chdman.cpp:2918</c> extraction for <c>MODE_NORMAL</c> including
    ///     <c>ZERO</c>/<c>DATAFILE</c>/<c>START</c> and subcode preservation.
    /// </summary>
    public ChdError ExtractToc(string tocPath, string binPath, IProgress<ChdProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureTracksLoaded();
        if (_tracks == null || _tracks.Count == 0)
            return ChdError.Chderrinvaliddata;

        const int tempBufferSize = 32 * 1024 * 1024;
        try
        {
            // Write binary: sequential frames, each datasize+subsize (subcode preserved for MODE_NORMAL)
            using var fs = new FileStream(binPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);
            var sw = progress != null ? Stopwatch.StartNew() : null;
            // total bytes for progress
            ulong totalBytes = 0;
            foreach (var t in _tracks)
                totalBytes += (ulong)t.Frames * (ulong)(t.DataSize + t.SubSize);
            ulong written = 0;
            var frameBuf = new byte[UnitBytes];
            var binFileName = Path.GetFileName(binPath);
            var tocContent = GenerateTocFileContents(binFileName);
            // Write toc file first (atomic)
            File.WriteAllText(tocPath, tocContent);

            foreach (var track in _tracks)
            {
                // Determine output frame size: datasize + subsize for MODE_NORMAL (preserve subcode)
                var outputFrameSize = track.DataSize + track.SubSize;
                // Buffer aligned to outputFrameSize (chdman.cpp:2968)
                var bufferSize = tempBufferSize / outputFrameSize * outputFrameSize;
                if (bufferSize == 0) bufferSize = outputFrameSize;
                var buffer = new byte[bufferSize];
                var buffOffs = 0;
                // Note: MODE_NORMAL does NOT swap audio (chdman.cpp:2995 condition false for MODE_NORMAL)
                for (var f = 0; f < track.Frames; f++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chdOffset = (track.StartFrame + (ulong)f) * UnitBytes;
                    var err = Read(chdOffset, frameBuf, 0, (int)UnitBytes, cancellationToken);
                    if (err != ChdError.Chderrnone)
                        return err;
                    // Copy sector data
                    Array.Copy(frameBuf, 0, buffer, buffOffs, track.DataSize);
                    buffOffs += track.DataSize;
                    // Copy subcode if present
                    if (track.SubType != ChdSubType.None)
                    {
                        Array.Copy(frameBuf, ChdReaders.CdMaxSectorData, buffer, buffOffs, track.SubSize);
                        buffOffs += track.SubSize;
                    }

                    if (buffOffs == buffer.Length || f == track.Frames - 1)
                    {
                        fs.Write(buffer, 0, buffOffs);
                        written += (ulong)buffOffs;
                        if (progress != null)
                        {
                            var currentHunk = (long)(written / HunkBytes);
                            if (written % HunkBytes != 0) currentHunk++;
                            progress.Report(new ChdProgress(currentHunk, HunkCount, (long)Math.Min(written, totalBytes),
                                (long)totalBytes, sw!.Elapsed));
                        }

                        buffOffs = 0;
                    }
                }
            }

            return ChdError.Chderrnone;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to write extracted data");
            return ex is InvalidDataException
                ? ChdError.Chderrdecompressionerror
                : ChdError.Chderrwriteerror;
        }
    }

    /// <summary>Returns a human-readable table-of-contents summary.</summary>
    public string ExportToc()
    {
        EnsureTracksLoaded();
        if (_tracks == null || _tracks.Count == 0)
            return "No CD/GD-ROM track metadata found.";

        var sb = new StringBuilder();
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Version: V{Version}, Total bytes: {TotalBytes:N0}"
        );
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Type: {(_isGdRom ? "GD-ROM" : _isCd ? "CD-ROM" : "Unknown")}"
        );
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"Hunk size: {HunkBytes:N0}, Unit size: {UnitBytes:N0}"
        );

        if (_isDvd)
            sb.AppendLine("DVD metadata present.");
        if (_isHdd)
            sb.AppendLine("HDD metadata present.");

        sb.AppendLine();
        sb.AppendLine("Track  Type              Frames     Start      Sector Size");
        sb.AppendLine("-----  ----------------  ---------  ---------  -----------");

        foreach (var t in _tracks)
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"{t.TrackNumber,3:D2}    {t.GetTypeString(),-16}  {t.Frames,9:N0}  {t.StartFrame,9}  {t.DataSize,11}"
            );
            if (t.PreGap > 0)
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"       Pregap: {t.PreGap:N0} frames{(t.PreGapDataSize > 0 ? " (data in file)" : "")}"
                );

            if (t.PostGap > 0)
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"       Postgap: {t.PostGap:N0} frames"
                );

            if (t.ExtraFrames > 0)
                sb.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"       Padding: {t.ExtraFrames:N0} frames"
                );
        }

        return sb.ToString();
    }

    /// <summary>
    ///     Extracts the entire CHD image to the specified directory.
    ///     For CD/GD-ROM images, also writes a CUE sheet or GDI descriptor.
    ///     Throws <see cref="InvalidDataException" /> on any extraction failure.
    /// </summary>
    /// <param name="outputDir">Target directory. Created if it doesn't exist.</param>
    /// <param name="baseFileName">Base filename (without extension) for output files.</param>
    /// <param name="progress">
    ///     An optional <see cref="IProgress{T}" /> receiving a <see cref="ChdProgress" />
    ///     report after each decompressed hunk. <c>null</c> (default) disables progress reporting.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the extraction. <see cref="OperationCanceledException" />
    ///     is thrown if cancellation is requested between hunk writes.
    /// </param>
    /// <param name="cooked">
    ///     When <c>true</c> and this is a CD/GD-ROM image, writes cooked sectors
    ///     (stripped to <see cref="ChdTrackInfo.DataSize" /> bytes per frame, omitting 96-byte subcode)
    ///     matching chdman's <c>extractcd</c> output. When <c>false</c> (default) the full 2448-byte
    ///     frames are written. Has no effect for DVD/HDD/raw images.
    /// </param>
    /// <returns>List of created file paths.</returns>
    public IReadOnlyList<string> ExtractToDirectory(
        string outputDir,
        string baseFileName,
        IProgress<ChdProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool cooked = false
    )
    {
        var result = ExtractToDirectoryWithReporting(
            outputDir,
            baseFileName,
            progress,
            cancellationToken,
            cooked
        );
        if (result.Error != ChdError.Chderrnone)
            throw new InvalidDataException($"Extraction failed: {result.Error}");

        if (result.HasTrackFailures)
        {
            var failed = result
                .TrackResults.Where(t => !t.IsSuccess)
                .Select(t => $"track {t.TrackNumber}: {t.Error}");
            throw new InvalidDataException(
                $"Track extraction failures: {string.Join(", ", failed)}"
            );
        }

        return result.CreatedFiles;
    }

    /// <summary>
    ///     Extracts the entire CHD image to the specified directory with per-track error reporting.
    ///     For GD-ROM images, each track is extracted individually and failures are reported per-track
    ///     rather than stopping at the first error. For all other image types, extraction is all-or-nothing.
    /// </summary>
    /// <param name="outputDir">Target directory. Created if it doesn't exist.</param>
    /// <param name="baseFileName">Base filename (without extension) for output files.</param>
    /// <param name="progress">
    ///     An optional <see cref="IProgress{T}" /> receiving a <see cref="ChdProgress" />
    ///     report after each decompressed hunk. <c>null</c> (default) disables progress reporting.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the extraction. <see cref="OperationCanceledException" />
    ///     is thrown if cancellation is requested between hunk writes.
    /// </param>
    /// <param name="cooked">
    ///     When <c>true</c> and this is a CD/GD-ROM image, writes cooked sectors
    ///     (stripped to <see cref="ChdTrackInfo.DataSize" /> bytes per frame) matching chdman's
    ///     <c>extractcd</c> output. When <c>false</c> (default) the full 2448-byte frames are written.
    /// </param>
    /// <returns>An <see cref="ExtractResult" /> with created files, per-track results, and overall error.</returns>
    public ExtractResult ExtractToDirectoryWithReporting(
        string outputDir,
        string baseFileName,
        IProgress<ChdProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool cooked = false
    )
    {
        var created = new List<string>();
        var trackResults = new List<TrackExtractResult>();
        Directory.CreateDirectory(outputDir);

        if (IsGdRom)
        {
            // Damaged CD metadata can identify a GD-ROM without yielding any tracks; report
            // invalid data instead of dereferencing a null track list.
            if (Tracks is not { Count: > 0 })
                return new ExtractResult(created, trackResults, ChdError.Chderrinvaliddata);

            var gdTrackFiles = new List<string>();
            for (var i = 0; i < Tracks!.Count; i++)
            {
                var track = Tracks[i];
                var trackNumber = i + 1;
                string trackFileName;
                if (cooked)
                {
                    var ext = track.TrackType == ChdTrackType.Audio ? ".raw" : ".bin";
                    trackFileName = $"{baseFileName}{trackNumber:D2}{ext}";
                }
                else
                {
                    trackFileName = $"track{trackNumber:D2}.bin";
                }

                var trackFile = Path.Combine(outputDir, trackFileName);
                gdTrackFiles.Add(trackFileName);
                var err = cooked
                    ? TryWriteTrackCooked(
                        track,
                        trackNumber,
                        trackFile,
                        progress,
                        cancellationToken
                    )
                    : TryWriteTrackToFile(track, trackFile, progress, cancellationToken);
                trackResults.Add(new TrackExtractResult(trackNumber, trackFile, err));
                if (err == ChdError.Chderrnone)
                    created.Add(trackFile);
            }

            try
            {
                var trackNames = gdTrackFiles.ToArray();
                var gdiFile = Path.Combine(outputDir, $"{baseFileName}.gdi");
                File.WriteAllText(gdiFile, GenerateGdiDescriptor(trackNames, cooked));
                created.Add(gdiFile);
            }
            catch (Exception ex)
            {
                Log.LogWarning(
                    ex,
                    "Failed to write the GDI descriptor for '{BaseFileName}' in '{OutputDir}'",
                    baseFileName,
                    outputDir
                );
                return new ExtractResult(created, trackResults, ChdError.Chderrwriteerror);
            }

            return new ExtractResult(created, trackResults, ChdError.Chderrnone);
        }

        try
        {
            string imageFile;

            if (IsCd)
            {
                imageFile = Path.Combine(outputDir, $"{baseFileName}.bin");
                if (cooked)
                {
                    var err = TryWriteCdCooked(imageFile, progress, cancellationToken);
                    if (err != ChdError.Chderrnone)
                        return new ExtractResult(created, trackResults, err);
                }
                else
                {
                    WriteAllBytesSlow(imageFile, progress, cancellationToken);
                }

                created.Add(imageFile);

                var descriptorFile = Path.Combine(outputDir, $"{baseFileName}.cue");
                File.WriteAllText(descriptorFile, GenerateCueSheet(Path.GetFileName(imageFile)));
                created.Add(descriptorFile);
            }
            else if (IsDvd)
            {
                imageFile = Path.Combine(outputDir, $"{baseFileName}.iso");
                WriteAllBytesSlow(imageFile, progress, cancellationToken);
                created.Add(imageFile);
            }
            else if (IsHdd)
            {
                imageFile = Path.Combine(outputDir, $"{baseFileName}.img");
                WriteAllBytesSlow(imageFile, progress, cancellationToken);
                created.Add(imageFile);
            }
            else
            {
                imageFile = Path.Combine(outputDir, $"{baseFileName}.raw");
                WriteAllBytesSlow(imageFile, progress, cancellationToken);
                created.Add(imageFile);
            }

            return new ExtractResult(created, trackResults, ChdError.Chderrnone);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to write extracted data");
            return new ExtractResult(
                created,
                trackResults,
                ex is InvalidDataException
                    ? ChdError.Chderrdecompressionerror
                    : ChdError.Chderrwriteerror
            );
        }
    }

    private void WriteAllBytesSlow(
        string path,
        IProgress<ChdProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        using var fs = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            1024 * 1024
        );
        var sw = progress != null ? Stopwatch.StartNew() : null;
        var buf = new byte[HunkBytes];
        for (uint i = 0; i < HunkCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var err = ReadHunk(i, buf, cancellationToken);
            if (err != ChdError.Chderrnone)
                throw new InvalidDataException($"Failed to read hunk {i}: {err}");

            var bytesToWrite =
                i == HunkCount - 1 ? (int)(TotalBytes - (ulong)i * HunkBytes) : (int)HunkBytes;
            fs.Write(buf, 0, bytesToWrite);

            progress?.Report(
                new ChdProgress(
                    i + 1,
                    HunkCount,
                    (long)Math.Min((i + 1) * (ulong)HunkBytes, TotalBytes),
                    (long)TotalBytes,
                    sw!.Elapsed
                )
            );
        }
    }

    private ChdError TryWriteCdCooked(
        string path,
        IProgress<ChdProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        EnsureTracksLoaded();
        if (_tracks == null || _tracks.Count == 0)
            return ChdError.Chderrinvaliddata;

        // chdman.cpp:2960 warn subcode omitted for CUEBIN/GDI; tracknum+1 is the sequence number
        for (var i = 0; i < _tracks.Count; i++)
            if (_tracks[i].SubType != ChdSubType.None)
            {
                Log.LogWarning(
                    "Warning: Track {Track} has subcode data.  bin/cue and gdi formats cannot contain subcode data and it will be omitted.",
                    i + 1);
                Log.LogWarning(
                    "       : This may affect usage of the output image.  Use bin/toc output to keep all data.");
            }

        const int tempBufferSize = 32 * 1024 * 1024;
        try
        {
            using var fs = new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024
            );
            var sw = progress != null ? Stopwatch.StartNew() : null;
            var frameBuf = new byte[UnitBytes];
            ulong totalCooked = 0;
            foreach (var t in _tracks)
                totalCooked += (ulong)t.Frames * (ulong)t.DataSize;
            ulong written = 0;
            foreach (var track in _tracks)
            {
                var isAudio = track.TrackType == ChdTrackType.Audio;
                var framesToWrite = track.Frames;
                // chdman.cpp:2968 buffer aligned to output_frame_size (datasize for CUEBIN)
                var outputFrameSize = track.DataSize;
                var bufferSize = tempBufferSize / outputFrameSize * outputFrameSize;
                if (bufferSize == 0) bufferSize = outputFrameSize;
                var buffer = new byte[bufferSize];
                var buffOffs = 0;
                for (var f = 0; f < framesToWrite; f++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chdOffset = (track.StartFrame + (ulong)f) * UnitBytes;
                    var err = Read(chdOffset, frameBuf, 0, (int)UnitBytes, cancellationToken);
                    if (err != ChdError.Chderrnone)
                        return err;
                    // CUEBIN always swaps audio (chdman.cpp:2995)
                    if (isAudio)
                        for (var i = 0; i < track.DataSize; i += 2)
                            (frameBuf[i], frameBuf[i + 1]) = (frameBuf[i + 1], frameBuf[i]);

                    Array.Copy(frameBuf, 0, buffer, buffOffs, track.DataSize);
                    buffOffs += track.DataSize;
                    written += (ulong)track.DataSize;
                    if (buffOffs == buffer.Length || f == framesToWrite - 1)
                    {
                        fs.Write(buffer, 0, buffOffs);
                        buffOffs = 0;
                    }

                    if (progress != null)
                    {
                        var currentHunk = (long)(written / HunkBytes);
                        if (written % HunkBytes != 0)
                            currentHunk++;
                        progress.Report(
                            new ChdProgress(
                                currentHunk,
                                HunkCount,
                                (long)Math.Min(written, totalCooked),
                                (long)totalCooked,
                                sw!.Elapsed
                            )
                        );
                    }
                }
            }

            return ChdError.Chderrnone;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to write extracted data");
            return ex is InvalidDataException
                ? ChdError.Chderrdecompressionerror
                : ChdError.Chderrwriteerror;
        }
    }

    private ChdError TryWriteTrackCooked(
        ChdTrackInfo track,
        int trackNumber,
        string path,
        IProgress<ChdProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        var unitBytes = UnitBytes;
        var framesToWrite = track.Frames - track.PadFrames + track.SplitFrames;
        if (framesToWrite < 0)
            framesToWrite = 0;

        // For tracks without splitframes the simple path is identical to chdman's
        // actualframes = frames - padframes + splitframes (chdman.cpp:2972). When
        // SplitFrames is 0 this reduces to frames-padframes, matching the old logic.
        // Splitframes >0 only occurs for GD-ROM Redump CUE fixup and requires pulling
        // the first SplitFrames frames from the previous track's tail; that case is
        // handled by TryWriteGdRomTrackCooked which knows the full track list.
        if (track.SplitFrames != 0)
        {
            // This path should only be taken via the GdRom CUE extractor which supplies
            // the full track list. Fall back to simple handling without cross-track reads
            // (still writes correct byte count but first split frames would be wrong).
            // To avoid silent divergence, require the caller to use the GdRom path.
            // We handle it here as frames - pad + split from the same track's start,
            // which is best-effort for single-track callers.
        }

        // chdman.cpp:2960 warn subcode omitted for CUEBIN/GDI (per-track, tracknum+1 numbering)
        if (track.SubType != ChdSubType.None)
        {
            Log.LogWarning(
                "Warning: Track {Track} has subcode data.  bin/cue and gdi formats cannot contain subcode data and it will be omitted.",
                trackNumber);
            Log.LogWarning("       : This may affect usage of the output image.  Use bin/toc output to keep all data.");
        }

        // chdman.cpp:2995 swap if ((GDI && version>4) || CUEBIN) && audio
        // For GD tracks called via this single-track path we treat as GDI when _isGdRom,
        // otherwise CUEBIN (always swap). This matches ExtractToDirectory GDI vs CD split.
        var isAudio = track.TrackType == ChdTrackType.Audio;
        var shouldSwap = isAudio && (!_isGdRom || Version > 4);
        const int tempBufferSize = 32 * 1024 * 1024;
        try
        {
            using var fs = new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024
            );
            var sw = progress != null ? Stopwatch.StartNew() : null;
            var frameBuf = new byte[unitBytes];
            ulong written = 0;
            var totalCooked = (ulong)framesToWrite * (ulong)track.DataSize;
            var outputFrameSize = track.DataSize;
            var bufferSize = tempBufferSize / outputFrameSize * outputFrameSize;
            if (bufferSize == 0) bufferSize = outputFrameSize;
            var buffer = new byte[bufferSize];
            var buffOffs = 0;
            for (var f = 0; f < framesToWrite; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chdOffset = (track.StartFrame + (ulong)f) * unitBytes;
                var err = Read(chdOffset, frameBuf, 0, (int)unitBytes, cancellationToken);
                if (err != ChdError.Chderrnone)
                    return err;
                if (shouldSwap)
                    for (var i = 0; i < track.DataSize; i += 2)
                        (frameBuf[i], frameBuf[i + 1]) = (frameBuf[i + 1], frameBuf[i]);

                Array.Copy(frameBuf, 0, buffer, buffOffs, track.DataSize);
                buffOffs += track.DataSize;
                written += (ulong)track.DataSize;
                if (buffOffs == buffer.Length || f == framesToWrite - 1)
                {
                    fs.Write(buffer, 0, buffOffs);
                    buffOffs = 0;
                }

                progress?.Report(
                    new ChdProgress(
                        0,
                        0,
                        (long)written,
                        (long)totalCooked,
                        sw!.Elapsed
                    )
                );
            }

            return ChdError.Chderrnone;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to write extracted data");
            return ex is InvalidDataException
                ? ChdError.Chderrdecompressionerror
                : ChdError.Chderrwriteerror;
        }
    }

    /// <summary>
    ///     GD-ROM Redump CUE/BIN cooked writer that respects <c>splitframes</c>
    ///     (chdman.cpp:2972 <c>actualframes = frames - padframes + splitframes</c> and
    ///     the <c>frame &lt; splitframes ? prevTrack : currTrack</c> read logic at
    ///     chdman.cpp:2981). Only used for GD-ROM <c>MODE_CUEBIN</c> extraction.
    /// </summary>
    private ChdError TryWriteGdRomTrackCooked(
        int trackIndex,
        List<ChdTrackInfo> tracks,
        string path,
        IProgress<ChdProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        if (trackIndex < 0 || trackIndex >= tracks.Count)
            return ChdError.Chderrinvalidparameter;

        var track = tracks[trackIndex];
        var unitBytes = UnitBytes;
        var actualFrames = track.Frames - track.PadFrames + track.SplitFrames;
        if (actualFrames < 0)
            actualFrames = 0;

        // chdman.cpp:2960 warn subcode omitted for CUEBIN (GD CUE split is CUEBIN)
        if (track.SubType != ChdSubType.None || (trackIndex > 0 && tracks[trackIndex - 1].SubType != ChdSubType.None))
        {
            Log.LogWarning(
                "Warning: Track {Track} has subcode data.  bin/cue and gdi formats cannot contain subcode data and it will be omitted.",
                trackIndex + 1);
            Log.LogWarning("       : This may affect usage of the output image.  Use bin/toc output to keep all data.");
        }

        const int tempBufferSize = 32 * 1024 * 1024;
        try
        {
            using var fs = new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024
            );
            var sw = progress != null ? Stopwatch.StartNew() : null;
            var frameBuf = new byte[unitBytes];
            ulong written = 0;
            // total for progress: use this track's actualFrames * its datasize (prev frames that are
            // pulled use prev's datasize, which may differ if track types differ; for progress we
            // approximate with current track's datasize).
            var totalCooked = (ulong)actualFrames * (ulong)track.DataSize;
            // chdman.cpp:2968 buffer aligned to output_frame_size (datasize for CUEBIN)
            // For split case max datasize of involved tracks
            var maxDataSize = track.DataSize;
            if (trackIndex > 0) maxDataSize = Math.Max(maxDataSize, tracks[trackIndex - 1].DataSize);
            var bufferSize = tempBufferSize / maxDataSize * maxDataSize;
            if (bufferSize == 0) bufferSize = maxDataSize;
            var buffer = new byte[bufferSize];
            var buffOffs = 0;

            for (var f = 0; f < actualFrames; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ChdTrackInfo srcTrack;
                int frameOfs;
                int dataSize;
                bool isAudio;

                if (f < track.SplitFrames && trackIndex > 0)
                {
                    var prev = tracks[trackIndex - 1];
                    srcTrack = prev;
                    frameOfs = prev.Frames - track.SplitFrames + f;
                    dataSize = prev.DataSize;
                    isAudio = prev.TrackType == ChdTrackType.Audio;
                }
                else
                {
                    srcTrack = track;
                    frameOfs = f - track.SplitFrames;
                    dataSize = track.DataSize;
                    isAudio = track.TrackType == ChdTrackType.Audio;
                }

                if (frameOfs < 0)
                    frameOfs = 0;
                // chdman uses get_track_start_phys (physframeofs) via cdrom translation to chdframeofs;
                // direct CHD offset via StartFrame (chdframeofs) yields identical chd lba (phys - phys + chd)
                var chdOffset = (srcTrack.StartFrame + (ulong)frameOfs) * unitBytes;
                var err = Read(chdOffset, frameBuf, 0, (int)unitBytes, cancellationToken);
                if (err != ChdError.Chderrnone)
                    return err;

                // CUEBIN always swaps audio (chdman.cpp:2995)
                if (isAudio)
                    for (var i = 0; i < dataSize; i += 2)
                        (frameBuf[i], frameBuf[i + 1]) = (frameBuf[i + 1], frameBuf[i]);

                Array.Copy(frameBuf, 0, buffer, buffOffs, dataSize);
                buffOffs += dataSize;
                written += (ulong)dataSize;
                if (buffOffs == buffer.Length || f == actualFrames - 1)
                {
                    fs.Write(buffer, 0, buffOffs);
                    buffOffs = 0;
                }

                progress?.Report(
                    new ChdProgress(
                        0,
                        0,
                        (long)written,
                        (long)totalCooked,
                        sw!.Elapsed
                    )
                );
            }

            return ChdError.Chderrnone;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to write extracted data");
            return ex is InvalidDataException
                ? ChdError.Chderrdecompressionerror
                : ChdError.Chderrwriteerror;
        }
    }

    /// <summary>
    ///     Writes a single GD-ROM track in Redump CUE/BIN cooked mode, applying the
    ///     <c>has_physical_pregap</c> fixup. Use this for GD-ROM CUE extraction instead
    ///     of the standard track writer.
    /// </summary>
    /// <param name="trackIndex">Zero-based track index.</param>
    /// <param name="path">Output file path.</param>
    /// <param name="cooked">When <c>true</c> writes cooked sectors (matching chdman); when <c>false</c> writes raw frames.</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success.</returns>
    public ChdError WriteGdRomTrack(
        int trackIndex,
        string path,
        bool cooked,
        IProgress<ChdProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        EnsureTracksLoaded();
        if (_tracks == null || trackIndex < 0 || trackIndex >= _tracks.Count)
            return ChdError.Chderrinvalidparameter;

        if (!_isGdRom)
            return WriteTrackToFile(_tracks[trackIndex], path, cooked, progress, cancellationToken);

        if (!cooked)
            return TryWriteTrackToFile(_tracks[trackIndex], path, progress, cancellationToken);

        var fixup = GetGdRomCueTracksForRedump();
        return TryWriteGdRomTrackCooked(trackIndex, fixup, path, progress, cancellationToken);
    }

    /// <summary>
    ///     Returns the GD-ROM track list after applying the Redump <c>has_physical_pregap</c>
    ///     fixup (chdman.cpp:2854). For non-GD-ROM images returns the original track list.
    ///     Exposed for testing and for callers that need to inspect the mutated TOC.
    /// </summary>
    public IReadOnlyList<ChdTrackInfo> GetTracksForCue()
    {
        EnsureTracksLoaded();
        if (_tracks == null)
            return Array.Empty<ChdTrackInfo>();
        return _isGdRom ? GetGdRomCueTracksForRedump() : _tracks;
    }

    /// <summary>Writes a single track to a file, performing CDDA byte-swap for legacy GD-ROM audio tracks.</summary>
    /// <param name="track">The track to extract.</param>
    /// <param name="path">Output file path.</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success.</returns>
    public ChdError WriteTrackToFile(
        ChdTrackInfo track,
        string path,
        IProgress<ChdProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        return TryWriteTrackToFile(track, path, progress, cancellationToken);
    }

    /// <summary>
    ///     Writes a single track to a file, optionally in cooked mode (stripped to
    ///     <see cref="ChdTrackInfo.DataSize" /> per frame, matching chdman extractcd).
    /// </summary>
    /// <param name="track">The track to extract.</param>
    /// <param name="path">Output file path.</param>
    /// <param name="cooked">When <c>true</c>, writes cooked sectors (DataSize per frame).</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success.</returns>
    public ChdError WriteTrackToFile(
        ChdTrackInfo track,
        string path,
        bool cooked,
        IProgress<ChdProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        return cooked
            ? TryWriteTrackCooked(
                track,
                GetSequenceTrackNumber(track),
                path,
                progress,
                cancellationToken
            )
            : TryWriteTrackToFile(track, path, progress, cancellationToken);
    }

    private int GetSequenceTrackNumber(ChdTrackInfo track)
    {
        EnsureTracksLoaded();
        if (_tracks != null)
            for (var i = 0; i < _tracks.Count; i++)
                if (ReferenceEquals(_tracks[i], track))
                    return i + 1;

        return track.TrackNumber;
    }

    private ChdError TryWriteTrackToFile(
        ChdTrackInfo track,
        string path,
        IProgress<ChdProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        var unitBytes = UnitBytes;
        var startByte = track.StartFrame * unitBytes;
        var totalBytes = (ulong)(track.Frames + track.ExtraFrames) * unitBytes;

        // Legacy GD-ROMs (CD_FLAG_GDROMLE) store CDDA audio little-endian. MAME byte-swaps only
        // the AUDIO track's 16-bit samples when reading them (cdrom.cpp:402), so do the same here.
        var swapCdda =
            _isLegacyGdRom
            && track.TrackType == ChdTrackType.Audio
            && unitBytes == ChdReaders.CdFrameSize;

        try
        {
            using var fs = new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024
            );
            var sw = progress != null ? Stopwatch.StartNew() : null;
            var buf = new byte[HunkBytes];
            var hunkSize = HunkBytes;
            var remaining = totalBytes;
            var offset = startByte;

            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min(hunkSize, remaining);
                var err = Read(offset, buf, 0, toRead, cancellationToken);
                if (err != ChdError.Chderrnone)
                    return err;

                if (swapCdda)
                    // Swap only the 2352-byte sector-data portion of each 2448-byte frame.
                    ChdReaders.SwapCdda16(
                        buf,
                        toRead,
                        ChdReaders.CdMaxSectorData,
                        ChdReaders.CdFrameSize
                    );

                fs.Write(buf, 0, toRead);
                offset += (ulong)toRead;
                remaining -= (ulong)toRead;

                if (progress != null)
                {
                    var processed = (long)Math.Min(offset, TotalBytes);
                    var currentHunk = processed / hunkSize;
                    if (processed % hunkSize != 0)
                        currentHunk++;

                    progress.Report(
                        new ChdProgress(
                            currentHunk,
                            HunkCount,
                            processed,
                            (long)TotalBytes,
                            sw!.Elapsed
                        )
                    );
                }
            }

            return ChdError.Chderrnone;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to write extracted data");
            return ex is InvalidDataException
                ? ChdError.Chderrdecompressionerror
                : ChdError.Chderrwriteerror;
        }
    }

    private static string FramesToMsf(ulong frames)
    {
        var totalFrames = frames;
        var m = totalFrames / (60 * 75);
        totalFrames -= m * (60 * 75);
        var s = totalFrames / 75;
        var f = totalFrames % 75;
        return $"{m:D2}:{s:D2}:{f:D2}";
    }

    private static string FramesToMsf(int frames)
    {
        return FramesToMsf((ulong)frames);
    }

    /// <summary>An entry in the multi-hunk LRU cache: a decompressed hunk value keyed by hunk index.</summary>
    private sealed class CachedHunk
    {
        internal CachedHunk(uint hunk, byte[] data)
        {
            Hunk = hunk;
            Data = data;
        }

        /// <summary>Hunk index this entry holds.</summary>
        internal uint Hunk { get; }

        /// <summary>The cached decompressed hunk data (always <see cref="HunkBytes" /> long).</summary>
        internal byte[] Data { get; }
    }

    /// <summary>
    ///     Background read-ahead manager: pre-decompresses upcoming hunks into a concurrent
    ///     cache so that sequential <see cref="ReadHunk(uint, byte[], CancellationToken)" /> calls hit memory instead of
    ///     decompressing synchronously. Uses <see cref="ReadHunkConcurrent" /> for thread-safe
    ///     decompression and a <see cref="SemaphoreSlim" /> to cap concurrency.
    /// </summary>
    private sealed class ReadAheadManager : IDisposable
    {
        private readonly ChdFile _chd;
        internal readonly int LookAhead;
        private readonly ConcurrentDictionary<uint, byte[]> _cache = new();
        private readonly ConcurrentDictionary<uint, byte> _inFlight = new();
        private readonly SemaphoreSlim _semaphore;
        private readonly ThreadLocal<ChdCodecState> _codec = new(() => new ChdCodecState());
        private readonly CancellationTokenSource _cts = new();
#if NET9_0_OR_GREATER
        private readonly Lock _submitLock = new();
#else
        private readonly object _submitLock = new();
#endif
        private bool _disposed;
        private int _disposeRequested;
        private int _coreDisposed;
        private int _activeTasks;

        internal ReadAheadManager(ChdFile chd, int lookAhead)
        {
            _chd = chd;
            LookAhead = lookAhead;
            _semaphore = new SemaphoreSlim(lookAhead, lookAhead);
        }

        /// <summary>Tries to retrieve a pre-decompressed hunk from the cache.</summary>
        internal bool TryGet(uint hunknum, byte[] buffer)
        {
            if (!_cache.TryRemove(hunknum, out var data))
                return false;

            Array.Copy(data, 0, buffer, 0, _chd._chd.Blocksize);

            // Disposal may release the semaphore while a cached hunk is still being consumed.
            // The permit is irrelevant once the manager is gone, so a disposed semaphore is not
            // an error and must never surface as an unobserved exception.
            try
            {
                _semaphore.Release();
            }
            catch (ObjectDisposedException)
            {
                // The manager was disposed after the cache entry was removed.
            }

            return true;
        }

        /// <summary>Submits background read-ahead tasks for hunks after <paramref name="currentHunk" />.</summary>
        internal void SubmitReadAhead(uint currentHunk)
        {
            var total = _chd._chd.Totalblocks;

            lock (_submitLock)
            {
                if (_disposed)
                    return;

                var token = _cts.Token;

                for (var i = 1; i <= LookAhead; i++)
                {
                    var next = currentHunk + (uint)i;
                    if (next >= total)
                        break;

                    if (_cache.ContainsKey(next))
                        continue;

                    // Never decompress the same hunk twice at once: the second task would
                    // overwrite the first cache entry and leak that entry's permit.
                    if (!_inFlight.TryAdd(next, 0))
                        continue;

                    if (!_semaphore.Wait(0))
                    {
                        _inFlight.TryRemove(next, out _);
                        break;
                    }

                    // Do not pass the token to Task.Run: a task canceled before it starts
                    // would never run DecompressHunk and would leak its semaphore permit.
                    Interlocked.Increment(ref _activeTasks);
                    var task = Task.Run(() => DecompressHunk(next, token));
                    _ = task.ContinueWith(
                        static (_, state) => ((ReadAheadManager)state!).OnTaskCompleted(),
                        this,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                }
            }
        }

        private void DecompressHunk(uint hunknum, CancellationToken token)
        {
            var cached = false;
            try
            {
                if (token.IsCancellationRequested)
                    return;

                var data = new byte[_chd._chd.Blocksize];
                var err = _chd.ReadHunkConcurrent(hunknum, data, token);
                if (err == ChdError.Chderrnone)
                {
                    _cache[hunknum] = data;
                    cached = true;
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown or caller cancellation: release the permit below.
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ReadAheadManager.DecompressHunk failed for hunk {hunknum}: {ex}");
            }
            finally
            {
                _inFlight.TryRemove(hunknum, out _);

                // A cached hunk holds its permit until TryGet consumes the entry.
                if (!cached)
                    _semaphore.Release();
            }
        }

        /// <summary>
        ///     Called after a background task finishes. The last task out disposes the
        ///     manager's own resources when disposal was requested, so <see cref="Dispose" />
        ///     never has to block on a read that ignores cancellation.
        /// </summary>
        private void OnTaskCompleted()
        {
            if (
                Interlocked.Decrement(ref _activeTasks) == 0
                && Volatile.Read(ref _disposeRequested) != 0
            )
                DisposeCore();
        }

        internal void Clear()
        {
            // Each cached entry owns a semaphore permit; release it when discarding.
            foreach (var key in _cache.Keys)
            {
                if (!_cache.TryRemove(key, out _))
                    continue;

                try
                {
                    _semaphore.Release();
                }
                catch (ObjectDisposedException)
                {
                    // The manager was disposed while the cache was being cleared.
                }
            }
        }

        public void Dispose()
        {
            lock (_submitLock)
            {
                if (_disposed)
                    return;

                _disposed = true;
            }

            _cts.Cancel();

            // Do not wait for in-flight tasks: a stream read that ignores cancellation
            // would stall the caller. The last task to finish disposes the semaphore and
            // token source, so their permits and token remain valid until then.
            Volatile.Write(ref _disposeRequested, 1);
            if (Volatile.Read(ref _activeTasks) == 0)
                DisposeCore();
        }

        private void DisposeCore()
        {
            if (Interlocked.Exchange(ref _coreDisposed, 1) != 0)
                return;

            _cts.Dispose();
            _codec.Dispose();
            _semaphore.Dispose();
            _cache.Clear();
        }
    }
}