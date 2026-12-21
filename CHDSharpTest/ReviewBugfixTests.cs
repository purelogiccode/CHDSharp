using CHDSharp.Encoder;

namespace CHDSharp.Tests;

public sealed class ReviewBugfixTests : IDisposable
{
    private static readonly string TestDataDir = Path.Combine(AppContext.BaseDirectory, "TestData");
    private readonly string _dir;

    public ReviewBugfixTests()
    {
        _dir = Path.Combine(
            Path.GetTempPath(),
            "chdsharp-review-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private string CopyFixture(string name)
    {
        var source = Path.Combine(TestDataDir, name);
        if (!File.Exists(source))
            Assert.Skip("Test data missing: " + source);

        var dest = Path.Combine(_dir, name);
        File.Copy(source, dest, true);
        return dest;
    }

    [Fact]
    public void ReadHeader_v3_populates_sha1_from_raw_hash()
    {
        var err = Chd.ReadHeader(Path.Combine(TestDataDir, "v3_zlib.chd"), out var info);

        Assert.Equal(ChdError.Chderrnone, err);
        Assert.NotNull(info);
        Assert.NotNull(info.Sha1);
        Assert.Equal(20, info.Sha1.Length);
        Assert.NotNull(info.RawSha1);
        Assert.Equal(info.RawSha1, info.Sha1);
    }

    [Fact]
    public void ReadHeader_v4_gddd_with_trailing_nul_reports_sector_unit_size()
    {
        var err = Chd.ReadHeader(Path.Combine(TestDataDir, "v4_uncomp.chd"), out var info);

        Assert.Equal(ChdError.Chderrnone, err);
        Assert.NotNull(info);
        Assert.Equal(512u, info.UnitBytes);
    }

    [Fact]
    public void CheckFileAndRepair_v5_uncompressed_reports_nothing_to_repair_and_keeps_file_unchanged()
    {
        var path = CopyFixture("v5_none.chd");
        var before = File.ReadAllBytes(path);

        var result = Chd.CheckFileAndRepair(path, out var repaired);

        Assert.True(result.IsSuccess);
        Assert.False(repaired);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void DeleteMetadata_last_entry_resets_metaoffset_and_reopens_cleanly()
    {
        var path = CopyFixture("v5_zlib.chd");
        var err = ChdFile.Open(path, out var chd);
        Assert.Equal(ChdError.Chderrnone, err);
        Assert.NotNull(chd);
        using (chd)
        {
            Assert.Equal(ChdError.Chderrnone, chd.SetMetadata("TST1", [1, 2, 3]));

            // Remove every metadata entry (existing fixture entries may be present).
            while (chd.Metadata.Count > 0)
            {
                var first = chd.Metadata[0];
                Assert.Equal(ChdError.Chderrnone, chd.DeleteMetadata(first.Tag));
            }

            Assert.Empty(chd.Metadata);
        }

        var pErr = ChdFile.Open(path, out var reopened);
        Assert.Equal(ChdError.Chderrnone, pErr);
        Assert.NotNull(reopened);
        using (reopened)
            Assert.Empty(reopened.Metadata);

        Assert.Equal(ChdError.Chderrnone, Chd.ReadHeader(path, out var header));
        Assert.NotNull(header);
        Assert.Equal(0UL, header.MetaOffset);
    }

    [Fact]
    public void ReadSectorMsf_invalid_bcd_returns_invalid_parameter()
    {
        var path = Path.Combine(TestDataDir, "v5_cd_default.chd");
        if (!File.Exists(path))
            Assert.Skip("Test data missing: " + path);

        Assert.Equal(ChdError.Chderrnone, ChdFile.Open(path, out var chd));
        using var file = chd!;
        var buffer = new byte[file.HunkBytes];
        var err = file.ReadSectorMsf(0x00, 0x0A, 0x00, buffer);
        Assert.Equal(ChdError.Chderrinvalidparameter, err);
    }

    [Fact]
    public void ValidateSizeLimits_rejects_unit_bytes_not_dividing_hunk()
    {
        var chd = new ChdHeader
        {
            Compression = [ChdCodec.Zlib],
            Totalbytes = 4096,
            Blocksize = 4096,
            Unitbytes = 3000,
            Totalblocks = 1,
            Map = [],
            Md5 = new byte[16],
            Rawsha1 = new byte[20],
            Sha1 = new byte[20],
            Parentmd5 = new byte[16],
            Parentsha1 = new byte[20]
        };

        Assert.Equal(ChdError.Chderrinvaliddata, ChdHeaders.ValidateSizeLimits(chd));
    }

    [Fact]
    public void ReadMetaDataEntries_truncated_entry_returns_error_instead_of_throwing()
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[16], 0, 16);
        ms.Write(EndianHelpers.Be(0x47414D45), 0, 4); // GAME
        ms.Write(EndianHelpers.Be(0x00000020), 0, 4); // claims 32 bytes, only 4 follow
        ms.Write(EndianHelpers.Be64(0), 0, 8);
        ms.Write(new byte[4], 0, 4);
        ms.Position = 0;

        var chd = new ChdHeader
        {
            Metaoffset = 16,
            Compression = [ChdCodec.Zlib],
            Rawsha1 = new byte[20],
            Sha1 = new byte[20],
            Md5 = new byte[16],
            Parentmd5 = new byte[16],
            Parentsha1 = new byte[20],
            Map = [],
            Totalbytes = 4096,
            Blocksize = 4096,
            Totalblocks = 1
        };

        var err = ChdMetaData.ReadMetaDataEntries(ms, chd, out var entries);
        Assert.NotEqual(ChdError.Chderrnone, err);
        Assert.Empty(entries);
    }

    [Fact]
    public void FlacCodec_hunk_with_sample_count_not_multiple_of_block_size_round_trips()
    {
        const uint hunkBytes = 16388; // 4097 samples/ch, not divisible by 2048
        var input = new byte[hunkBytes];
        for (var i = 0; i < input.Length; i += 4)
        {
            input[i] = (byte)((i / 4) & 0xFF);
            input[i + 2] = (byte)((i / 4) & 0xFF);
        }

        var codec = new FlacCodec(hunkBytes);
        var compressed = codec.Compress(input);
        Assert.NotNull(compressed);

        var output = new byte[hunkBytes];
        using var state = new ChdCodecState();
        var err = ChdReaders.Flac(compressed, compressed.Length, output, output.Length, state);
        Assert.Equal(ChdError.Chderrnone, err);
        Assert.Equal(input, output);
    }

    [Fact]
    public void CreateBlankWithChs_geometry_overflow_throws_instead_of_wrapping()
    {
        var chdPath = Path.Combine(_dir, "overflow.chd");
        Assert.Throws<ArgumentException>(() =>
            ChdEncoder.CreateBlankWithChs(
                chdPath,
                uint.MaxValue,
                uint.MaxValue,
                uint.MaxValue
            )
        );
        Assert.False(File.Exists(chdPath));
    }
}
