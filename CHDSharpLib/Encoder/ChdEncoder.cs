using System.Buffers.Binary;
using CHDSharp.Encoder.Interfaces;
using CHDSharp.Encoder.Models;
using MapEntry = CHDSharp.Encoder.Models.MapEntry;

namespace CHDSharp.Encoder;

/// <summary>
///     Creates CHD v5 files from raw binary data (
///     <see
///         cref="EncodeRaw(System.IO.Stream, string, uint, uint, System.Collections.Generic.IReadOnlyList{uint}, ChdEncodeOptions, System.Threading.CancellationToken)" />
///     ), from CD
///     CUE/BIN sources (
///     <see
///         cref="EncodeCd(string, string, uint, uint, System.Collections.Generic.IReadOnlyList{uint}, ChdEncodeOptions, System.Threading.CancellationToken)" />
///     ), or by re-compressing an existing CHD
///     (
///     <see
///         cref="Copy(string, string, System.Collections.Generic.IReadOnlyList{uint}, ChdEncodeOptions, System.Threading.CancellationToken)" />
///     ). Uses the zlib codec by default, matching chdman's
///     <c>--compression zlib</c> output; produced files pass <c>chdman verify</c> and
///     extract byte-identically via <c>chdman extractraw</c>.
/// </summary>
/// <remarks>
///     Encoding runs a producer→worker→consumer pipeline (<see cref="HunkProcessor.CompressAll" />):
///     hunks are read and hashed on one thread, compressed in parallel by <c>TaskCount</c> workers
///     (each with private, persistent codec instances), and written back strictly in hunk order by a
///     single consumer. The output is byte-identical to a single-threaded encode regardless of the
///     worker count, because codec outputs are deterministic and dedup/offset assignment stays
///     sequential. <c>-c none</c> (uncompressed CHD) uses a dedicated sequential path that writes the
///     V5 raw map (4-byte hunk-index entries, chdman-parity layout).
/// </remarks>
public static class ChdEncoder
{
    private const uint DefaultHunkBytes = 4096;
    private const uint DefaultUnitBytes = 512;
    private const uint DvdSectorSize = 2048;
    private const ulong Iso9660PvdOffset = 16 * DvdSectorSize;
    private const uint HunkSizeMin = 16;
    private const uint HunkSizeMax = 1024 * 1024;

    private static void ValidateHunkSize(uint hunkBytes, uint unitBytes)
    {
        if (hunkBytes < HunkSizeMin)
            throw new ArgumentException($"Invalid hunk size {hunkBytes} (minimum {HunkSizeMin})", nameof(hunkBytes));
        if (hunkBytes > HunkSizeMax)
            throw new ArgumentException($"Invalid hunk size {hunkBytes} (maximum {HunkSizeMax})", nameof(hunkBytes));
        if (hunkBytes % unitBytes != 0)
            throw new ArgumentException(
                $"Hunk size {hunkBytes} bytes is not a whole multiple of {unitBytes}",
                nameof(hunkBytes)
            );
    }

    /// <summary>
    ///     Encodes a raw binary stream into a compressed CHD v5 file. The last hunk is
    ///     zero-padded in the file when the source size is not a multiple of
    ///     <paramref name="hunkBytes" />; the stored raw SHA-1 covers only the actual source
    ///     bytes, so <c>chdman verify</c> succeeds for any input size.
    /// </summary>
    /// <param name="sourceStream">The raw source data; the full stream is consumed from its start.</param>
    /// <param name="chdPath">Path of the output .chd file (created/overwritten).</param>
    /// <param name="hunkBytes">Hunk size in bytes (default 4096).</param>
    /// <param name="unitBytes">
    ///     Unit size in bytes (default 512; 2048 when
    ///     <see cref="ChdEncodeOptions.AutoClassify" /> detects an ISO-9660 DVD image).
    /// </param>
    /// <param name="codecTags">
    ///     The codec tags to use, tried per hunk in order (default zlib;
    ///     the single tag <see cref="CodecTags.None" /> produces an uncompressed CHD).
    /// </param>
    /// <param name="options">Optional encoding configuration (see <see cref="ChdEncodeOptions" />).</param>
    /// <param name="cancellationToken">
    ///     Cancels the encode; <see cref="OperationCanceledException" />
    ///     is thrown when cancellation is requested.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="hunkBytes" /> is not a multiple of <paramref name="unitBytes" />.</exception>
    public static void EncodeRaw(
        Stream sourceStream,
        string chdPath,
        uint hunkBytes = DefaultHunkBytes,
        uint unitBytes = DefaultUnitBytes,
        IReadOnlyList<uint>? codecTags = null,
        ChdEncodeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(sourceStream);
        if (unitBytes == 0)
            throw new ArgumentException("unitBytes must be greater than zero", nameof(unitBytes));
        ValidateHunkSize(hunkBytes, unitBytes);

        codecTags ??= [CodecTags.Zlib];

        // input_start/input_length (CHDlite input_start_byte/input_bytes parity): the image
        // covers [InputStartBytes, InputStartBytes + InputLengthBytes) of the source.
        var startBytes = options?.InputStartBytes ?? 0;
        var logicalBytes = ComputeLogicalLength(
            sourceStream,
            startBytes,
            options?.InputLengthBytes
        );

        // chdman createhd parity: the CHD logical size is exactly cylinders*heads*sectors*
        // bytes_per_sector (the geometry from IDENT/parent GDDD or guess_chs), which can be
        // larger OR smaller than the source slice. Hunks past the source end come from the
        // compression work buffer (stale slot data, folded into the raw SHA-1 exactly like
        // MAME's m_compsha1.append(dest, numbytes)).
        if (options?.LogicalLengthBytes is { } logicalOverride && logicalOverride >= 0)
            logicalBytes = (ulong)logicalOverride;

        if (logicalBytes == 0)
            throw new InvalidDataException(
                "Input image contains no data (0 bytes); the source file is empty or the input slice is empty."
            );

        // User-supplied metadata entries plus optional automatic classification
        // ('DVD ' for ISO-9660 images, synthesized 'GDDD' hard-disk geometry otherwise).
        var metadataEntries = new List<MetadataEntry>();
        if (options?.Metadata is { Count: > 0 } userMetadata)
            metadataEntries.AddRange(userMetadata);

        if (options?.AutoClassify == true)
        {
            if (IsIso9660Image(sourceStream, startBytes, logicalBytes))
            {
                metadataEntries.Add(MetadataWriter.BuildDvdMetadata());
                if (unitBytes == DefaultUnitBytes && hunkBytes % DvdSectorSize == 0)
                    unitBytes = DvdSectorSize;
            }
            else
            {
                metadataEntries.Add(MetadataWriter.BuildHardDiskMetadata(logicalBytes, unitBytes));
            }
        }

        EncodeCore(
            chdPath,
            hunkBytes,
            unitBytes,
            codecTags,
            options,
            logicalBytes,
            metadataEntries,
            CreateRawStreamReader(
                sourceStream,
                startBytes,
                logicalBytes,
                hunkBytes,
                sourceStream.CanSeek
            ),
            cancellationToken
        );
    }

    /// <summary>
    ///     Creates a blank, zero-filled CHD v5 file without reading from an input stream.
    ///     Equivalent to chdman <c>createhd --size</c>. All hunks are written as zero-filled
    ///     data, and the file is verifiable by <c>chdman verify</c>.
    /// </summary>
    /// <param name="chdPath">Path of the output .chd file (created/overwritten).</param>
    /// <param name="totalBytes">Total size of the blank disk in bytes.</param>
    /// <param name="hunkBytes">Hunk size in bytes (default 4096).</param>
    /// <param name="unitBytes">Unit size in bytes (default 512).</param>
    /// <param name="codecTags">The codec tags to use (default zlib; <see cref="CodecTags.None" /> for uncompressed).</param>
    /// <param name="options">Optional encoding configuration (see <see cref="ChdEncodeOptions" />).</param>
    /// <param name="cancellationToken">
    ///     Cancels the encode; <see cref="OperationCanceledException" />
    ///     is thrown when cancellation is requested.
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="totalBytes" /> is zero, or
    ///     <paramref name="hunkBytes" /> is not a multiple of <paramref name="unitBytes" />.
    /// </exception>
    public static void CreateBlank(
        string chdPath,
        ulong totalBytes,
        uint hunkBytes = DefaultHunkBytes,
        uint unitBytes = DefaultUnitBytes,
        IReadOnlyList<uint>? codecTags = null,
        ChdEncodeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        if (totalBytes == 0)
            throw new ArgumentException("totalBytes must be greater than zero", nameof(totalBytes));
        if (unitBytes == 0)
            throw new ArgumentException("unitBytes must be greater than zero", nameof(unitBytes));
        // chdman.cpp:2087 — blank hard disk Data size % sector_size must be 0
        if (totalBytes % unitBytes != 0)
            throw new ArgumentException($"Data size {totalBytes} is not divisible by sector size {unitBytes}",
                nameof(totalBytes));

        ValidateHunkSize(hunkBytes, unitBytes);

        codecTags ??= [CodecTags.Zlib];

        // Build hard disk metadata from the total size (matching chdman createhd behavior)
        var metadataEntries = new List<MetadataEntry>();
        if (options?.Metadata is { Count: > 0 } userMetadata)
            metadataEntries.AddRange(userMetadata);

        // Auto-generate GDDD metadata if not explicitly provided
        if (metadataEntries.All(e => e.Tag != MetadataWriter.HardDiskMetadataTag))
            metadataEntries.Add(MetadataWriter.BuildHardDiskMetadata(totalBytes, unitBytes));

        EncodeCore(
            chdPath,
            hunkBytes,
            unitBytes,
            codecTags,
            options,
            totalBytes,
            metadataEntries,
            ReadZeroHunk,
            cancellationToken
        );
        return;

        int ReadZeroHunk(uint hunkIndex, byte[] buffer)
        {
            Array.Clear(buffer, 0, buffer.Length);
            return (int)Math.Min(hunkBytes, totalBytes - (ulong)hunkIndex * hunkBytes);
        }
    }

    /// <summary>
    ///     Creates a blank, zero-filled CHD v5 file with explicit CHS geometry metadata.
    ///     Equivalent to chdman <c>createhd --size --chs</c>.
    /// </summary>
    /// <param name="chdPath">Path of the output .chd file (created/overwritten).</param>
    /// <param name="cylinders">Number of cylinders.</param>
    /// <param name="heads">Number of heads.</param>
    /// <param name="sectors">Sectors per track.</param>
    /// <param name="sectorSize">Bytes per sector (default 512).</param>
    /// <param name="hunkBytes">Hunk size in bytes (default 4096).</param>
    /// <param name="codecTags">The codec tags to use (default zlib).</param>
    /// <param name="options">Optional encoding configuration (see <see cref="ChdEncodeOptions" />).</param>
    /// <param name="cancellationToken">Cancels the encode.</param>
    public static void CreateBlankWithChs(
        string chdPath,
        uint cylinders,
        uint heads,
        uint sectors,
        uint sectorSize = DefaultUnitBytes,
        uint hunkBytes = DefaultHunkBytes,
        IReadOnlyList<uint>? codecTags = null,
        ChdEncodeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        if (cylinders == 0 || heads == 0 || sectors == 0 || sectorSize == 0)
            throw new ArgumentException("CHS geometry values must be greater than zero");
        ValidateHunkSize(hunkBytes, sectorSize);

        ulong totalBytes;
        try
        {
            checked
            {
                totalBytes = (ulong)cylinders * heads * sectors * sectorSize;
            }
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException(
                "CHS geometry produces a byte size that overflows",
                nameof(cylinders),
                ex
            );
        }

        // Build metadata with explicit CHS geometry
        var metadataEntries = new List<MetadataEntry>();
        metadataEntries.Add(
            MetadataWriter.BuildHardDiskMetadata(cylinders, heads, sectors, sectorSize)
        );
        if (options?.Metadata is { Count: > 0 } userMetadata)
            metadataEntries.AddRange(userMetadata);

        codecTags ??= [CodecTags.Zlib];
        EncodeCore(
            chdPath,
            hunkBytes,
            sectorSize,
            codecTags,
            options,
            totalBytes,
            metadataEntries,
            ReadZeroHunk,
            cancellationToken
        );
        return;

        int ReadZeroHunk(uint hunkIndex, byte[] buffer)
        {
            Array.Clear(buffer, 0, buffer.Length);
            return (int)Math.Min(hunkBytes, totalBytes - (ulong)hunkIndex * hunkBytes);
        }
    }

    /// <summary>
    ///     Encodes a laserdisc CHD from an AVI file (chdman <c>createld</c> parity). Each output
    ///     hunk holds one or more whole video frames; every frame is assembled into MAME's raw
    ///     'chav' layout and compressed with the 'avhu' codec (delta-RLE Huffman video + per-channel
    ///     mono 48 kHz FLAC audio). The file carries 'AVAV' A/V metadata, plus 'AVLD' VBI metadata
    ///     (16 packed bytes per frame) when the field height is 262 or 312 — appended after the
    ///     map exactly like chdman.
    /// </summary>
    /// <param name="aviPath">Path of the source AVI file (YUY2/VYUY/UYVY video + PCM audio).</param>
    /// <param name="chdPath">Path of the output .chd file (created/overwritten).</param>
    /// <param name="hunkBytes">
    ///     Hunk size in bytes; must be a whole multiple of the frame size.
    ///     Default 0 = one frame per hunk (chdman's default).
    /// </param>
    /// <param name="codecTags">
    ///     The codec tags to use, tried per hunk in order (default
    ///     <see cref="CodecTags.Avhu" />; chdman rejects uncompressed for laserdiscs).
    /// </param>
    /// <param name="options">Optional encoding configuration (see <see cref="ChdEncodeOptions" />).</param>
    /// <param name="inputStartFrame">
    ///     First input frame to encode (chdman <c>-isf</c>, in whole
    ///     frames of the source; doubled with the field range for interlaced sources).
    /// </param>
    /// <param name="inputLengthFrames">
    ///     Number of input frames to encode (chdman <c>-if</c>);
    ///     <c>null</c> encodes through the last frame.
    /// </param>
    /// <param name="cancellationToken">
    ///     Cancels the encode; <see cref="OperationCanceledException" />
    ///     is thrown when cancellation is requested.
    /// </param>
    /// <exception cref="InvalidDataException">
    ///     The AVI has no usable video stream, an unsupported
    ///     format, or an out-of-range frame selection.
    /// </exception>
    /// <exception cref="NotSupportedException">The AVI video format is not YUY2/VYUY/UYVY.</exception>
    /// <exception cref="ArgumentException"><paramref name="hunkBytes" /> is not a multiple of the frame size.</exception>
    public static LaserDiscEncodingInfo EncodeLaserDisc(
        string aviPath,
        string chdPath,
        uint hunkBytes = 0,
        IReadOnlyList<uint>? codecTags = null,
        ChdEncodeOptions? options = null,
        long inputStartFrame = 0,
        long? inputLengthFrames = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(aviPath);
        codecTags ??= [CodecTags.Avhu];
        if (codecTags is [CodecTags.None])
            throw new ArgumentException(
                "Uncompressed is not supported for laserdisc CHDs",
                nameof(codecTags)
            );

        var avi = AviReader.Open(aviPath);
        try
        {
            var aviInfo = avi.Info;
            if (aviInfo.VideoSampletime == 0 || aviInfo.VideoTimescale == 0)
                throw new InvalidDataException("AVI file has no valid video timing");

            // determine parameters of the incoming video stream (do_create_ld)
            var fpsTimes1Million =
                (ulong)aviInfo.VideoTimescale * 1000000 / aviInfo.VideoSampletime;
            var width = (uint)aviInfo.Width;
            var height = (uint)aviInfo.Height;
            var interlaced = fpsTimes1Million / 1000000 <= 30 && height % 2 == 0 && height > 288;

            // process input start/end in source frames, then adjust for interlacing
            ulong totalFrames = aviInfo.VideoNumsamples;
            if (totalFrames == 0)
                throw new InvalidDataException("AVI file contains no video frames");

            if (inputStartFrame < 0 || inputLengthFrames is < 0)
                throw new ArgumentException("Input start frame and length must not be negative");

            var start = (ulong)inputStartFrame;
            if (start >= totalFrames)
                throw new InvalidDataException(
                    $"Input start frame ({start}) is beyond end of input ({totalFrames})"
                );

            if (inputLengthFrames.HasValue && inputLengthFrames.Value == 0)
                throw new InvalidDataException("Input length must be greater than zero");

            var end = totalFrames;
            if (inputLengthFrames is { } len)
            {
                if ((ulong)len > totalFrames - start)
                    throw new InvalidDataException(
                        $"Input length is larger than available input from start offset ({totalFrames - start} frames)"
                    );

                end = start + (ulong)len;
            }

            if (interlaced)
            {
                fpsTimes1Million *= 2;
                height /= 2;
                start *= 2;
                end *= 2;
            }

            var channels = Math.Min(aviInfo.AudioChannels, 8u);
            var rate = aviInfo.AudioSamplerate;

            // bytes per frame: worst-case raw 'chav' block (max samples via ceil-div)
            var maxSamplesPerFrameLong =
                rate > 0 ? ((ulong)rate * 1000000 + fpsTimes1Million - 1) / fpsTimes1Million : 0;
            if (maxSamplesPerFrameLong > ushort.MaxValue)
                throw new InvalidDataException(
                    $"Audio samples per frame ({maxSamplesPerFrameLong}) exceeds the AVHuff limit (65535)"
                );

            var maxSamplesPerFrame = (uint)maxSamplesPerFrameLong;
            if (width == 0 || height == 0 || width > ushort.MaxValue || height > ushort.MaxValue)
                throw new InvalidDataException($"Video geometry {width}x{height} is out of range");
            if (width % 2 != 0)
                throw new InvalidDataException($"Video width {width} must be even for YUY2 video");
            if (channels > 0 && maxSamplesPerFrame < 16)
                throw new InvalidDataException(
                    $"Audio samples per frame ({maxSamplesPerFrame}) is below the FLAC minimum (16)"
                );

            var bytesPerFrame = AvHuffEncoder.RawDataSize(
                width,
                height,
                channels,
                maxSamplesPerFrame
            );

            // chdman.cpp:2357 parse_hunk_size for createld: required=bytesPerFrame default=bytesPerFrame, with parent inheritance
            ChdHeaderInfo? parentHdrLd = null;
            if (options?.ParentPath is { Length: > 0 } ppLd)
            {
                var phErr = File.Exists(ppLd)
                    ? Chd.ReadHeader(ppLd, out parentHdrLd)
                    : ChdError.Chderrfilenotfound;
                if (phErr != ChdError.Chderrnone || parentHdrLd == null)
                    throw new InvalidDataException(
                        $"Unable to open output parent CHD '{ppLd}' ({phErr.GetMessage()})"
                    );
            }

            var hunkExplicitLd = hunkBytes != 0;
            if (hunkExplicitLd && parentHdrLd != null && parentHdrLd.HunkBytes != hunkBytes)
                throw new ArgumentException(
                    $"Specified hunk size {hunkBytes} bytes does not match output parent CHD hunk size {parentHdrLd.HunkBytes} bytes"
                );

            if (!hunkExplicitLd && parentHdrLd != null)
                hunkBytes = parentHdrLd.HunkBytes;
            else if (!hunkExplicitLd)
                hunkBytes = bytesPerFrame;

            if (hunkBytes < HunkSizeMin)
                throw new ArgumentException($"Invalid hunk size {hunkBytes} (minimum {HunkSizeMin})",
                    nameof(hunkBytes));

            if (hunkBytes > HunkSizeMax)
                throw new ArgumentException($"Invalid hunk size {hunkBytes} (maximum {HunkSizeMax})",
                    nameof(hunkBytes));

            if (parentHdrLd != null && parentHdrLd.UnitBytes != bytesPerFrame)
                throw new ArgumentException(
                    $"Output parent CHD unit size {parentHdrLd.UnitBytes} bytes does not match laserdisc frame size {bytesPerFrame} bytes"
                );

            if (hunkBytes % bytesPerFrame != 0)
                throw new ArgumentException(
                    $"Hunk size {hunkBytes} bytes is not a whole multiple of {bytesPerFrame}",
                    nameof(hunkBytes)
                );

            var frames = end - start;
            if (frames == 0)
                throw new InvalidDataException("Laserdisc input contains no frames");

            ulong logicalBytes;
            try
            {
                checked
                {
                    logicalBytes = frames * hunkBytes;
                }
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException("Laserdisc byte size overflows", ex);
            }

            if (logicalBytes / hunkBytes > uint.MaxValue)
                throw new InvalidDataException("Laserdisc hunk count exceeds the supported maximum");

            var hunkCount = (uint)(logicalBytes / hunkBytes);

            // laserdisc VBI metadata is captured only for NTSC/PAL field heights (524/2, 624/2)
            var captureVbi = height is 524 / 2 or 624 / 2;
            if (captureVbi && frames > 0x00FFFFFF / VbiParse.PackedBytes)
                throw new InvalidDataException(
                    $"Frame count ({frames}) exceeds the AVLD metadata limit"
                );

            var ldFrameData = captureVbi ? new byte[frames * VbiParse.PackedBytes] : null;

            // metadata written before compression ('AVAV', checksummed), like chdman createld
            var metadataEntries = new List<MetadataEntry>
            {
                MetadataWriter.BuildAvMetadata(
                    fpsTimes1Million,
                    width,
                    height,
                    interlaced,
                    channels,
                    rate
                )
            };
            if (options?.Metadata is { Count: > 0 } userMetadata)
                metadataEntries.AddRange(userMetadata);

            var interlaceFactor = interlaced ? 2 : 1;
            var frameStride = hunkBytes / bytesPerFrame;
            var fullFrame = new byte[(int)((ulong)width * height * (uint)interlaceFactor * 2)];
            var fieldFrame = new byte[(int)((ulong)width * height * 2)];
            var rawFrame = new byte[bytesPerFrame];
            var audioPlanes = new short[channels][];
            for (var ch = 0; ch < channels; ch++)
                audioPlanes[ch] = new short[maxSamplesPerFrame];

            var codecs = ChdCodecs.CreateAll(codecTags, hunkBytes);
            var entries = new MapEntry[hunkCount];
            using var sha1 = new Sha1();
            var selfMap = new Dictionary<string, uint>((int)hunkCount, StringComparer.Ordinal);
            using var parentMap = options?.ParentPath is { Length: > 0 } parentPath
                ? new ParentMap(parentPath, hunkBytes, bytesPerFrame)
                : null;
            var processor = new HunkProcessor(
                hunkBytes,
                codecTags,
                options?.TaskCount ?? Chd.TaskCount
            );

            using (
                var fs = new FileStream(
                    chdPath,
                    FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.None
                )
            )
            {
                var header = ChdHeaderV5.CreateRaw(
                    codecTags.ToArray(),
                    logicalBytes,
                    hunkBytes,
                    bytesPerFrame
                );
                if (parentMap != null)
                    header.ParentSha1 = parentMap.ParentSha1;

                header.WriteToStream(fs);

                // 'AVAV' lives right after the header, before the compressed data (chdman appends
                // it before compressing any hunks); the header's metaoffset is patched below
                var metaOffset = MetadataWriter.WriteCdMetadata(fs, metadataEntries);

                var currentOffset = RunCompressionPipeline(
                    processor,
                    hunkCount,
                    ReadLdHunk,
                    sha1,
                    entries,
                    selfMap,
                    fs,
                    codecs,
                    options,
                    hunkBytes,
                    parentMap,
                    cancellationToken
                );

                var rawSha1 = sha1.Finish();
                var compressedMap = MapCompressor.Compress(
                    entries,
                    hunkCount,
                    hunkBytes,
                    bytesPerFrame
                );
                var mapOffset = (ulong)currentOffset;
                fs.Write(compressedMap, 0, compressedMap.Length);

                // 'AVLD' VBI metadata is appended AFTER the map (chdman writes it once compression
                // finished), linked as the successor of the 'AVAV' entry, flags 0 (not hashed)
                if (ldFrameData != null)
                {
                    var avldOffset = MetadataWriter.WriteCdMetadata(
                        fs,
                        [MetadataWriter.BuildAvLdMetadata(ldFrameData)]
                    );
                    // Append AVLD after the existing chain tail (AVAV plus any user metadata).
                    var tailOffset = metaOffset;
                    for (var i = 0; i < metadataEntries.Count - 1; i++)
                        tailOffset += MetadataWriter.MetadataHeaderSize + metadataEntries[i].Payload.Length;

                    var patchNext = new BigEndianWriter();
                    patchNext.WriteU64((ulong)avldOffset);
                    fs.Position = tailOffset + 8;
                    fs.Write(patchNext.ToArray(), 0, 8);
                }

                // patch header fields (mapoffset@40, metaoffset@48, rawsha1@64, sha1@84)
                var patchW = new BigEndianWriter();
                patchW.WriteU64(mapOffset);
                fs.Position = 40;
                fs.Write(patchW.ToArray(), 0, 8);

                patchW = new BigEndianWriter();
                patchW.WriteU64((ulong)metaOffset);
                fs.Position = 48;
                fs.Write(patchW.ToArray(), 0, 8);

                fs.Position = 64;
                fs.Write(rawSha1, 0, 20);

                var combinedSha1 = MetadataWriter.ComputeCombinedSha1(rawSha1, metadataEntries);
                fs.Position = 84;
                fs.Write(combinedSha1, 0, 20);
            }

            return new LaserDiscEncodingInfo(
                fpsTimes1Million,
                width,
                height,
                interlaced,
                channels,
                rate,
                maxSamplesPerFrame,
                bytesPerFrame,
                hunkBytes,
                start,
                frames
            );

            // producer: assemble each hunk from whole frames of the AVI
#pragma warning disable CA2000 // Dispose objects before losing scope — avi is captured but CompressAll is synchronous
            int ReadLdHunk(uint hunkIndex, byte[] buffer)
#pragma warning restore CA2000
            {
                Array.Clear(buffer);
                for (uint slot = 0; slot < frameStride; slot++)
                {
                    var frameNum = (ulong)hunkIndex * frameStride + slot;
                    if (frameNum >= frames)
                        break;

                    // ReSharper disable once AccessToDisposedClosure
                    var frameSamples = AssembleAvFrame(
                        avi,
                        frameNum + start,
                        interlaceFactor,
                        width,
                        height,
                        channels,
                        rate,
                        fpsTimes1Million,
                        maxSamplesPerFrame,
                        fullFrame,
                        fieldFrame,
                        audioPlanes,
                        ldFrameData,
                        frameNum
                    );

                    // assemble into an exact-size region (the frame's own sample count), then copy
                    // into the zero-filled hunk slot — MAME's read_data pads the tail with zeroes
                    var needed =
                        12 + (int)(channels * frameSamples * 2) + (int)(width * height * 2);
                    var target = buffer.AsSpan((int)(slot * bytesPerFrame), (int)bytesPerFrame);
                    AvHuffEncoder.AssembleData(
                        rawFrame.AsSpan(0, needed),
                        fieldFrame,
                        (int)width,
                        (int)height,
                        (int)channels,
                        frameSamples,
                        audioPlanes
                    );
                    rawFrame.AsSpan(0, needed).CopyTo(target);
                }

                return (int)Math.Min(hunkBytes, logicalBytes - (ulong)hunkIndex * hunkBytes);
            }
        }
        finally
        {
            avi.Dispose();
        }
    }

    /// <summary>
    ///     Extracts a laserdisc CHD back to an AVI file (chdman <c>extractld</c> parity). Reads
    ///     each AVHuff hunk, parses the raw 'chav' layout, byte-swaps audio from big-endian
    ///     planar to little-endian interleaved, and writes YUY2 video frames + PCM audio to
    ///     a standard AVI file.
    /// </summary>
    /// <param name="chdPath">Path to the input laserdisc CHD file.</param>
    /// <param name="aviPath">Path for the output AVI file (created/overwritten).</param>
    /// <param name="startFrame">First frame to extract (0-based).</param>
    /// <param name="lengthFrames">Number of frames to extract; <c>null</c> extracts all.</param>
    /// <param name="cancellationToken">Cancels the extraction.</param>
    public static void ExtractLaserDisc(
        string chdPath,
        string aviPath,
        long startFrame = 0,
        long? lengthFrames = null,
        CancellationToken cancellationToken = default
    )
    {
        ExtractLaserDisc(chdPath, aviPath, null, startFrame, lengthFrames, cancellationToken);
    }

    /// <summary>
    ///     Extracts a laserdisc CHD back to an AVI file, optionally resolving a parent CHD for
    ///     differential (child) images.
    /// </summary>
    /// <param name="chdPath">Path to the input laserdisc CHD file.</param>
    /// <param name="aviPath">Path for the output AVI file (created/overwritten).</param>
    /// <param name="parentPath">Optional path to the parent CHD. Pass <c>null</c> for standalone CHDs.</param>
    /// <param name="startFrame">First frame to extract (0-based).</param>
    /// <param name="lengthFrames">Number of frames to extract; <c>null</c> extracts all.</param>
    /// <param name="cancellationToken">Cancels the extraction.</param>
    public static void ExtractLaserDisc(
        string chdPath,
        string aviPath,
        string? parentPath,
        long startFrame = 0,
        long? lengthFrames = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chdPath);
        ArgumentNullException.ThrowIfNull(aviPath);

        var openErr =
            parentPath != null
                ? ChdFile.Open(chdPath, parentPath, out var chdObj, cancellationToken)
                : ChdFile.Open(chdPath, out chdObj, cancellationToken);
        if (openErr != ChdError.Chderrnone || chdObj == null)
            throw new InvalidDataException($"Failed to open CHD: {openErr}");

        using var chd = chdObj;

        // read AVAV metadata
        var err = chd.GetMetadata("AVAV", 0, out var avavEntry);
        if (err != ChdError.Chderrnone || avavEntry == null)
            throw new InvalidDataException(
                "CHD does not contain AVAV (A/V) metadata — not a laserdisc CHD"
            );

        var avavText = avavEntry.GetText().TrimEnd('\0');
        // FPS:%d.%06d WIDTH:%d HEIGHT:%d INTERLACED:%d CHANNELS:%d SAMPLERATE:%d
        var parts = avavText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6)
            throw new InvalidDataException($"Malformed AVAV metadata: {avavText}");

        static int ParseField(string token, string prefix)
        {
            if (
                !token.StartsWith(prefix, StringComparison.Ordinal)
                || !int.TryParse(
                    token.AsSpan(prefix.Length),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var value
                )
                || value < 0
            )
                throw new InvalidDataException(
                    $"Malformed AVAV metadata field [{token}]"
                );

            return value;
        }

        // Parse FPS field (e.g. "FPS:29.970029")
        int fps,
            fpsfrac;
        var fpsField = parts[0];
        if (!fpsField.StartsWith("FPS:", StringComparison.Ordinal))
            throw new InvalidDataException($"Malformed AVAV metadata field [{fpsField}]");

        if (fpsField.Contains('.'))
        {
            var dotIdx = fpsField.IndexOf('.');
            if (dotIdx <= 4)
                throw new InvalidDataException($"Malformed AVAV FPS field [{fpsField}]");

            fps = ParseField(fpsField[..dotIdx], "FPS:");
            if (
                !int.TryParse(
                    fpsField.AsSpan(dotIdx + 1),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out fpsfrac
                )
            )
                throw new InvalidDataException($"Malformed AVAV FPS field [{fpsField}]");
        }
        else
        {
            fps = ParseField(fpsField, "FPS:");
            fpsfrac = 0;
        }

        var width = ParseField(parts[1], "WIDTH:"); // "WIDTH:N"
        var height = ParseField(parts[2], "HEIGHT:"); // "HEIGHT:N"
        var interlaced = ParseField(parts[3], "INTERLACED:"); // "INTERLACED:N"
        var channels = ParseField(parts[4], "CHANNELS:"); // "CHANNELS:N"
        var rate = ParseField(parts[5], "SAMPLERATE:"); // "SAMPLERATE:N"

        var fpsTimes1Million = (ulong)fps * 1000000UL + (ulong)fpsfrac;
        if (
            fpsTimes1Million == 0
            || width <= 0
            || height <= 0
            || width % 2 != 0
            || (channels > 0 && rate <= 0)
        )
            throw new InvalidDataException($"Invalid AVAV metadata values: {avavText}");

        if (channels > 8 || width > ushort.MaxValue || height > ushort.MaxValue)
            throw new InvalidDataException($"AVAV values are out of range: {avavText}");

        var interlaceFactor = interlaced != 0 ? 2 : 1;
        var w = (uint)width;
        var h = (uint)height;
        var ch = (uint)channels;
        var sampleRate = (uint)rate;

        // max samples per frame (ceil-div, matching MAME)
        var maxSamplesPerFrame64 =
            (sampleRate * 1000000UL + fpsTimes1Million - 1) / fpsTimes1Million;
        if (maxSamplesPerFrame64 > ushort.MaxValue)
            throw new InvalidDataException("AVAV audio samples per frame exceeds the AVHuff limit");

        var maxSamplesPerFrame = (uint)maxSamplesPerFrame64;
        var interleavedAudioBytes = (ulong)maxSamplesPerFrame * ch * 2UL;
        if (interleavedAudioBytes > int.MaxValue)
            throw new InvalidDataException("AVAV audio frame size is too large");

        if (startFrame < 0 || lengthFrames is < 0)
            throw new ArgumentException("Start frame and frame length must not be negative");

        ulong totalHunks = chd.HunkCount;
        if (totalHunks == 0)
            throw new InvalidDataException("CHD has no hunks");

        // adjust frame range for interlacing (MAME uses hunk-based ranges)
        ulong startHunk;
        ulong endHunk;
        try
        {
            checked
            {
                startHunk = (ulong)startFrame * (uint)interlaceFactor;
                endHunk = lengthFrames.HasValue
                    ? startHunk + (ulong)lengthFrames.Value * (uint)interlaceFactor
                    : totalHunks;
            }
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("Frame range overflows", ex);
        }

        if (startHunk >= totalHunks || startHunk >= endHunk)
            throw new ArgumentException("Start frame is beyond end of CHD");

        if (endHunk > totalHunks)
            throw new ArgumentException(
                $"Input length is larger than available input from start offset ({totalHunks - startHunk} frames)"
            );

        // AVI video timing (MAME: video_timescale = fps_times_1million / interlace_factor)
        var videoTimescale = (uint)(fpsTimes1Million / (uint)interlaceFactor);
        const uint videoSampletime = 1000000;

        using var avi = AviWriter.Create(
            aviPath,
            w,
            h * (uint)interlaceFactor,
            videoTimescale,
            videoSampletime,
            ch,
            sampleRate
        );

        var hunkBuf = new byte[chd.HunkBytes];
        var audioInterleaved = new byte[(int)interleavedAudioBytes];

        for (var hunkIdx = startHunk; hunkIdx < endHunk; hunkIdx++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            err = chd.ReadHunk((uint)hunkIdx, hunkBuf, cancellationToken);
            if (err != ChdError.Chderrnone)
                throw new InvalidDataException($"Failed to read hunk {hunkIdx}: {err}");

            // parse the 'chav' output layout
            if (
                hunkBuf.Length < 12
                || hunkBuf[0] != 'c'
                || hunkBuf[1] != 'h'
                || hunkBuf[2] != 'a'
                || hunkBuf[3] != 'v'
            )
                throw new InvalidDataException($"Hunk {hunkIdx}: not a 'chav' block");

            uint metaLen = hunkBuf[4];
            uint avCh = hunkBuf[5];
            uint samplesPerBlock = BinaryPrimitives.ReadUInt16BigEndian(hunkBuf.AsSpan(6));
            uint vidW = BinaryPrimitives.ReadUInt16BigEndian(hunkBuf.AsSpan(8));
            uint vidH = BinaryPrimitives.ReadUInt16BigEndian(hunkBuf.AsSpan(10));

            var dataOffset = 12UL + metaLen;
            if (
                dataOffset > (ulong)hunkBuf.Length
                || avCh > ch
                || samplesPerBlock > maxSamplesPerFrame
                || vidW != w
                || vidH != h
            )
                throw new InvalidDataException($"Hunk {hunkIdx}: inconsistent 'chav' layout");

            // audio planes: ch * samplesPerBlock * 2 bytes each, big-endian, planar
            // convert to little-endian, interleaved for AVI
            var audioBytesLong = (ulong)avCh * samplesPerBlock * 2UL;
            var videoDataOffset = dataOffset + audioBytesLong;
            var videoSizeLong = (ulong)vidW * vidH * 2UL;
            if (
                videoSizeLong > int.MaxValue
                || videoDataOffset + videoSizeLong > (ulong)hunkBuf.Length
            )
                throw new InvalidDataException($"Hunk {hunkIdx}: video data exceeds hunk size");

            var videoDataOffsetInt = (int)videoDataOffset;
            var videoSize = (int)videoSizeLong;

            if (avCh > 0 && samplesPerBlock > 0)
            {
                if (audioBytesLong > (ulong)audioInterleaved.Length)
                    throw new InvalidDataException($"Hunk {hunkIdx}: audio data exceeds frame layout");

                var planeSize = samplesPerBlock * 2;
                for (uint s = 0; s < samplesPerBlock; s++)
                for (uint c = 0; c < avCh; c++)
                {
                    var srcOff = (int)(dataOffset + c * planeSize + s * 2);
                    var dstOff = (int)((s * avCh + c) * 2);
                    // big-endian in 'chav' → little-endian for AVI: swap bytes
                    audioInterleaved[dstOff + 0] = hunkBuf[srcOff + 1];
                    audioInterleaved[dstOff + 1] = hunkBuf[srcOff + 0];
                }

                var audioBytes = (int)audioBytesLong;
                avi.AppendSoundSamples(
                    audioInterleaved.AsSpan(0, audioBytes).ToArray(),
                    samplesPerBlock
                );
            }

            // video: already in YUY2 byte order in 'chav', copy directly

            // write video only once per interlaced frame pair (MAME: (framenum + 1) % interlace_factor == 0)
            var frameInPair = (uint)(hunkIdx % (uint)interlaceFactor);
            if (frameInPair == (uint)interlaceFactor - 1)
            {
                if (interlaceFactor == 2 && hunkIdx >= 1)
                {
                    // Interlaced: combine field0 (previous hunk) and field1 (current hunk)
                    // MAME assembles into fullbitmap with alternating-row stride
                    var prevBuf = new byte[chd.HunkBytes];
                    err = chd.ReadHunk((uint)hunkIdx - 1, prevBuf, cancellationToken);
                    if (err != ChdError.Chderrnone)
                        throw new InvalidDataException($"Failed to read hunk {hunkIdx - 1}: {err}");

                    if (
                        prevBuf.Length < 12
                        || prevBuf[0] != 'c'
                        || prevBuf[1] != 'h'
                        || prevBuf[2] != 'a'
                        || prevBuf[3] != 'v'
                    )
                        throw new InvalidDataException($"Hunk {hunkIdx - 1}: not a 'chav' block");

                    uint prevMetaLen = prevBuf[4];
                    uint prevAvCh = prevBuf[5];
                    uint prevSamplesPerBlock = BinaryPrimitives.ReadUInt16BigEndian(
                        prevBuf.AsSpan(6)
                    );
                    uint prevVidW = BinaryPrimitives.ReadUInt16BigEndian(prevBuf.AsSpan(8));
                    uint prevVidH = BinaryPrimitives.ReadUInt16BigEndian(prevBuf.AsSpan(10));
                    var prevVideoOffLong =
                        12UL + prevMetaLen + (ulong)prevAvCh * prevSamplesPerBlock * 2UL;
                    var fieldRowBytes = vidW * 2UL;
                    if (
                        prevVidW != vidW
                        || prevVidH != vidH
                        || prevVideoOffLong + vidH * fieldRowBytes > (ulong)prevBuf.Length
                    )
                        throw new InvalidDataException($"Hunk {hunkIdx - 1}: invalid interlaced field");

                    var fullFrameSize = (long)vidW * vidH * 4;
                    if (fullFrameSize > int.MaxValue)
                        throw new InvalidDataException("Interlaced frame is too large");

                    var fullFrame = new byte[(int)fullFrameSize]; // full interlaced frame (2x field height)
                    var prevVideoOff = (int)prevVideoOffLong;

                    for (uint row = 0; row < vidH; row++)
                    {
                        // field 0 → frame row 2*row
                        Array.Copy(
                            prevBuf,
                            prevVideoOff + (int)(row * fieldRowBytes),
                            fullFrame,
                            (int)(row * 2 * fieldRowBytes),
                            (int)fieldRowBytes
                        );
                        // field 1 → frame row 2*row+1
                        Array.Copy(
                            hunkBuf,
                            videoDataOffsetInt + (int)(row * fieldRowBytes),
                            fullFrame,
                            (int)((row * 2 + 1) * fieldRowBytes),
                            (int)fieldRowBytes
                        );
                    }

                    avi.AppendVideoFrame(fullFrame);
                }
                else
                {
                    // Progressive: write video data directly
                    var videoData = new byte[videoSize];
                    Array.Copy(hunkBuf, videoDataOffsetInt, videoData, 0, videoSize);
                    avi.AppendVideoFrame(videoData);
                }
            }
        }
    }

    /// <summary>
    ///     Reads and decodes one AVI frame into encode-ready pieces: planar native-endian audio
    ///     (<paramref name="audioPlanes" />, filled with this frame's sample count) and the
    ///     YUY2-ordered field slice (<paramref name="fieldFrame" />). Captures the packed VBI record
    ///     when <paramref name="ldFrameData" /> is non-null. Returns the frame's sample count.
    /// </summary>
    private static int AssembleAvFrame(
        AviReader avi,
        ulong effFrame,
        int interlaceFactor,
        uint width,
        uint height,
        uint channels,
        uint rate,
        ulong fpsTimes1Million,
        uint maxSamplesPerFrame,
        byte[] fullFrame,
        byte[] fieldFrame,
        short[][] audioPlanes,
        byte[]? ldFrameData,
        ulong frameIndex
    )
    {
        // determine effective frame number and first/last samples (chd_avi_compressor::read_data)
        var firstSample =
            rate > 0 ? (rate * effFrame * 1000000 + fpsTimes1Million - 1) / fpsTimes1Million : 0;
        var endSample =
            rate > 0
                ? (rate * (effFrame + 1) * 1000000 + fpsTimes1Million - 1) / fpsTimes1Million
                : 0;
        var samples = (int)Math.Min(endSample - firstSample, maxSamplesPerFrame);

        // loop over channels and read the samples (silence-filled past the end of the stream)
        for (var ch = 0; ch < channels; ch++)
        {
            var plane = audioPlanes[ch];
            if (samples > 0)
                try
                {
                    avi.ReadSoundSamples(
                        ch,
                        (uint)Math.Min(firstSample, uint.MaxValue),
                        (uint)samples,
                        plane
                    );
                }
                catch (ArgumentOutOfRangeException)
                {
                    // beyond the end of the audio stream: silence
                    Array.Clear(plane, 0, samples);
                }
            else
                Array.Clear(plane, 0, plane.Length);
        }

        // read the video data and slice the field for interlaced sources
        avi.ReadVideoFrame((uint)(effFrame / (ulong)interlaceFactor), fullFrame);
        var rowBytes = (int)width * 2;
        var fullStride = (int)width * interlaceFactor * 2;
        var srcRow = (int)(effFrame % (ulong)interlaceFactor) * rowBytes;
        for (
            int y = 0, src = srcRow, dst = 0;
            y < (int)height;
            y++, src += fullStride, dst += rowBytes
        )
            Buffer.BlockCopy(fullFrame, src, fieldFrame, dst, rowBytes);

        // update VBI metadata for this frame
        if (ldFrameData != null)
        {
            var vbi = VbiParse.ParseAll(fieldFrame, (int)width, (int)width, 8);
            VbiParse.MetadataPack(
                ldFrameData.AsSpan((int)(frameIndex * VbiParse.PackedBytes)),
                (uint)frameIndex,
                vbi
            );
        }

        return samples;
    }

    /// <summary>
    ///     Computes the logical image length for a raw encode, honoring
    ///     <see cref="ChdEncodeOptions.InputStartBytes" /> / <see cref="ChdEncodeOptions.InputLengthBytes" />.
    /// </summary>
    private static ulong ComputeLogicalLength(
        Stream sourceStream,
        long startBytes,
        long? inputLength
    )
    {
        if (startBytes < 0)
            throw new ArgumentOutOfRangeException(
                nameof(sourceStream),
                "InputStartBytes must be >= 0"
            );

        ulong total;
        if (sourceStream.CanSeek)
        {
            var length = sourceStream.Length;
            if (startBytes > length)
                throw new ArgumentException(
                    $"InputStartBytes ({startBytes}) exceeds the source length ({length})"
                );

            total = (ulong)(length - startBytes);
        }
        else
        {
            total = inputLength is { } len
                ? (ulong)len
                : throw new ArgumentException(
                    "InputLengthBytes is required when encoding a non-seekable stream without a known length"
                );
        }

        if (inputLength is { } lengthBytes)
        {
            if (lengthBytes < 0)
                throw new ArgumentOutOfRangeException(
                    nameof(sourceStream),
                    "InputLengthBytes must be >= 0"
                );

            total = Math.Min(total, (ulong)lengthBytes);
        }

        return total;
    }

    /// <summary>
    ///     Builds a hunk reader for a raw stream: seekable sources are read through a replica of
    ///     MAME's 1 MiB compression work buffer (a ring that is filled in 128-hunk batches and
    ///     only zeroed once, so a partial final hunk keeps the stale bytes a previous cycle left
    ///     in its slots — chd.cpp compress_begin/async_read), non-seekable sources are drained
    ///     sequentially (the pipeline reads hunks strictly in order on a single producer thread,
    ///     so no rewinding is ever needed).
    /// </summary>
    private static Func<uint, byte[], int> CreateRawStreamReader(
        Stream source,
        long startBytes,
        ulong logicalBytes,
        uint hunkBytes,
        bool seekable
    )
    {
        if (seekable)
        {
            var reader = new RingBufferedRawReader(source, startBytes, logicalBytes, hunkBytes);
            return reader.ReadHunk;
        }

        var sequential = new SequentialStreamReader(source, startBytes);
        return (hunkIndex, buffer) => sequential.ReadHunk(hunkIndex, buffer, logicalBytes, hunkBytes);
    }

    /// <summary>
    ///     Detects an ISO-9660 filesystem image: the primary volume descriptor at sector 16
    ///     (byte offset 0x8000 from the image start) starts with the "CD001" magic. Restores the
    ///     stream position. Only seekable streams can be probed.
    /// </summary>
    private static bool IsIso9660Image(Stream sourceStream, long imageStart, ulong length)
    {
        if (!sourceStream.CanSeek || length < Iso9660PvdOffset + 5)
            return false;

        var original = sourceStream.Position;
        try
        {
            sourceStream.Position = imageStart + (long)Iso9660PvdOffset;
            Span<byte> magic = stackalloc byte[5];
            if (sourceStream.Read(magic) != 5)
                return false;

            return magic.SequenceEqual("CD001"u8);
        }
        finally
        {
            sourceStream.Position = original;
        }
    }

    /// <summary>
    ///     Encodes a raw binary file into a compressed CHD v5 file.
    /// </summary>
    /// <param name="sourcePath">Path of the raw input file.</param>
    /// <param name="chdPath">Path of the output .chd file (created/overwritten).</param>
    /// <param name="hunkBytes">Hunk size in bytes (default 4096).</param>
    /// <param name="unitBytes">Unit size in bytes (default 512).</param>
    /// <param name="codecTags">
    ///     The codec tags to use, tried per hunk in order (default zlib;
    ///     the single tag <see cref="CodecTags.None" /> produces an uncompressed CHD).
    /// </param>
    /// <param name="options">Optional encoding configuration (see <see cref="ChdEncodeOptions" />).</param>
    /// <param name="cancellationToken">
    ///     Cancels the encode; <see cref="OperationCanceledException" />
    ///     is thrown when cancellation is requested.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="hunkBytes" /> is not a multiple of <paramref name="unitBytes" />.</exception>
    public static void EncodeRaw(
        string sourcePath,
        string chdPath,
        uint hunkBytes = DefaultHunkBytes,
        uint unitBytes = DefaultUnitBytes,
        IReadOnlyList<uint>? codecTags = null,
        ChdEncodeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        EncodeRaw(fs, chdPath, hunkBytes, unitBytes, codecTags, options, cancellationToken);
    }

    /// <summary>
    ///     Encodes a CD image from a CUE sheet into a compressed CHD v5 file. Tracks are
    ///     padded to 4-frame boundaries, audio sectors are byte-swapped to big-endian (as on
    ///     the physical disc), and one CHT2 metadata entry is written per track.
    /// </summary>
    /// <param name="cuePath">Path of the .cue file; referenced BIN/WAV files are resolved relative to it.</param>
    /// <param name="chdPath">Path of the output .chd file (created/overwritten).</param>
    /// <param name="hunkBytes">Hunk size in bytes (default 19584 = 8 CD frames).</param>
    /// <param name="unitBytes">Unit size in bytes (default 2448 = CD frame with subcode).</param>
    /// <param name="codecTags">
    ///     The codec tags to use, tried per hunk in order (default zlib;
    ///     the single tag <see cref="CodecTags.None" /> produces an uncompressed CHD).
    /// </param>
    /// <param name="options">Optional encoding configuration (see <see cref="ChdEncodeOptions" />).</param>
    /// <param name="cancellationToken">
    ///     Cancels the encode; <see cref="OperationCanceledException" />
    ///     is thrown when cancellation is requested.
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="unitBytes" /> is not the CD frame size, or
    ///     <paramref name="hunkBytes" /> is not a multiple of it.
    /// </exception>
    /// <exception cref="FileNotFoundException">The CUE file or a referenced data file does not exist.</exception>
    /// <exception cref="InvalidDataException">The CUE sheet is malformed or contains no tracks.</exception>
    public static void EncodeCd(
        string cuePath,
        string chdPath,
        uint hunkBytes = CdConstants.FramesPerHunk * CdConstants.FrameSize,
        uint unitBytes = CdConstants.FrameSize,
        IReadOnlyList<uint>? codecTags = null,
        ChdEncodeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(cuePath);
        if (unitBytes != CdConstants.FrameSize)
            throw new ArgumentException(
                $"unitBytes ({unitBytes}) must be the CD frame size ({CdConstants.FrameSize})"
            );

        ValidateHunkSize(hunkBytes, unitBytes);

        codecTags ??= [CodecTags.Zlib];

        // 1. Parse the image descriptor (CUE, GDI, ISO or TOC)
        var toc = CdImageParser.Parse(cuePath);
        if (toc.Tracks.Count == 0)
            throw new InvalidDataException($"{Path.GetExtension(cuePath)} file contains no tracks");

        // 2. Pad each track to a 4-frame boundary and assign logical frame positions
        ulong totalFrames = 0;
        for (var i = 0; i < toc.Tracks.Count; i++)
        {
            var track = toc.Tracks[i];
            var extraFrames =
                (CdConstants.TrackPadding - track.Frames % CdConstants.TrackPadding)
                % CdConstants.TrackPadding;
            track.PaddedFrames = track.Frames + extraFrames;
            track.LogicalFrameStart = (long)totalFrames;
            totalFrames += (ulong)track.PaddedFrames;
            toc.Tracks[i] = track;
        }

        if (totalFrames == 0)
            throw new InvalidDataException(
                "CD image contains no data (the track files are empty or shorter than one CD sector)"
            );

        var logicalBytes = totalFrames * CdConstants.FrameSize;
        var framesPerHunk = (int)(hunkBytes / CdConstants.FrameSize);

        // 3. Build metadata entries (track entries + any user-supplied entries)
        var metadataEntries = MetadataWriter.BuildCdMetadataEntries(toc);
        if (options?.Metadata is { Count: > 0 } userMetadata)
            metadataEntries.AddRange(userMetadata);

        // 4. Parallel pipeline: the producer performs track-aware reads from the BIN file(s)
        // (only the producer thread touches the source files), workers compress, and the
        // single consumer writes blocks and map entries in hunk order
        var sourceFiles = new Dictionary<string, FileStream>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        try
        {
            EncodeCore(
                chdPath,
                hunkBytes,
                unitBytes,
                codecTags,
                options,
                logicalBytes,
                metadataEntries,
                (hunkIndex, buffer) =>
                    ReadCdHunk(hunkIndex, buffer, toc, framesPerHunk, totalFrames, sourceFiles),
                cancellationToken
            );
        }
        finally
        {
            foreach (var file in sourceFiles.Values)
                file.Dispose();
        }
    }

    /// <summary>
    ///     Re-compresses an existing CHD file into a new CHD (chdman <c>copy</c> / CHDlite
    ///     <c>ChdArchiver::copy</c> parity): every hunk of the source is read (through its parent
    ///     when the source is a child) and re-encoded with the target codec list. All metadata
    ///     entries of the source are cloned into the output. The output uses the source's hunk and
    ///     unit sizes. Runs through the same parallel producer→worker→consumer pipeline as
    ///     <see
    ///         cref="EncodeRaw(System.IO.Stream, string, uint, uint, System.Collections.Generic.IReadOnlyList{uint}, ChdEncodeOptions, System.Threading.CancellationToken)" />
    ///     ,
    ///     so output is byte-identical regardless of the worker count.
    /// </summary>
    /// <remarks>
    ///     Legacy CD/GD-ROM metadata tags (<c>CHCD</c>, <c>CHTR</c>, <c>CHGT</c>) are automatically
    ///     upgraded to their modern equivalents (<c>CHT2</c>, <c>CHGD</c>) during the copy, matching
    ///     MAME chdman's <c>copy</c> command behavior. For legacy GD-ROMs (<c>CHGT</c>), CDDA audio
    ///     tracks are byte-swapped from little-endian to big-endian during the copy. Set
    ///     <see cref="ChdEncodeOptions.NoMetadataUpgrade" /> to <c>true</c> to preserve legacy tags.
    /// </remarks>
    /// <param name="sourcePath">Path of the source CHD file (V1-V5, standalone or child).</param>
    /// <param name="chdPath">Path of the output .chd file (created/overwritten).</param>
    /// <param name="codecTags">
    ///     The codec tags for the output, tried per hunk in order (default
    ///     zlib; the single tag <see cref="CodecTags.None" /> produces an uncompressed CHD).
    /// </param>
    /// <param name="options">
    ///     Optional encoding configuration. <see cref="ChdEncodeOptions.SourceParentPath" />
    ///     supplies the parent of a child source; <see cref="ChdEncodeOptions.ParentPath" /> creates the
    ///     output as a delta child of a different parent (chdman <c>-op</c>).
    /// </param>
    /// <param name="cancellationToken">
    ///     Cancels the copy; <see cref="OperationCanceledException" />
    ///     is thrown when cancellation is requested.
    /// </param>
    /// <exception cref="IOException">The source (or its parent) cannot be opened.</exception>
    public static void Copy(
        string sourcePath,
        string chdPath,
        IReadOnlyList<uint>? codecTags = null,
        ChdEncodeOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        options ??= new ChdEncodeOptions();

        var openErr = ChdFile.Open(sourcePath, options.SourceParentPath, out var source, cancellationToken);
        if (openErr != ChdError.Chderrnone || source == null)
            throw new IOException(
                $"Cannot open source CHD '{sourcePath}' ({openErr.GetMessage()} ({openErr}))"
            );

        using (source)
        {
            var sourceHunkBytes = source.HunkBytes;
            var unitBytes = source.UnitBytes;
            var sourceLogicalBytes = source.TotalBytes;

            // chdman.cpp:2426 get_compression_defaults — per-type defaults when -c omitted
            codecTags ??= GetDefaultCopyCodecs(source);

            // chdman.cpp:1331 parse_hunk_size for copy: required_granularity=input.unit, default=input.hunk
            // plus chdman.cpp:2476 factor check
            ChdHeaderInfo? parentHeader = null;
            if (options.ParentPath is { Length: > 0 } outParentPath)
            {
                var perr = Chd.ReadHeader(outParentPath, out var phdr);
                if (perr == ChdError.Chderrnone)
                    parentHeader = phdr;
            }

            uint hunkBytes;
            var hunkExplicit = options.HunkBytes.HasValue;
            if (hunkExplicit)
            {
                hunkBytes = options.HunkBytes!.Value;
                if (parentHeader != null && parentHeader.HunkBytes != hunkBytes)
                    throw new ArgumentException(
                        $"Specified hunk size {hunkBytes} bytes does not match output parent CHD hunk size {parentHeader.HunkBytes} bytes"
                    );
            }
            else if (parentHeader != null)
            {
                hunkBytes = parentHeader.HunkBytes;
            }
            else
            {
                hunkBytes = sourceHunkBytes;
            }

            ValidateHunkSize(hunkBytes, unitBytes);

            if (parentHeader != null && parentHeader.UnitBytes != unitBytes)
                throw new ArgumentException(
                    $"Output parent CHD unit size {parentHeader.UnitBytes} bytes does not match source unit size {unitBytes} bytes"
                );

            // chdman.cpp:2476 factor check: hunk must be multiple or factor of input hunk
            if (hunkBytes % sourceHunkBytes != 0 && sourceHunkBytes % hunkBytes != 0)
                throw new ArgumentException(
                    "Hunk size is not a whole multiple or factor of input hunk size"
                );

            // parse_input_start_end parity for copy (chdman.cpp:2467): slice within logical_bytes
            var sliceStart = options.InputStartBytes;
            var sliceLength = options.InputLengthBytes;
            if (sliceStart < 0)
                throw new ArgumentOutOfRangeException(nameof(options.InputStartBytes), "InputStartBytes must be >= 0");
            if (sliceLength is < 0)
                throw new ArgumentOutOfRangeException(nameof(options.InputLengthBytes),
                    "InputLengthBytes must be >= 0");

            var startBytes = (ulong)sliceStart;
            if (startBytes > sourceLogicalBytes)
                throw new ArgumentException(
                    $"Input start offset {startBytes} is beyond end of input ({sourceLogicalBytes})");

            ulong logicalBytes;
            if (sliceLength.HasValue)
            {
                logicalBytes = (ulong)sliceLength.Value;
                if (startBytes + logicalBytes > sourceLogicalBytes)
                    throw new ArgumentException(
                        $"Input length {logicalBytes} is larger than available input from start offset ({sourceLogicalBytes - startBytes} bytes)"
                    );
            }
            else
            {
                logicalBytes = sourceLogicalBytes - startBytes;
            }

            // Clone metadata from the source, upgrading legacy CD/GD-ROM tags unless opted out.
            // chdman's copy command skips legacy CHCD/CHTR/CHGT entries and re-writes the TOC
            // in modern CHT2/CHGD format using the parsed track information.
            var metadataEntries = new List<MetadataEntry>();
            var upgradeMetadata = !options.NoMetadataUpgrade;
            var hasLegacyCdMetadata = false;
            var isLegacyGdRom = false;

            foreach (var m in source.Metadata)
            {
                var tag = MetadataWriter.TagFromString(m.Tag);

                if (upgradeMetadata && MetadataWriter.IsLegacyCdMetadata(tag))
                {
                    // Detect legacy CD/GD metadata tags and schedule for upgrade
                    hasLegacyCdMetadata = true;
                    if (MetadataWriter.IsLegacyGdRomMetadata(tag))
                        isLegacyGdRom = true;

                    continue; // skip - do NOT clone legacy tag
                }

                // Clone everything else verbatim
                metadataEntries.Add(
                    new MetadataEntry
                    {
                        Tag = tag,
                        Flags = m.Flags,
                        Payload = m.Data
                    }
                );
            }

            // If legacy CD/GD metadata was found, re-write in modern format using parsed tracks
            // (appended after the cloned entries, matching chdman's do_copy metadata order).
            if (hasLegacyCdMetadata)
            {
                if (source.Tracks is not { Count: > 0 } tracks)
                    throw new InvalidDataException(
                        "Legacy CD/GD track metadata could not be parsed for metadata upgrade"
                    );

                var toc = BuildTocFromTracks(tracks, source.IsGdRom);
                var modernEntries = MetadataWriter.BuildCdMetadataEntries(toc);
                metadataEntries.AddRange(modernEntries);
            }

            if (options.Metadata is { Count: > 0 } userMetadata)
                metadataEntries.AddRange(userMetadata);

            // Slice-aware reader (chdman copy supports -isb/-ish/-ib/-ih slicing and -hs override)
            Func<uint, byte[], int> readHunk;
            if (isLegacyGdRom)
            {
                var cdTracks = source.Tracks;
                readHunk = (hunkIndex, buffer) =>
                {
                    var byteOffset = (ulong)hunkIndex * hunkBytes;
                    var offset = startBytes + byteOffset;
                    if (offset >= startBytes + logicalBytes)
                        return 0;
                    var remaining = logicalBytes - byteOffset;
                    var toRead = (int)Math.Min(hunkBytes, remaining);
                    Array.Clear(buffer, 0, buffer.Length);
                    var err = source.Read(offset, buffer, 0, toRead);
                    if (err != ChdError.Chderrnone)
                        throw BuildSourceReadFailure(source, hunkIndex, err);

                    if (toRead > 0)
                    {
                        var firstFrame = (long)(offset / CdConstants.FrameSize);
                        SwapCdda16PerTrack(
                            buffer,
                            toRead,
                            firstFrame,
                            cdTracks
                        );
                    }

                    return toRead;
                };
            }
            else
                readHunk = (hunkIndex, buffer) =>
                {
                    var offset = startBytes + (ulong)hunkIndex * hunkBytes;
                    if (offset >= startBytes + logicalBytes)
                        return 0;
                    var remaining = logicalBytes - (ulong)hunkIndex * hunkBytes;
                    var toRead = (int)Math.Min(hunkBytes, remaining);
                    Array.Clear(buffer, 0, buffer.Length);
                    var err = source.Read(offset, buffer, 0, toRead);
                    if (err != ChdError.Chderrnone)
                        throw BuildSourceReadFailure(source, hunkIndex, err);

                    return toRead;
                };

            EncodeCore(
                chdPath,
                hunkBytes,
                unitBytes,
                codecTags,
                options,
                logicalBytes,
                metadataEntries,
                readHunk,
                cancellationToken
            );
        }
    }

    /// <summary>
    ///     Builds the exception for a failed source-hunk read in <see cref="Copy" />, naming the
    ///     hunk's codec and the codec-level diagnostic (CRC mismatch, codec error, I/O failure)
    ///     recorded while the hunk was read. chdman reports the underlying read/decode failure; a
    ///     bare error code hid whether the source was corrupt or the disk failed.
    /// </summary>
    /// <param name="source">The source CHD being copied.</param>
    /// <param name="hunkIndex">The source hunk index that failed.</param>
    /// <param name="err">The error returned by the source read.</param>
    /// <returns>An exception describing the failed hunk.</returns>
    private static InvalidDataException BuildSourceReadFailure(
        ChdFile source,
        uint hunkIndex,
        ChdError err
    )
    {
        var detail = ChdDiagnostics.TakeDetail();
        var codec = hunkIndex < source.HunkCount ? source.GetHunkCodecName(hunkIndex) : "unknown";

        var message =
            $"Failed to read hunk {hunkIndex} from source CHD ({codec}): {err.GetMessage()} ({err})";
        if (!string.IsNullOrWhiteSpace(detail))
            message += $" - {detail}";

        return new InvalidDataException(message);
    }

    /// <summary>
    ///     Replicates chdman's compressor work-buffer "stale tail" behavior for byte parity:
    ///     <para>
    ///         chd_file_compressor::async_read (chd.cpp) double-buffers the hunk stream: it reads
    ///         WORK_BUFFER_HUNKS/2 (128) hunks per pass into one of two halves of a
    ///         WORK_BUFFER_HUNKS (256) hunk circular buffer. When the logical size is not a whole
    ///         multiple of the hunk size, the final read is truncated in the middle of the last hunk;
    ///         the remaining tail (hunkBytes − realBytes) of that hunk's buffer slot still holds the
    ///         previous pass's data for the same slot — the tail of source hunk
    ///         (R−3)·128 + (lastHunk mod 128), where R = ⌈hunkCount / 128⌉ — and chdman compresses the
    ///         whole buffer including that stale tail. (Files of ≤ 256 hunks never reuse a buffer
    ///         half, so there the tail is genuinely zero.)
    ///     </para>
    ///     <para>
    ///         CHDSharp zero-fills partial final hunks (correct data, but not byte-identical to
    ///         chdman). This wrapper reproduces chdman's deterministic stale tail from the same
    ///         hunk stream the encoder feeds on. The returned read count (and therefore the raw
    ///         SHA-1) is unchanged: like chdman (which hashes only the bytes actually read), only the
    ///         real bytes are folded into the SHA-1.
    ///     </para>
    /// </summary>
    private static Func<uint, byte[], int> ApplyChdmanWorkBufferTail(
        Func<uint, byte[], int> readHunk,
        uint hunkCount,
        uint hunkBytes,
        ulong logicalBytes
    )
    {
        var lastHunk = hunkCount - 1;
        var realBytes = (int)(logicalBytes - (ulong)lastHunk * hunkBytes);
        if (hunkCount <= 256 || realBytes >= (int)hunkBytes)
            return readHunk;

        // R = number of 128-hunk read passes; the stale bytes come from pass R−2 (same buffer
        // half), which at the last hunk's slot held hunk (R−3)·128 + (lastHunk mod 128).
        var readCount = (hunkCount + 127) / 128;
        var staleHunk = (readCount - 3) * 128 + lastHunk % 128;
        var tailOffset = realBytes;
        var tailLength = (int)hunkBytes - realBytes;

        // Lazy capture: readHunk may be stateful (the raw stream reader replays chdman's 256-hunk
        // work buffer), so it must never be called out of order. The pipeline reads hunks strictly
        // in ascending order and staleHunk (= lastHunk − 256) always precedes lastHunk, so the
        // stale slot content is captured when that hunk passes through the wrapper instead of via
        // an eager pre-read (which used to fast-forward the ring and served every later hunk from
        // a stale window near EOF, collapsing the whole image into SELF references).
        var stale = new byte[hunkBytes];
        var staleCaptured = false;
        return (hunkIndex, buffer) =>
        {
            var bytes = readHunk(hunkIndex, buffer);
            if (hunkIndex == staleHunk)
            {
                Buffer.BlockCopy(buffer, 0, stale, 0, (int)hunkBytes);
                staleCaptured = true;
            }

            if (hunkIndex == lastHunk && staleCaptured)
                Array.Copy(stale, tailOffset, buffer, tailOffset, tailLength);
            return bytes;
        };
    }

    /// <summary>
    ///     Returns chdman's <c>get_compression_defaults</c> (<c>chdman.cpp:2426</c>) for <c>copy</c> when
    ///     <c>-c</c> is omitted: HD/DVD → <c>lzma,zlib,huff,flac</c>, LD → <c>avhu</c>, CD/GD → <c>cdlz,cdzl,cdfl</c>,
    ///     else RAW → <c>lzma,zlib,huff,flac</c>.
    /// </summary>
    private static IReadOnlyList<uint> GetDefaultCopyCodecs(ChdFile source)
    {
        // check_is_hd / check_is_dvd first (both → s_default_hd_compression)
        if (source.IsHdd || source.IsDvd)
            return [CodecTags.Lzma, CodecTags.Zlib, CodecTags.Huff, CodecTags.Flac];

        // check_is_av (laserdisc) via AVAV metadata presence
        foreach (var m in source.Metadata)
            if (string.Equals(m.Tag, "AVAV", StringComparison.Ordinal))
                return [CodecTags.Avhu];

        // check_is_cd / check_is_gd
        if (source.IsCd || source.IsGdRom)
            return [CodecTags.Cdlz, CodecTags.Cdzl, CodecTags.Cdfl];

        return [CodecTags.Lzma, CodecTags.Zlib, CodecTags.Huff, CodecTags.Flac];
    }

    /// <summary>
    ///     Builds a <see cref="CdToc" /> from parsed <see cref="ChdTrackInfo" /> records, converting
    ///     the CHDSharpLib track model to the CHDSharpEncoder track model for metadata generation.
    /// </summary>
    private static CdToc BuildTocFromTracks(IReadOnlyList<ChdTrackInfo> tracks, bool isGdRom)
    {
        var toc = new CdToc();
        if (isGdRom)
            toc.Flags |= CdTocFlags.GdRom;

        foreach (var src in tracks)
        {
            var track = new CdTrack
            {
                Number = src.TrackNumber,
                TrackType = (int)src.TrackType,
                SubType = (int)src.SubType,
                DataSize = src.DataSize,
                SubSize = src.SubSize,
                Frames = src.Frames,
                Pregap = src.PreGap,
                Postgap = src.PostGap,
                PgType = (int)src.PreGapType,
                PgSub = (int)src.PreGapSubType,
                PgDataSize = src.PreGapDataSize,
                PadFrames = src.PadFrames,
                LogicalFrameStart = (long)src.StartFrame,
                PaddedFrames = src.Frames + src.ExtraFrames
            };
            toc.Tracks.Add(track);
        }

        return toc;
    }

    /// <summary>
    ///     Shared encoding core used by
    ///     <see
    ///         cref="EncodeRaw(System.IO.Stream, string, uint, uint, System.Collections.Generic.IReadOnlyList{uint}, ChdEncodeOptions, System.Threading.CancellationToken)" />
    ///     ,
    ///     <see cref="EncodeCd" /> and <see cref="Copy" />: writes the header, runs the parallel
    ///     hunk pipeline over <paramref name="readHunk" />, then writes metadata and the compressed
    ///     map and patches the header hashes. The single tag <see cref="CodecTags.None" /> diverts to
    ///     the uncompressed map writer (<see cref="EncodeUncompressed" />).
    /// </summary>
    /// <param name="chdPath">Path of the output .chd file.</param>
    /// <param name="hunkBytes">Hunk size in bytes.</param>
    /// <param name="unitBytes">Unit size in bytes.</param>
    /// <param name="codecTags">The codec tags (never null).</param>
    /// <param name="options">Optional encoding configuration.</param>
    /// <param name="logicalBytes">The logical (uncompressed) image size in bytes.</param>
    /// <param name="metadataEntries">Metadata entries to write before the map.</param>
    /// <param name="readHunk">
    ///     Reads hunk <c>hunkIndex</c> into <c>buffer</c> (exactly
    ///     <c>hunkBytes</c> bytes; the tail of a partial final hunk must be zero-filled) and returns
    ///     the number of valid bytes to fold into the raw SHA-1.
    /// </param>
    /// <param name="cancellationToken">Cancels the encode.</param>
    private static void EncodeCore(
        string chdPath,
        uint hunkBytes,
        uint unitBytes,
        IReadOnlyList<uint> codecTags,
        ChdEncodeOptions? options,
        ulong logicalBytes,
        IReadOnlyList<MetadataEntry> metadataEntries,
        Func<uint, byte[], int> readHunk,
        CancellationToken cancellationToken
    )
    {
        if (codecTags is [CodecTags.None])
        {
            EncodeUncompressed(
                chdPath,
                hunkBytes,
                unitBytes,
                options,
                logicalBytes,
                metadataEntries,
                readHunk,
                cancellationToken
            );
            return;
        }

        var codecs = ChdCodecs.CreateAll(codecTags, hunkBytes);

        var hunkCount64 = logicalBytes / hunkBytes + (logicalBytes % hunkBytes != 0 ? 1UL : 0UL);
        if (hunkCount64 == 0)
            throw new InvalidDataException("Input image contains no data (0 bytes).");
        if (hunkCount64 > uint.MaxValue)
            throw new InvalidDataException(
                $"Hunk count ({hunkCount64}) exceeds the maximum supported value ({uint.MaxValue})."
            );

        var hunkCount = (uint)hunkCount64;
        var entries = new MapEntry[hunkCount];
        using var sha1 = new Sha1();
        var selfMap = new Dictionary<string, uint>((int)hunkCount, StringComparer.Ordinal);
        using var parentMap = options?.ParentPath is { Length: > 0 } parentPath
            ? new ParentMap(parentPath, hunkBytes, unitBytes)
            : null;
        var processor = new HunkProcessor(
            hunkBytes,
            codecTags,
            options?.TaskCount ?? Chd.TaskCount
        );
        readHunk = ApplyChdmanWorkBufferTail(readHunk, hunkCount, hunkBytes, logicalBytes);

        using var fs = new FileStream(
            chdPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None
        );
        var header = ChdHeaderV5.CreateRaw(codecTags.ToArray(), logicalBytes, hunkBytes, unitBytes);
        if (parentMap != null)
            header.ParentSha1 = parentMap.ParentSha1;

        header.WriteToStream(fs);

        // Metadata lives right after the header, before the compressed hunk data — chdman
        // appends metadata via file_append() before compressing any hunks, so byte parity
        // requires this order (the header's metaoffset is patched below).
        long? metaOffset = null;
        if (metadataEntries.Count > 0)
            metaOffset = MetadataWriter.WriteCdMetadata(fs, metadataEntries);

        var currentOffset = RunCompressionPipeline(
            processor,
            hunkCount,
            readHunk,
            sha1,
            entries,
            selfMap,
            fs,
            codecs,
            options,
            hunkBytes,
            parentMap,
            cancellationToken
        );

        var rawSha1 = sha1.Finish();

        var compressedMap = MapCompressor.Compress(entries, hunkCount, hunkBytes, unitBytes);
        var mapOffset = (ulong)currentOffset;

        fs.Write(compressedMap, 0, compressedMap.Length);

        // Patch header: mapoffset at byte 40, metaoffset at byte 48
        var patchW = new BigEndianWriter();
        patchW.WriteU64(mapOffset);
        fs.Position = 40;
        fs.Write(patchW.ToArray(), 0, 8);

        if (metaOffset.HasValue)
        {
            patchW = new BigEndianWriter();
            patchW.WriteU64((ulong)metaOffset.Value);
            fs.Position = 48;
            fs.Write(patchW.ToArray(), 0, 8);
        }

        // Patch rawsha1 at byte 64
        fs.Position = 64;
        fs.Write(rawSha1, 0, 20);

        // Patch sha1 (combined raw+meta; with no metadata: SHA1(rawSha1))
        var combinedSha1 =
            metadataEntries.Count > 0
                ? MetadataWriter.ComputeCombinedSha1(rawSha1, metadataEntries)
                : Sha1.Compute(rawSha1);
        fs.Position = 84;
        fs.Write(combinedSha1, 0, 20);
    }

    /// <summary>
    ///     Writes an uncompressed CHD (<c>-c none</c>) with chdman's exact layout: header with
    ///     mapoffset at 124 (right after the header), the V5 raw map (one big-endian u32 hunk index
    ///     per hunk; 0 = not stored, reads as zeroes or from the parent), metadata between the map
    ///     and the data, and each non-zero hunk stored raw at a hunk-aligned offset in hunk order.
    ///     All-zero hunks are not stored. Like chdman, no SHA-1 is written for uncompressed CHDs
    ///     (there is nothing to verify); the header hash fields stay zero.
    /// </summary>
    private static void EncodeUncompressed(
        string chdPath,
        uint hunkBytes,
        uint unitBytes,
        ChdEncodeOptions? options,
        ulong logicalBytes,
        IReadOnlyList<MetadataEntry> metadataEntries,
        Func<uint, byte[], int> readHunk,
        CancellationToken cancellationToken
    )
    {
        var hunkCount64 = logicalBytes / hunkBytes + (logicalBytes % hunkBytes != 0 ? 1UL : 0UL);
        if (hunkCount64 == 0)
            throw new InvalidDataException("Input image contains no data (0 bytes).");
        if (hunkCount64 > uint.MaxValue)
            throw new InvalidDataException(
                $"Hunk count ({hunkCount64}) exceeds the maximum supported value ({uint.MaxValue})."
            );

        var hunkCount = (uint)hunkCount64;

        // chdman parity: the compressed hunk data (not the SHA-1) keeps the stale work-buffer
        // tail in a partial final hunk; replicate it for the uncompressed store as well
        readHunk = ApplyChdmanWorkBufferTail(readHunk, hunkCount, hunkBytes, logicalBytes);

        ChdFile? parent = null;
        if (options?.ParentPath is { Length: > 0 } parentPath)
        {
            var perr = ChdFile.Open(parentPath, out parent, cancellationToken);
            if (perr != ChdError.Chderrnone || parent == null)
                throw new IOException(
                    $"Unable to open parent CHD '{parentPath}' ({perr.GetMessage()} ({perr}))"
                );

            if (parent.HunkBytes != hunkBytes || parent.UnitBytes != unitBytes)
            {
                parent.Dispose();
                throw new ArgumentException(
                    $"Parent CHD hunk/unit size mismatch: parent is {parent.HunkBytes}/{parent.UnitBytes} bytes, "
                    + $"requested {hunkBytes}/{unitBytes} bytes."
                );
            }
        }

        using var fs = new FileStream(
            chdPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None
        );
        using (parent)
        {
            var header = ChdHeaderV5.CreateRaw(
                new[] { CodecTags.None },
                logicalBytes,
                hunkBytes,
                unitBytes
            );
            if (parent != null)
                header.ParentSha1 = parent.Sha1;

            header.WriteToStream(fs);

            // the raw map lives right after the header (mapoffset = 124): one big-endian
            // u32 per hunk holding the hunk index of the stored data (offset / hunkBytes);
            // entry 0 means "not stored" (zero-fill, or the parent's same-index hunk)
            var map = new byte[hunkCount * 4];
            fs.Write(map, 0, map.Length);

            // metadata between the map and the data (chdman writes metadata before compression)
            long? metaOffset = null;
            if (metadataEntries.Count > 0)
                metaOffset = MetadataWriter.WriteCdMetadata(fs, metadataEntries);

            var buffer = new byte[hunkBytes];
            for (uint h = 0; h < hunkCount; h++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Clear(buffer, 0, buffer.Length);
                readHunk(h, buffer);

                // all-zero hunks are not stored (entry stays 0)
                if (buffer.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                {
                    ReportNoneHunkProgress(options, h, hunkCount, hunkBytes, 0);
                    continue;
                }

                // align the append to a hunk boundary and compute the hunk index
                var aligned = (fs.Position + hunkBytes - 1) / hunkBytes * hunkBytes;
                if (aligned != fs.Position)
                    fs.Position = aligned;

                var entry = (uint)(fs.Position / hunkBytes);
                map[h * 4] = (byte)(entry >> 24);
                map[h * 4 + 1] = (byte)(entry >> 16);
                map[h * 4 + 2] = (byte)(entry >> 8);
                map[h * 4 + 3] = (byte)entry;

                fs.Write(buffer, 0, buffer.Length);
                ReportNoneHunkProgress(options, h, hunkCount, hunkBytes, (int)hunkBytes);
            }

            // write the map back at its offset (124)
            fs.Position = ChdHeaderV5.Length;
            fs.Write(map, 0, map.Length);

            // Patch header: metaoffset at byte 48 (mapoffset is already 124 from CreateRaw;
            // rawsha1/sha1 stay zero, exactly like chdman's uncompressed output)
            if (metaOffset.HasValue)
            {
                var patchW = new BigEndianWriter();
                patchW.WriteU64((ulong)metaOffset.Value);
                fs.Position = 48;
                fs.Write(patchW.ToArray(), 0, 8);
            }
        }
    }

    /// <summary>Reports per-hunk progress for the uncompressed encode path.</summary>
    private static void ReportNoneHunkProgress(
        ChdEncodeOptions? options,
        uint hunkIndex,
        uint hunkCount,
        uint hunkBytes,
        int storedBytes
    )
    {
        if (options?.HunkCompleted is not { } callback)
            return;

        callback(
            new HunkProgress(
                hunkIndex,
                hunkCount,
                (int)hunkBytes,
                storedBytes,
                MapEntry.CompressionNone,
                "none",
                storedBytes / (double)hunkBytes
            )
        );
    }

    /// <summary>
    ///     Reads hunk <paramref name="hunkIndex" /> of a CD image: track-aware reads from the
    ///     BIN/WAV file(s), zero-filled padding frames, and little-endian→big-endian audio swapping.
    ///     The full padded buffer is what gets compressed and CRC-16'd; only the valid frames (all
    ///     of them except the last hunk's excess zero padding past <paramref name="totalFrames" />)
    ///     are folded into the raw SHA-1, matching chdman.
    /// </summary>
    private static int ReadCdHunk(
        uint hunkIndex,
        byte[] buffer,
        CdToc toc,
        int framesPerHunk,
        ulong totalFrames,
        Dictionary<string, FileStream> files
    )
    {
        var hunkStartFrame = hunkIndex * framesPerHunk;
        for (var f = 0; f < framesPerHunk; f++)
        {
            var frame = hunkStartFrame + f;
            if (frame >= (long)totalFrames)
                break;

            var trackIndex = FindTrackIndexContainingFrame(toc, frame);
            var track = toc.Tracks[trackIndex];
            var frameInTrack = (int)(frame - track.LogicalFrameStart);

            // frames past the track's data region (hunk padding) are not backed by the source file
            if (frameInTrack >= track.Frames)
                continue;

            // chdman computes the zero-filled pad region as splitTrackStart - padFrames at an
            // unsigned offset from the track's start (chdman.cpp:471-472). A pad larger than the
            // track itself wraps below the track's start, so the region is unreachable and every
            // frame is read from the source file instead - never a fully zeroed track.
            var splitStart = track.Frames - track.SplitFrames;
            var padStart = splitStart - track.PadFrames;
            if (
                track.PadFrames > 0
                && padStart >= 0
                && frameInTrack >= padStart
                && frameInTrack < splitStart
            )
                continue;

            // the BIN file stores datasize+subsize bytes per sector (no subcode → 2352);
            // the remainder of the 2448-byte CHD frame stays zero-filled. MAME's physical read
            // path reads every track sector (pregap included) at the track's file offset
            // (cdrom.cpp read_partial_sector, phys=true), so the pregap frames are read from
            // the file exactly like data frames.
            var binFrameSize = track.DataSize + track.SubSize;
            var sourceFileName = track.FileName!;
            long sourceOffset;
            var splitPregapNote = string.Empty;

            // Redump multi-cue GD-ROMs move a pregap onto the end of the previous track as a
            // split region: physically those sectors are the start of the NEXT track's file, so
            // they are read from there - without this track's file offset, and with this track's
            // audio swap - exactly like MAME's chd_cd_compressor::read_data.
            if (
                track.SplitFrames > 0
                && frameInTrack >= splitStart
                && trackIndex + 1 < toc.Tracks.Count
            )
            {
                var nextTrack = toc.Tracks[trackIndex + 1];
                if (nextTrack.FileName is { } nextFileName)
                {
                    sourceFileName = nextFileName;
                    splitPregapNote =
                        $" (split pregap region read from track {nextTrack.Number}'s file)";
                }

                sourceOffset = (long)(frameInTrack - splitStart) * binFrameSize;
            }
            else
            {
                sourceOffset = track.FileOffset + (long)frameInTrack * binFrameSize;
            }

            var file = GetSourceFile(files, sourceFileName);
            file.Position = sourceOffset;
            var bytesRead = file.Read(buffer, f * CdConstants.FrameSize, binFrameSize);
            if (bytesRead != binFrameSize)
            {
                // A short read means the image ends before the sheet's layout does. Name the
                // track, frame and byte range so the truncated file is identifiable without
                // guessing (the old message only carried the file name).
                throw new InvalidDataException(
                    $"Unexpected end of file [{sourceFileName}]{splitPregapNote}: "
                        + $"track {track.Number}, frame {frameInTrack} (logical frame {frame}), "
                        + $"source offset 0x{sourceOffset:X} ({sourceOffset}), "
                        + $"sector size {binFrameSize}: "
                        + $"needed {binFrameSize} bytes but read {bytesRead}; "
                        + $"the file is {file.Length} bytes long, shorter than the source layout declares."
                );
            }

            // audio sectors are little-endian in BIN files; swap to big-endian for CHD
            if (track.Swap)
                SwapPairs(buffer, f * CdConstants.FrameSize, track.DataSize);
        }

        // hash only the valid frames; the last hunk's excess zero padding is stored (and
        // CRC-16'd) but must not be folded into the raw SHA-1, exactly like ReadSourceHunk
        var validFrames = (long)totalFrames - hunkStartFrame;
        if (validFrames > framesPerHunk)
            validFrames = framesPerHunk;

        if (validFrames < 0)
            validFrames = 0;

        return (int)(validFrames * CdConstants.FrameSize);
    }

    /// <summary>
    ///     Runs the compression pipeline for one encode. The consumer callback appends compressed
    ///     blocks to <paramref name="fs" /> in hunk order; offsets and the dedup map advance in the
    ///     same order, so the output is byte-identical to the sequential path.
    /// </summary>
    /// <returns>The byte offset just past the last compressed block (the map's base offset).</returns>
    /// <remarks>
    ///     <paramref name="fs" /> and <paramref name="parentMap" /> are owned by the caller and
    ///     disposed only after this method returns (<see cref="HunkProcessor.CompressAll" /> is
    ///     synchronous), so the consumer closure never outlives them.
    /// </remarks>
    private static long RunCompressionPipeline(
        HunkProcessor processor,
        uint hunkCount,
        Func<uint, byte[], int> readHunk,
        Sha1 sha1,
        MapEntry[] entries,
        Dictionary<string, uint> selfMap,
        Stream fs,
        IReadOnlyList<IChdCodec> codecs,
        ChdEncodeOptions? options,
        uint hunkBytes,
        ParentMap? parentMap,
        CancellationToken cancellationToken
    )
    {
        var currentOffset = fs.Position;
        processor.CompressAll(
            hunkCount,
            readHunk,
            sha1,
            result =>
                ConsumeHunk(
                    result,
                    entries,
                    selfMap,
                    fs,
                    ref currentOffset,
                    codecs,
                    options,
                    hunkCount,
                    hunkBytes,
                    parentMap
                ),
            cancellationToken
        );
        return currentOffset;
    }

    /// <summary>
    ///     Single-consumer hunk sink, invoked by the pipeline in hunk order: performs SELF-dedup
    ///     (the map is only ever updated with already-consumed hunks, so references never chain),
    ///     then parent-hunk dedup against <paramref name="parentMap" /> (chdman priority: a hunk
    ///     found in the same image is a SELF reference; otherwise a matching parent unit becomes
    ///     a PARENT reference), assigns the sequential file offset, appends the block to the
    ///     output, and reports progress.
    /// </summary>
    private static void ConsumeHunk(
        HunkResult result,
        MapEntry[] entries,
        Dictionary<string, uint> selfMap,
        Stream output,
        ref long currentOffset,
        IReadOnlyList<IChdCodec> codecs,
        ChdEncodeOptions? options,
        uint hunkCount,
        uint hunkBytes,
        ParentMap? parentMap
    )
    {
        var sha1Hex = Convert.ToHexString(result.Sha1);
        MapEntry entry;
        var data = result.Data;
        if (selfMap.TryGetValue(sha1Hex, out var sourceHunk))
        {
            entry = new MapEntry
            {
                Compression = MapEntry.CompressionSelf,
                CompLength = 0,
                Offset = sourceHunk,
                Crc16 = 0
            };
            data = null;
        }
        else if (
            parentMap != null
            && parentMap.TryGetParentUnit(result.Crc16, sha1Hex, out var parentUnit)
        )
        {
            // the parent reference stores the matching unit index (0-based in units), which
            // the reader resolves against the parent; nothing is appended to this file
            entry = new MapEntry
            {
                Compression = MapEntry.CompressionParent,
                CompLength = 0,
                Offset = parentUnit,
                Crc16 = 0
            };
            data = null;
        }
        else
        {
            entry = new MapEntry
            {
                Compression = result.Compression,
                CompLength = result.CompLength,
                Offset = (ulong)currentOffset,
                Crc16 = result.Crc16
            };
            selfMap[sha1Hex] = result.HunkIndex;
        }

        entries[result.HunkIndex] = entry;
        if (data != null)
        {
            output.Write(data, 0, (int)result.CompLength);
            currentOffset += result.CompLength;
        }

        ReportHunkProgress(options, codecs, entry, result.HunkIndex, hunkCount, hunkBytes);
    }

    private static int FindTrackIndexContainingFrame(CdToc toc, long frame)
    {
        for (var index = 0; index < toc.Tracks.Count; index++)
        {
            var track = toc.Tracks[index];
            if (
                frame >= track.LogicalFrameStart
                && frame < track.LogicalFrameStart + track.PaddedFrames
            )
                return index;
        }

        throw new InvalidDataException($"Frame {frame} falls outside all tracks");
    }

    private static FileStream GetSourceFile(Dictionary<string, FileStream> files, string fileName)
    {
        if (files.TryGetValue(fileName, out var existing))
            return existing;

        var file = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        files.Add(fileName, file);
        return file;
    }

    private static void SwapPairs(byte[] buffer, int offset, int length)
    {
        for (var i = 0; i < length; i += 2)
            (buffer[offset + i], buffer[offset + i + 1]) = (
                buffer[offset + i + 1],
                buffer[offset + i]
            );
    }

    /// <summary>
    ///     Byte-swaps (little-endian) the 16-bit CDDA audio samples of a data chunk. For legacy
    ///     GD-ROMs (<c>CD_FLAG_GDROMLE</c>) whose AUDIO track data is stored little-endian, each
    ///     16-bit sample byte pair must be reversed. Only the first <paramref name="sectorBytes" />
    ///     bytes of each frame are swapped, leaving subcode intact.
    /// </summary>
    private static void SwapCdda16(byte[] buffer, int bufferLength, int sectorBytes, int frameBytes)
    {
        if (sectorBytes <= 0 || frameBytes < sectorBytes)
            return;

        for (var frameStart = 0; frameStart + sectorBytes <= bufferLength; frameStart += frameBytes)
        {
            var end = frameStart + sectorBytes;
            for (var i = frameStart; i < end; i += 2)
                (buffer[i], buffer[i + 1]) = (buffer[i + 1], buffer[i]);
        }
    }

    private static void SwapCdda16PerTrack(
        byte[] buffer,
        int bufferLength,
        long firstFrame,
        IReadOnlyList<ChdTrackInfo>? tracks
    )
    {
        if (tracks is not { Count: > 0 })
        {
            SwapCdda16(buffer, bufferLength, CdConstants.MaxSectorData, CdConstants.FrameSize);
            return;
        }

        for (var frameStart = 0; frameStart + CdConstants.MaxSectorData <= bufferLength;
            frameStart += CdConstants.FrameSize)
        {
            var frameIndex = (ulong)(firstFrame + frameStart / CdConstants.FrameSize);
            ChdTrackInfo? owner = null;
            foreach (var track in tracks)
            {
                var start = track.StartFrame;
                var end = start + (ulong)Math.Max(0, track.Frames + track.ExtraFrames);
                if (frameIndex >= start && frameIndex < end)
                {
                    owner = track;
                    break;
                }
            }

            if (owner is not { TrackType: ChdTrackType.Audio })
                continue;

            var endOffset = frameStart + CdConstants.MaxSectorData;
            for (var i = frameStart; i < endOffset; i += 2)
                (buffer[i], buffer[i + 1]) = (buffer[i + 1], buffer[i]);
        }
    }

    /// <summary>Raises <see cref="ChdEncodeOptions.HunkCompleted" /> for one hunk (no-op when unset).</summary>
    private static void ReportHunkProgress(
        ChdEncodeOptions? options,
        IReadOnlyList<IChdCodec> codecs,
        MapEntry entry,
        uint hunkIndex,
        uint hunkCount,
        uint hunkBytes
    )
    {
        if (options?.HunkCompleted is not { } callback)
            return;

        int storedBytes;
        string codecName;
        switch (entry.Compression)
        {
            case MapEntry.CompressionNone:
                storedBytes = (int)hunkBytes;
                codecName = "none";
                break;
            case MapEntry.CompressionSelf:
                storedBytes = 0;
                codecName = "self";
                break;
            case MapEntry.CompressionParent:
                storedBytes = 0;
                codecName = "parent";
                break;
            default:
                storedBytes = (int)entry.CompLength;
                codecName =
                    entry.Compression < codecs.Count
                        ? CodecTags.ToString(codecs[entry.Compression].Tag)
                        : "?";
                break;
        }

        callback(
            new HunkProgress(
                hunkIndex,
                hunkCount,
                (int)hunkBytes,
                storedBytes,
                entry.Compression,
                codecName,
                storedBytes / (double)hunkBytes
            )
        );
    }

    /// <summary>
    ///     Replica of chd.cpp's compression work buffer: <c>WORK_BUFFER_HUNKS</c> (256) hunks,
    ///     zeroed once, filled by <c>async_read</c> in half-buffer (128-hunk) batches at
    ///     <c>read_done_offset % work_buffer_bytes</c>; <c>chd_rawfile_compressor::read_data</c>
    ///     copies only the bytes the file still holds, so ring slots past EOF (or past a short
    ///     final batch) keep the data of the cycle that previously occupied them. Hunks are
    ///     compressed from the ring — stale tail bytes included — while the raw SHA-1 only folds
    ///     the valid bytes, exactly like <c>m_compsha1.append(dest, numbytes)</c>.
    /// </summary>
    private sealed class RingBufferedRawReader
    {
        private const int WorkBufferHunks = 256;
        private const int HunksPerBatch = WorkBufferHunks / 2;
        private readonly uint _hunkBytes;
        private readonly ulong _logicalBytes;
        private readonly byte[] _ring;
        private readonly ulong _ringBytes;

        private readonly Stream _source;
        private readonly long _startBytes;
        private ulong _ringFilled;

        public RingBufferedRawReader(Stream source, long startBytes, ulong logicalBytes, uint hunkBytes)
        {
            _source = source;
            _startBytes = startBytes;
            _logicalBytes = logicalBytes;
            _hunkBytes = hunkBytes;
            _ring = new byte[WorkBufferHunks * hunkBytes];
            _ringBytes = (ulong)_ring.Length;
        }

        public int ReadHunk(uint hunkIndex, byte[] buffer)
        {
            var hunkStart = (ulong)hunkIndex * _hunkBytes;
            if (hunkStart >= _logicalBytes)
                return 0;

            // chdman queues a read batch only when its slots are all consumed, so hunk h is
            // compressed with the ring state right after the batch containing h completed
            var need = hunkStart + _hunkBytes;
            while (_ringFilled < need && _ringFilled < _logicalBytes)
            {
                var num = Math.Min((ulong)HunksPerBatch * _hunkBytes, _logicalBytes - _ringFilled);
                var dest = (int)(_ringFilled % _ringBytes);
                _source.Position = _startBytes + (long)_ringFilled;
                var toRead = (int)num;
                var read = 0;
                while (read < toRead)
                {
                    var n = _source.Read(_ring, dest + read, toRead - read);
                    if (n <= 0)
                        break;
                    read += n;
                }

                // a short read leaves the rest of the batch slots untouched (stale ring data)
                _ringFilled += num;
            }

            Buffer.BlockCopy(_ring, (int)(hunkStart % _ringBytes), buffer, 0, (int)_hunkBytes);
            return (int)Math.Min(_hunkBytes, _logicalBytes - hunkStart);
        }
    }

    /// <summary>
    ///     Reads hunks sequentially from a non-seekable stream, skipping
    ///     <see cref="ChdEncodeOptions.InputStartBytes" /> upfront.
    /// </summary>
    private sealed class SequentialStreamReader
    {
        private readonly long _skipBytes;
        private readonly Stream _source;
        private ulong _position;
        private bool _skipDone;

        internal SequentialStreamReader(Stream source, long skipBytes)
        {
            _source = source;
            _skipBytes = skipBytes;
        }

        internal int ReadHunk(uint hunkIndex, byte[] buffer, ulong logicalBytes, uint hunkBytes)
        {
            // The pipeline always asks in order; any other access pattern cannot be served
            // from a forward-only stream.
            var expected = _position / hunkBytes;
            if (hunkIndex != expected)
                throw new InvalidDataException(
                    $"Non-seekable source cannot rewind: pipeline requested hunk {hunkIndex}, stream is at {expected}"
                );

            var valid = logicalBytes - (ulong)hunkIndex * hunkBytes;
            if ((long)valid <= 0)
                return 0;

            var count = (int)Math.Min(hunkBytes, valid);

            // Drain the skip prefix once, on the first hunk.
            if (!_skipDone)
            {
                _skipDone = true;
                var skip = _skipBytes;
                var skipBuf = new byte[Math.Min(skip, 256 * 1024)];
                while (skip > 0)
                {
                    var read = _source.Read(skipBuf, 0, (int)Math.Min(skip, skipBuf.Length));
                    if (read == 0)
                        throw new EndOfStreamException(
                            "Non-seekable source ended before InputStartBytes"
                        );

                    skip -= read;
                }
            }

            var total = 0;
            while (total < count)
            {
                var read = _source.Read(buffer, total, count - total);
                if (read == 0)
                    throw new InvalidDataException(
                        "Non-seekable source ended before the declared input length"
                    );

                total += read;
            }

            _position += (ulong)count;
            return total;
        }
    }
}