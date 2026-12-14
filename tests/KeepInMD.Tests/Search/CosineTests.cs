using KeepInMD.Search;

namespace KeepInMD.Tests.Search;

public class CosineTests
{
    private static void AssertClose(float expected, float actual) =>
        Assert.True(
            Math.Abs(expected - actual) < 1e-5f,
            $"expected {expected}, got {actual}");

    [Fact]
    public void IdenticalUnitVectors_AreOne()
    {
        var a = new float[] { 1, 0, 0 };
        AssertClose(1f, Cosine.Similarity(a, a));
    }

    [Fact]
    public void OrthogonalVectors_AreZero()
    {
        AssertClose(0f, Cosine.Similarity([1, 0, 0], [0, 1, 0]));
    }

    [Fact]
    public void OppositeVectors_AreMinusOne()
    {
        AssertClose(-1f, Cosine.Similarity([1, 0], [-1, 0]));
    }

    [Fact]
    public void KnownValue_MatchesOneOverRootTwo()
    {
        // cos([1,0], [1,1]) = 1 / sqrt(2)
        AssertClose((float)(1.0 / Math.Sqrt(2.0)), Cosine.Similarity([1, 0], [1, 1]));
    }

    [Fact]
    public void ScaleInvariant_ForParallelVectors()
    {
        AssertClose(1f, Cosine.Similarity([2, 0], [5, 0]));
    }

    [Fact]
    public void ZeroNormVector_YieldsZero()
    {
        AssertClose(0f, Cosine.Similarity([0, 0], [1, 1]));
    }

    [Fact]
    public void LengthMismatch_Throws()
    {
        Assert.Throws<ArgumentException>(() => Cosine.Similarity([1, 0], [1, 0, 0]));
    }
}
