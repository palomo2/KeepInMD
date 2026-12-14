using KeepInMD.Domain;
using KeepInMD.Search;

namespace KeepInMD.Tests.Search;

public class RrfFusionTests
{
    private static RrfCandidate Candidate(
        string docKey = "doc-a",
        int summaryRank = 0,
        int chunkRank = 0,
        int ftsRank = 0,
        string store = "project",
        int storeOrder = 0) => new()
    {
        Store = store,
        StoreOrder = storeOrder,
        DocId = 1,
        DocKey = docKey,
        Title = "Note",
        Kind = DocumentKind.Guides,
        Status = DocumentStatus.Active,
        SummaryRank = summaryRank,
        ChunkRank = chunkRank,
        FtsRank = ftsRank,
    };

    private static void AssertClose(double expected, double actual) =>
        Assert.True(
            Math.Abs(expected - actual) < 1e-12,
            $"expected {expected}, got {actual}");

    [Fact]
    public void Score_SingleChannelRank1_UsesWeightOverKPlusRank()
    {
        var candidate = Candidate(summaryRank: 1);
        AssertClose(0.40 / 61, RrfFusion.Score(candidate, SearchOptions.Default));
    }

    [Fact]
    public void Score_SumsAllPresentChannels()
    {
        var candidate = Candidate(summaryRank: 2, chunkRank: 1, ftsRank: 3);
        var expected = 0.40 / 62 + 0.35 / 61 + 0.25 / 63;
        AssertClose(expected, RrfFusion.Score(candidate, SearchOptions.Default));
    }

    [Fact]
    public void Score_AbsentChannelsAddNothing()
    {
        var candidate = Candidate(chunkRank: 5);
        AssertClose(0.35 / 65, RrfFusion.Score(candidate, SearchOptions.Default));

        var contributions = RrfFusion.ChannelContributions(candidate, SearchOptions.Default);
        Assert.Equal(0d, contributions.Summary);
        Assert.Equal(0d, contributions.Fts);
    }

    [Fact]
    public void ChannelContributions_SumToScore()
    {
        var candidate = Candidate(summaryRank: 1, chunkRank: 4, ftsRank: 2);
        var contributions = RrfFusion.ChannelContributions(candidate, SearchOptions.Default);
        AssertClose(
            contributions.Summary + contributions.Chunk + contributions.Fts,
            RrfFusion.Score(candidate, SearchOptions.Default));
    }

    [Fact]
    public void Fuse_OrdersByDescendingScore()
    {
        var multi = Candidate("multi", summaryRank: 1, chunkRank: 1, ftsRank: 1);
        var single = Candidate("single", summaryRank: 1);
        var fused = RrfFusion.Fuse([single, multi], SearchOptions.Default);
        Assert.Equal(new[] { "multi", "single" }, fused.Select(candidate => candidate.DocKey).ToArray());
    }

    [Fact]
    public void Fuse_TiesBreakByStoreOrder()
    {
        var globalDoc = Candidate("doc-z", summaryRank: 1, store: "global", storeOrder: 1);
        var projectDoc = Candidate("doc-a", summaryRank: 1, store: "project", storeOrder: 0);
        var fused = RrfFusion.Fuse([globalDoc, projectDoc], SearchOptions.Default);
        Assert.Equal(new[] { "doc-a", "doc-z" }, fused.Select(candidate => candidate.DocKey).ToArray());
    }

    [Fact]
    public void Fuse_TiesBreakByDocKeyOrdinal()
    {
        var docB = Candidate("doc-b", summaryRank: 1);
        var docA = Candidate("doc-a", summaryRank: 1);
        var fused = RrfFusion.Fuse([docB, docA], SearchOptions.Default);
        Assert.Equal(new[] { "doc-a", "doc-b" }, fused.Select(candidate => candidate.DocKey).ToArray());
    }

    [Fact]
    public void Fuse_CustomOptions_RespectWeightsAndK()
    {
        var options = new SearchOptions { SummaryWeight = 1.0, ChunkWeight = 0, FtsWeight = 0, RrfK = 10 };
        var candidate = Candidate(summaryRank: 2);
        AssertClose(1.0 / 12, RrfFusion.Score(candidate, options));
    }
}
