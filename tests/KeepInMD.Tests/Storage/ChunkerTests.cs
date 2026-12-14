using KeepInMD.Domain;
using KeepInMD.Storage;

namespace KeepInMD.Tests.Storage;

public class ChunkerTests
{
    [Fact]
    public void HeadingsOpenChunksAndBuildPaths()
    {
        var body = """
            ## Soluzione
            Testo A.
            ### Query SQL
            Testo B.
            """;

        var chunks = Chunker.Chunk(body);

        Assert.Equal(2, chunks.Count);
        Assert.Equal([0, 1], chunks.Select(c => c.Ordinal));
        Assert.Equal("Soluzione", chunks[0].HeadingPath);
        Assert.Contains("## Soluzione", chunks[0].Content, StringComparison.Ordinal);
        Assert.Contains("Testo A.", chunks[0].Content, StringComparison.Ordinal);
        Assert.Equal("Soluzione > Query SQL", chunks[1].HeadingPath);
        Assert.Contains("### Query SQL", chunks[1].Content, StringComparison.Ordinal);
        Assert.Contains("Testo B.", chunks[1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void PreambleBeforeFirstHeadingGetsEmptyPath()
    {
        var body = "Intro text.\n\n## H\nMore text.";

        var chunks = Chunker.Chunk(body);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("", chunks[0].HeadingPath);
        Assert.Equal("Intro text.", chunks[0].Content);
        Assert.Equal("H", chunks[1].HeadingPath);
    }

    [Fact]
    public void H3WithoutPrecedingH2StandsAlone()
    {
        var body = "### Solo H3\ntesto";

        var chunks = Chunker.Chunk(body);

        Assert.Single(chunks);
        Assert.Equal("Solo H3", chunks[0].HeadingPath);
    }

    [Fact]
    public void CodeFenceIsAtomicEvenWhenOversized()
    {
        var bigCode = string.Join("\n", Enumerable.Range(1, 300).Select(i => $"SELECT col_{i} FROM tabella;"));
        var body = $"## Code\n\n```sql\n{bigCode}\n```\n";

        var chunks = Chunker.Chunk(body);

        // Chunk 0: the heading alone; chunk 1: the whole fence, never split.
        Assert.Equal(2, chunks.Count);
        Assert.Equal("## Code", chunks[0].Content);
        Assert.StartsWith("```sql", chunks[1].Content, StringComparison.Ordinal);
        Assert.EndsWith("```", chunks[1].Content, StringComparison.Ordinal);
        Assert.Contains("SELECT col_300 FROM tabella;", chunks[1].Content, StringComparison.Ordinal);
        // The fence markers appear exactly once per boundary, in a single chunk.
        var fenceLines = chunks.SelectMany(c => c.Content.Split('\n')).Count(l => l.TrimStart().StartsWith("```"));
        Assert.Equal(2, fenceLines);
    }

    [Fact]
    public void TildeFencesAreAlsoAtomic()
    {
        var body = "~~~\nline one\nline two\n~~~";

        var chunks = Chunker.Chunk(body);

        Assert.Single(chunks);
        Assert.Equal("~~~\nline one\nline two\n~~~", chunks[0].Content);
    }

    [Fact]
    public void OverflowCarriesTrailingParagraphAsOverlap()
    {
        var options = new ChunkingOptions { TargetTokens = 100, OverlapTokens = 50 };
        var body = "## H\n\n" + string.Join("\n\n", [Paragraph(1), Paragraph(2), Paragraph(3), Paragraph(4)]);

        var chunks = Chunker.Chunk(body, options);

        // p1+p2 fill chunk 0; chunk 1 starts with the p2 overlap, then p3; chunk 2 = p3 overlap + p4.
        Assert.Equal(3, chunks.Count);
        Assert.DoesNotContain("p1_0", chunks[1].Content, StringComparison.Ordinal);
        Assert.Contains("p2_0", chunks[1].Content, StringComparison.Ordinal);
        Assert.Contains("p3_0", chunks[1].Content, StringComparison.Ordinal);
        Assert.Contains("p3_0", chunks[2].Content, StringComparison.Ordinal);
        Assert.Contains("p4_0", chunks[2].Content, StringComparison.Ordinal);
        // Overflow chunks keep the section heading path.
        Assert.All(chunks, c => Assert.Equal("H", c.HeadingPath));
    }

    [Fact]
    public void ParagraphBiggerThanOverlapBudgetIsNeverOverlapped()
    {
        var options = new ChunkingOptions { TargetTokens = 60, OverlapTokens = 20 };
        var body = "## H\n\n" + string.Join("\n\n", [Paragraph(1), Paragraph(2)]);

        var chunks = Chunker.Chunk(body, options);

        Assert.Equal(2, chunks.Count);
        // p1 is 39 tokens > 20 budget: chunk 1 must NOT repeat it.
        Assert.DoesNotContain("p1_0", chunks[1].Content, StringComparison.Ordinal);
        Assert.Contains("p2_0", chunks[1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyBodyProducesNoChunks()
    {
        Assert.Empty(Chunker.Chunk(""));
        Assert.Empty(Chunker.Chunk("\n\n  \n"));
    }

    [Fact]
    public void TokenEstimateUsesWordsFactor()
    {
        Assert.Equal(0, Chunker.EstimateTokens(""));
        Assert.Equal(4, Chunker.EstimateTokens("one two three")); // ceil(3 * 1.3) = 4
        Assert.Equal(17, Chunker.EstimateTokens("a b c d e f g h i j k l m")); // ceil(13 * 1.3) = 17
    }

    /// <summary>Single-line paragraph of 30 unique words (39 estimated tokens).</summary>
    private static string Paragraph(int index) =>
        string.Join(" ", Enumerable.Range(0, 30).Select(j => $"p{index}_{j}"));
}