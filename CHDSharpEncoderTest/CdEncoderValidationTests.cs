using CHDSharp.Encoder;

namespace CHDSharpEncoderTest;

public class CdEncoderValidationTests : IDisposable
{
    private readonly string _dir;

    public CdEncoderValidationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cd_encoder_validation_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // ignored
        }
    }

    [Fact]
    public void EncodeCd_ShortTrackFile_ThrowsAndLeavesNoOutput()
    {
        var cuePath = Path.Combine(_dir, "game.cue");
        var binPath = Path.Combine(_dir, "game.bin");
        var chdPath = Path.Combine(_dir, "game.chd");
        File.WriteAllText(
            cuePath,
            "FILE \"game.bin\" BINARY\nTRACK 01 MODE2/2352\nINDEX 01 00:00:00\n"
        );
        File.WriteAllBytes(binPath, new byte[1000]);

        var ex = Assert.Throws<InvalidDataException>(() => ChdEncoder.EncodeCd(cuePath, chdPath));

        Assert.Contains("CD image contains no data", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(chdPath));
    }

    [Fact]
    public void EncodeCd_ZeroLengthTrackFile_ThrowsAndLeavesNoOutput()
    {
        var cuePath = Path.Combine(_dir, "game.cue");
        var binPath = Path.Combine(_dir, "game.bin");
        var chdPath = Path.Combine(_dir, "game.chd");
        File.WriteAllText(
            cuePath,
            "FILE \"game.bin\" BINARY\nTRACK 01 MODE2/2352\nINDEX 01 00:00:00\n"
        );
        File.WriteAllBytes(binPath, []);

        var ex = Assert.Throws<FileNotFoundException>(() => ChdEncoder.EncodeCd(cuePath, chdPath));

        Assert.Contains("Couldn't find bin file", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(chdPath));
    }

    [Fact]
    public void EncodeRaw_EmptyStream_ThrowsAndLeavesNoOutput()
    {
        var chdPath = Path.Combine(_dir, "empty.chd");

        var ex = Assert.Throws<InvalidDataException>(() =>
            ChdEncoder.EncodeRaw(new MemoryStream(), chdPath, 4096, 2048)
        );

        Assert.Contains("Input image contains no data", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(chdPath));
    }

    [Fact]
    public void EncodeRaw_EmptyFile_ThrowsAndLeavesNoOutput()
    {
        var sourcePath = Path.Combine(_dir, "empty.iso");
        var chdPath = Path.Combine(_dir, "empty.iso.chd");
        File.WriteAllBytes(sourcePath, []);

        var ex = Assert.Throws<InvalidDataException>(() =>
            ChdEncoder.EncodeRaw(sourcePath, chdPath, 4096, 2048)
        );

        Assert.Contains("Input image contains no data", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(chdPath));
    }
}
