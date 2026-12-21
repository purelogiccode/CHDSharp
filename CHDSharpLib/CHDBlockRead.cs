using CHDSharp.Utils;
using Microsoft.Extensions.Logging;

namespace CHDSharp;

/// <summary>Handles CHD block reading, deduplication of self-referencing blocks, and decompression caching.</summary>
internal static class ChdBlockRead
{
    private static readonly ILogger Log = ChdLogger.GetLogger(nameof(ChdBlockRead));

    private static readonly Action<ILogger, CompressionType, Exception?> LogUnexpectedCompType =
        LoggerMessage.Define<CompressionType>(
            LogLevel.Error,
            new EventId(1),
            "Unexpected compression type {CompType}"
        );

    private static readonly Action<ILogger, int, int, uint, Exception?> LogBlockSummary =
        LoggerMessage.Define<int, int, uint>(
            LogLevel.Debug,
            new EventId(2),
            "Total Blocks {TotalBlocks}, Repeat Blocks {RepeatBlocks}, Output Block Size {BlockSize}"
        );

    private static readonly Action<
        ILogger,
        int,
        string,
        int,
        int,
        int,
        Exception?
    > LogCompressionStats = LoggerMessage.Define<int, string, int, int, int>(
        LogLevel.Debug,
        new EventId(3),
        "Compression {Index} : {Compression} : Block Count {Count}, Repeat Source Block Count {UniqueCount}, Repeat Total Block Count {SelfCount}"
    );

    private static readonly Action<ILogger, int, Exception?> LogRepeatedBlocksCount =
        LoggerMessage.Define<int>(LogLevel.Debug, new EventId(4), "{Count} repeated used blocks");

    /// <summary>
    ///     Scans the map for <see cref="CompressionType.Compressionself" /> entries and builds usage counts for
    ///     referenced source blocks.
    /// </summary>
    /// <param name="chd">The parsed CHD header containing the block map.</param>
    internal static void FindRepeatedBlocks(ChdHeader chd)
    {
        var totalFound = 0;
        var compressionCount = new int[6];
        var compressionSelfCount = new int[6];
        var compressionUniqueCount = new int[6];

        Parallel.ForEach(
            chd.Map,
            me =>
            {
                if (me.Comptype != CompressionType.Compressionself)
                {
                    var idx = (int)me.Comptype;
                    if (idx is >= 0 and < 6)
                        Interlocked.Increment(ref compressionCount[idx]);
                    else if (me.Comptype == CompressionType.Compressiontype2Nd)
                        Interlocked.Increment(ref compressionCount[5]);
                    return;
                }

                if (me.Offset >= (ulong)chd.Map.Length)
                    return;

                var self = me.SelfMapEntry ?? chd.Map[me.Offset];
                me.SelfMapEntry = self;
                switch (self.Comptype)
                {
                    case CompressionType.Compressiontype0:
                    case CompressionType.Compressiontype1:
                    case CompressionType.Compressiontype2:
                    case CompressionType.Compressiontype3:
                    case CompressionType.Compressionnone:
                    case CompressionType.Compressiontype2Nd:
                        break;
                    default:
                        LogUnexpectedCompType(Log, self.Comptype, null);
                        break;
                }

                lock (self)
                {
                    Interlocked.Increment(ref self.UseCount);
                    if (self.UseCount == 1)
                    {
                        var uniqueIdx = (int)self.Comptype;
                        if (uniqueIdx is >= 0 and < 6)
                            Interlocked.Increment(ref compressionUniqueCount[uniqueIdx]);
                        else if (self.Comptype == CompressionType.Compressiontype2Nd)
                            Interlocked.Increment(ref compressionUniqueCount[5]);
                    }
                }

                {
                    var selfIdx = (int)self.Comptype;
                    if (selfIdx is >= 0 and < 6)
                        Interlocked.Increment(ref compressionSelfCount[selfIdx]);
                    else if (self.Comptype == CompressionType.Compressiontype2Nd)
                        Interlocked.Increment(ref compressionSelfCount[5]);
                }

                Interlocked.Increment(ref totalFound);
            }
        );

        LogBlockSummary(Log, chd.Map.Length, totalFound, chd.Blocksize, null);
        for (var i = 0; i < 6; i++)
        {
            if (compressionCount[i] == 0 && compressionSelfCount[i] == 0)
                continue;

            var comp = "";
            if (i < chd.Compression.Length)
                comp = chd.Compression[i].ToString();
            else
                switch (i)
                {
                    case 4:
                        comp = "NONE";
                        break;
                    case 5:
                        comp = "2ND_COMPRESSED";
                        break;
                }

            LogCompressionStats(
                Log,
                i,
                comp,
                compressionCount[i],
                compressionUniqueCount[i],
                compressionSelfCount[i],
                null
            );
        }
    }

    /// <summary>
    ///     Retains the most frequently used blocks for caching, promoting them to keep their decompressed buffers, and
    ///     flattens remaining self-references.
    /// </summary>
    /// <param name="chd">The parsed CHD header containing the block map.</param>
    /// <param name="blocksToKeep">The maximum number of blocks to keep cached in memory.</param>
    internal static void KeepMostRepeatedBlocks(ChdHeader chd, int blocksToKeep)
    {
        var mapentries = new List<MapEntry>();
        foreach (var me in chd.Map)
            if (me.UseCount > 0)
            {
                me.UsageWeight = GetWeigth(chd, me) * me.UseCount;
                mapentries.Add(me);
            }

        LogRepeatedBlocksCount(Log, mapentries.Count, null);
        if (mapentries.Count < blocksToKeep)
            return;

        mapentries.Sort(static (a, b) => b.UsageWeight.CompareTo(a.UsageWeight));

        var c = 0;
        foreach (var me in mapentries)
        {
            if (c < blocksToKeep)
            {
                c++;
                me.KeepBufferCopy = true;
                continue;
            }

            me.KeepBufferCopy = false;
            me.UseCount = 0;
        }

        Parallel.ForEach(
            chd.Map,
            static me =>
            {
                if (me.Comptype != CompressionType.Compressionself)
                    return;
                // this should never be true
                if (me.SelfMapEntry == null)
                    return;

                if (me.SelfMapEntry.KeepBufferCopy)
                    return;

                me.Comptype = me.SelfMapEntry.Comptype;
                me.Length = me.SelfMapEntry.Length;
                me.Offset = me.SelfMapEntry.Offset;
                me.Crc = me.SelfMapEntry.Crc;
                me.Crc16 = me.SelfMapEntry.Crc16;
                me.SecondaryReader = me.SelfMapEntry.SecondaryReader;
                me.SelfMapEntry = null;
            }
        );
    }

    /// <summary>
    ///     Computes a relative weight for a map entry based on its compression type, used to prioritize blocks for
    ///     caching.
    /// </summary>
    /// <param name="chd">The parsed CHD header.</param>
    /// <param name="me">The map entry to evaluate.</param>
    /// <returns>An integer weight where higher values indicate more expensive decompression.</returns>
    private static int GetWeigth(ChdHeader chd, MapEntry me)
    {
        switch (me.Comptype)
        {
            case CompressionType.Compressionnone:
                return 1;
            case CompressionType.Compressiontype2Nd:
                return chd.SecondaryCodec switch
                {
                    ChdCodec.Flac => 2,
                    ChdCodec.Lzma => 18,
                    ChdCodec.Zlib => 3,
                    _ => 1
                };
            default:
                var codecIndex = (int)me.Comptype;
                if (codecIndex < 0 || codecIndex >= chd.Compression.Length)
                    return 1;

                switch (chd.Compression[codecIndex])
                {
                    case ChdCodec.Lzma:
                        return 23;
                    case ChdCodec.Zlib:
                        return 1;
                    case ChdCodec.Flac:
                        return me.Length == 41 ? 1 : 2;
                    case ChdCodec.Huffman:
                        return 64;

                    case ChdCodec.Avhuff:
                        return 1;

                    case ChdCodec.Cdflac:
                        return me.Length == 15 ? 1 : 2;
                    case ChdCodec.Cdlzma:
                        return 18;
                    case ChdCodec.Cdzlib:
                        return 3;
                    default:
                        return 1;
                }
        }
    }

    /// <summary>Resolves compression codecs to their corresponding reader delegates and stores them in the header.</summary>
    /// <param name="chd">The parsed CHD header whose readers will be populated.</param>
    internal static void FindBlockReaders(ChdHeader chd)
    {
        chd.ChdReader = new ChdReader[chd.Compression.Length];
        for (var i = 0; i < chd.Compression.Length; i++)
            chd.ChdReader[i] = GetReaderFromCodec(chd.Compression[i]);

        if (chd.SecondaryCodec != ChdCodec.None)
        {
            chd.SecondaryChdReader = GetReaderFromCodec(chd.SecondaryCodec);
            foreach (var me in chd.Map)
                if (me.Comptype == CompressionType.Compressiontype2Nd)
                    me.SecondaryReader = chd.SecondaryChdReader;
        }
    }

    private static ChdReader GetReaderFromCodec(ChdCodec chdCodec)
    {
        switch (chdCodec)
        {
            case ChdCodec.Zlib:
                return ChdReaders.Zlib;
            case ChdCodec.Lzma:
                return ChdReaders.Lzma;
            case ChdCodec.Huffman:
                return ChdReaders.Huffman;
            case ChdCodec.Flac:
                return ChdReaders.Flac;
            case ChdCodec.Zstd:
                return ChdReaders.Zstd;
            case ChdCodec.Cdzlib:
                return ChdReaders.Cdzlib;
            case ChdCodec.Cdlzma:
                return ChdReaders.Cdlzma;
            case ChdCodec.Cdflac:
                return ChdReaders.Cdflac;
            case ChdCodec.Cdzstd:
                return ChdReaders.Cdzstd;
            case ChdCodec.Avhuff:
                return ChdReaders.AvHuff;
            case ChdCodec.None:
            case ChdCodec.Error:
                return ChdReaders.None;
            default:
                throw new NotSupportedException($"Unknown CHD codec: {chdCodec}");
        }
    }

    /// <summary>
    ///     Builds a human-readable description of the codec that decompresses the given map
    ///     entry, for use in failure diagnostics.
    /// </summary>
    internal static string DescribeCompression(ChdHeader chd, MapEntry mapEntry)
    {
        switch (mapEntry.Comptype)
        {
            case CompressionType.Compressiontype0:
            case CompressionType.Compressiontype1:
            case CompressionType.Compressiontype2:
            case CompressionType.Compressiontype3:
                var index = (int)mapEntry.Comptype;
                return index < chd.Compression.Length
                    ? $"#{index} {chd.Compression[index]}"
                    : mapEntry.Comptype.ToString();
            case CompressionType.Compressionnone:
                return "none (uncompressed)";
            case CompressionType.Compressionself:
                return "self-reference";
            case CompressionType.Compressionmini:
                return "mini (inline)";
            case CompressionType.Compressionzero:
                return "zero (unallocated)";
            case CompressionType.Compressiontype2Nd:
                return $"secondary {chd.SecondaryCodec}";
            default:
                return mapEntry.Comptype.ToString();
        }
    }

    /// <summary>
    ///     Decompresses a single map entry into the output buffer, handling compression, caching, self-references, and
    ///     CRC validation.
    /// </summary>
    /// <param name="mapEntry">The map entry describing the compressed block.</param>
    /// <param name="arrPool">The array pool used for buffer rental and caching.</param>
    /// <param name="compression">The array of decompression delegates indexed by compression type.</param>
    /// <param name="codec">The codec-specific state and settings.</param>
    /// <param name="buffOut">The pre-allocated output buffer to receive decompressed data.</param>
    /// <param name="buffOutLength">The expected length of the decompressed data.</param>
    /// <param name="buffInOverride">
    ///     Optional caller-owned compressed input buffer; when non-null
    ///     it is used instead of <paramref name="mapEntry" />'s shared <c>BuffIn</c> slot. This lets
    ///     concurrent readers (which load compressed data into private buffers) avoid racing on the
    ///     shared slot. <c>null</c> (default) keeps the shared-slot behavior of the sync path.
    /// </param>
    /// <returns><see cref="ChdError.Chderrnone" /> on success; otherwise an error code.</returns>
    internal static ChdError ReadBlock(
        MapEntry mapEntry,
        ArrayPool arrPool,
        ChdReader[] compression,
        ChdCodecState codec,
        byte[] buffOut,
        int buffOutLength,
        byte[]? buffInOverride = null
    )
    {
        var checkCrc = true;

        switch (mapEntry.Comptype)
        {
            case CompressionType.Compressiontype0:
            case CompressionType.Compressiontype1:
            case CompressionType.Compressiontype2:
            case CompressionType.Compressiontype3:
            {
                if (buffInOverride is null)
                {
                    lock (mapEntry)
                    {
                        if (mapEntry.BuffOutCache == null)
                        {
                            var ret = Decompress(mapEntry, mapEntry.BuffIn, buffOut, buffOutLength, compression[(int)mapEntry.Comptype], codec);

                            if (ret != ChdError.Chderrnone)
                                return ret;

                            // if this block is re-used keep a copy of it.
                            if (mapEntry.UseCount > 0)
                            {
                                mapEntry.BuffOutCache = arrPool.Rent();
                                Array.Copy(buffOut, 0, mapEntry.BuffOutCache, 0, buffOutLength);
                            }

                            break;
                        }

                        Array.Copy(mapEntry.BuffOutCache, 0, buffOut, 0, buffOutLength);

                        if (Interlocked.Decrement(ref mapEntry.UseCount) == 0)
                        {
                            ReleaseCache(mapEntry, arrPool);
                        }

                        checkCrc = false;
                    }

                    break; // Returns
                }

                var cache = Volatile.Read(ref mapEntry.BuffOutCache);
                if (cache == null)
                {
                    var ret = Decompress(mapEntry, buffInOverride, buffOut, buffOutLength, compression[(int)mapEntry.Comptype], codec);

                    if (ret != ChdError.Chderrnone)
                        return ret;

                    // if this block is re-used keep a copy of it.
                    if (mapEntry.UseCount > 0)
                    {
                        lock (mapEntry)
                        {
                            if (mapEntry.BuffOutCache == null && mapEntry.UseCount > 0)
                            {
                                var pooled = arrPool.Rent();
                                Array.Copy(buffOut, 0, pooled, 0, buffOutLength);
                                Volatile.Write(ref mapEntry.BuffOutCache, pooled);
                            }
                            else
                            {
                                // Lost the race: another thread already published the cache.
                                // This read still counts as one of the N consumers.
                                if (Interlocked.Decrement(ref mapEntry.UseCount) == 0)
                                {
                                    ReleaseCache(mapEntry, arrPool);
                                }
                            }
                        }
                    }

                    break;
                }

                Array.Copy(cache, 0, buffOut, 0, buffOutLength);

                var newUseCount = Interlocked.Decrement(ref mapEntry.UseCount);
                if (newUseCount == 0)
                {
                    lock (mapEntry)
                    {
                        if (mapEntry.BuffOutCache != null)
                        {
                            ReleaseCache(mapEntry, arrPool);
                        }
                    }
                }

                checkCrc = false;

                break;
            }
            case CompressionType.Compressionnone:
            {
                lock (mapEntry)
                {
                    if (mapEntry.BuffOutCache == null)
                    {
                        var buffIn = buffInOverride ?? mapEntry.BuffIn;
                        if (buffIn is null)
                        {
                            ChdDiagnostics.SetDetail(
                                "compressed input buffer was not loaded for this hunk"
                            );
                            return ChdError.Chderrcodecerror;
                        }

                        Array.Copy(buffIn, 0, buffOut, 0, buffOutLength);

                        if (mapEntry.UseCount > 0)
                        {
                            mapEntry.BuffOutCache = arrPool.Rent();
                            Array.Copy(buffOut, 0, mapEntry.BuffOutCache, 0, buffOutLength);
                        }

                        break;
                    }

                    Array.Copy(mapEntry.BuffOutCache, 0, buffOut, 0, buffOutLength);
                    Interlocked.Decrement(ref mapEntry.UseCount);
                    if (mapEntry.UseCount == 0)
                    {
                        arrPool.Return(mapEntry.BuffOutCache);
                        mapEntry.BuffOutCache = null!;
                    }

                    checkCrc = false;
                }

                break;
            }

            case CompressionType.Compressionmini:
            {
                var tmp = BitConverter.GetBytes(mapEntry.Offset);
                for (var i = 0; i < 8; i++)
                    buffOut[i] = tmp[7 - i];

                for (var i = 8; i < buffOutLength; i++)
                    buffOut[i] = buffOut[i - 8];

                break;
            }

            case CompressionType.Compressionzero:
            {
                Array.Clear(buffOut, 0, buffOutLength);
                checkCrc = false;
                break;
            }

            case CompressionType.Compressionself:
            {
                var self = mapEntry.SelfMapEntry;
                var hops = 0;
                while (self is { Comptype: CompressionType.Compressionself })
                {
                    self = self.SelfMapEntry;
                    if (++hops > 1_000_000)
                    {
                        ChdDiagnostics.SetDetail("self-reference chain cycle or excessive depth");
                        return ChdError.Chderrinvaliddata;
                    }
                }

                if (self is null)
                {
                    ChdDiagnostics.SetDetail(
                        "self-reference target is unavailable (map flattening did not resolve this hunk)"
                    );
                    return ChdError.Chderrinvaliddata;
                }

                var retcs = ReadBlock(
                    self,
                    arrPool,
                    compression,
                    codec,
                    buffOut,
                    buffOutLength,
                    buffInOverride
                );
                if (retcs != ChdError.Chderrnone)
                    return retcs;
                // check CRC in the read_block_into_cache call
                checkCrc = false;
                break;
            }

            case CompressionType.Compressiontype2Nd:
            {
                if (mapEntry.SecondaryReader == null)
                    return ChdError.Chderrcodecerror;

                if (buffInOverride is null)
                {
                    lock (mapEntry)
                    {
                        if (mapEntry.BuffOutCache == null)
                        {
                            var ret = Decompress(mapEntry, mapEntry.BuffIn, buffOut, buffOutLength, mapEntry.SecondaryReader, codec);
                            if (ret != ChdError.Chderrnone)
                                return ret;

                            if (mapEntry.UseCount > 0)
                            {
                                mapEntry.BuffOutCache = arrPool.Rent();
                                Array.Copy(buffOut, 0, mapEntry.BuffOutCache, 0, buffOutLength);
                            }

                            break;
                        }

                        Array.Copy(mapEntry.BuffOutCache, 0, buffOut, 0, buffOutLength);

                        if (Interlocked.Decrement(ref mapEntry.UseCount) == 0)
                        {
                            ReleaseCache(mapEntry, arrPool);
                        }

                        checkCrc = false;
                    }

                    break;
                }


                var cache = Volatile.Read(ref mapEntry.BuffOutCache);
                if (cache == null)
                {
                    var ret = Decompress(mapEntry, buffInOverride, buffOut, buffOutLength, mapEntry.SecondaryReader, codec);

                    if (ret != ChdError.Chderrnone)
                        return ret;

                    // if this block is re-used keep a copy of it.
                    if (mapEntry.UseCount > 0)
                    {
                        lock (mapEntry)
                        {
                            if (mapEntry.BuffOutCache == null && mapEntry.UseCount > 0)
                            {
                                var pooled = arrPool.Rent();
                                Array.Copy(buffOut, 0, pooled, 0, buffOutLength);
                                Volatile.Write(ref mapEntry.BuffOutCache, pooled);
                            }
                            else
                            {
                                // Lost the race: another thread already published the cache.
                                // This read still counts as one of the N consumers.
                                if (Interlocked.Decrement(ref mapEntry.UseCount) == 0)
                                {
                                    ReleaseCache(mapEntry, arrPool);
                                }
                            }
                        }
                    }

                    break;
                }

                Array.Copy(cache, 0, buffOut, 0, buffOutLength);

                var newUseCount = Interlocked.Decrement(ref mapEntry.UseCount);
                if (newUseCount == 0)
                {
                    lock (mapEntry)
                    {
                        if (mapEntry.BuffOutCache != null)
                        {
                            ReleaseCache(mapEntry, arrPool);
                        }
                    }
                }

                checkCrc = false;

                break;
            }

            default:
                return ChdError.Chderrdecompressionerror;
        }

        if (checkCrc)
        {
            if (
                mapEntry.Crc != null
                && !Crc.VerifyDigest((uint)mapEntry.Crc, buffOut, 0, (uint)buffOutLength)
            )
            {
                var computed = Crc.CalculateDigest(buffOut, 0, (uint)buffOutLength);
                ChdDiagnostics.SetDetail(
                    $"hunk CRC32 mismatch: expected 0x{(uint)mapEntry.Crc:X8}, computed 0x{computed:X8} (decompressed data does not match the checksum stored in the map)"
                );
                return ChdError.Chderrdecompressionerror;
            }

            if (mapEntry.Crc16 != null)
            {
                var computed16 = Crc16.Calc(buffOut, buffOutLength);
                if (computed16 != mapEntry.Crc16)
                {
                    ChdDiagnostics.SetDetail(
                        $"hunk CRC16 mismatch: expected 0x{mapEntry.Crc16:X4}, computed 0x{computed16:X4} (decompressed data does not match the checksum stored in the map)"
                    );
                    return ChdError.Chderrdecompressionerror;
                }
            }
        }

        return ChdError.Chderrnone;
    }

    private static ChdError Decompress(MapEntry mapEntry, byte[]? buffIn, byte[] buffOut, int buffOutLength, ChdReader compression, ChdCodecState codec)
    {
        if (buffIn is null)
        {
            ChdDiagnostics.SetDetail("compressed input buffer was not loaded for this hunk");
            return ChdError.Chderrcodecerror;
        }

        return compression
            .Invoke(buffIn, (int)mapEntry.Length, buffOut, buffOutLength, codec);
    }

    private static void ReleaseCache(MapEntry mapEntry, ArrayPool arrPool)
    {
        arrPool.Return(mapEntry.BuffOutCache!);
        mapEntry.BuffOutCache = null!;
    }
}
