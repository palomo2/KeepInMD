using KeepInMD.Index;

namespace KeepInMD.Tests.Index;

public class VectorCodecTests
{
    [Fact]
    public void RoundTripsExactly()
    {
        // Values exactly representable in float32: the codec must be lossless.
        float[] original = [0f, 0.5f, -1.25f, 3.75f, float.MaxValue, float.Epsilon, -0.0f];
        var blob = VectorCodec.Encode(original);
        var decoded = VectorCodec.Decode(blob);
        Assert.Equal(original.Length, decoded.Length);
        for (var i = 0; i < original.Length; i++)
        {
            Assert.Equal(original[i], decoded[i]);
        }
    }

    [Fact]
    public void EncodesAsLittleEndianFloat32()
    {
        var blob = VectorCodec.Encode([1.0f]);
        Assert.Equal(4, blob.Length);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x80, 0x3F }, blob); // IEEE-754 1.0f LE
    }

    [Fact]
    public void DecodeRejectsNonMultipleOfFour()
    {
        Assert.Throws<ArgumentException>(() => VectorCodec.Decode(new byte[6]));
    }
}