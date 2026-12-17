using VendoredFlac.Encoder;

namespace CHDSharp.Tests;

public class VendoredFlacBitWriterTests
{
    [Fact]
    public void WriteZeroes_NegativeBitCount_IsRejected()
    {
        var writer = new LibFlacBitWriter(64);

        Assert.Throws<ArgumentOutOfRangeException>(() => writer.WriteZeroes(-1));
    }

    [Fact]
    public void WriteRawUInt32_InvalidBitCount_IsRejected()
    {
        var writer = new LibFlacBitWriter(64);

        Assert.Throws<ArgumentOutOfRangeException>(() => writer.WriteRawUInt32(0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.WriteRawUInt32(0, 33));
    }

    [Fact]
    public void WriteRiceSignedBlock_HugeResidualWithZeroParameter_IsRejected()
    {
        var writer = new LibFlacBitWriter(64);

        Assert.Throws<InvalidOperationException>(
            () => writer.WriteRiceSignedBlock([1 << 30], 1, 0)
        );
        Assert.Throws<InvalidOperationException>(
            () => writer.WriteRiceSignedBlock([int.MinValue], 1, 0)
        );
    }

    [Fact]
    public void PrecomputePartitionSums_LargeResiduals_DoNotWrapToRicelessPartition()
    {
        var encoder = new LibFlacEncoder(2352);
        var residual = new int[2352];
        // Four 2^30 residuals sum to exactly 2^32; a 32-bit partition sum wraps to zero,
        // which selected Rice parameter 0 and made the writer try to emit 2^31 unary zeroes.
        residual[0] = 1 << 30;
        residual[1] = 1 << 30;
        residual[2] = 1 << 30;
        residual[3] = 1 << 30;

        encoder.PrecomputePartitionSums(residual, 2352, 0, 0);
        var ok = encoder.SetPartitionedRice(0, 2352, 0, 15, 0, out var bits, out var parms);

        Assert.True(ok);
        Assert.Equal(14u, parms[0]);
        Assert.True(bits > 0 && bits < uint.MaxValue);
    }
}
