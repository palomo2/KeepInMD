using System.Text;
using KeepInMD.Embeddings;

namespace KeepInMD.Tests.Embeddings;

/// <summary>
/// Validates <see cref="XlmRobertaTokenizer"/> against the ground-truth
/// fixtures generated at dev time by the official Python `tokenizers`
/// library (0.22.2), the same library that backs the HuggingFace fast
/// tokenizers. Both candidate models are checked against all fixture cases;
/// every mismatch is collected so one run shows the full damage.
/// </summary>
public class XlmRobertaTokenizerTests
{
    private static readonly Lazy<XlmRobertaTokenizer> E5 = new(
        () => XlmRobertaTokenizer.Load(
            ModelFiles.Resolve(ModelFiles.E5Tokenizer),
            ModelFiles.Resolve(ModelFiles.E5TokenizerConfig)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<XlmRobertaTokenizer> MiniLm = new(
        () => XlmRobertaTokenizer.Load(
            ModelFiles.Resolve(ModelFiles.MiniLmTokenizer),
            ModelFiles.Resolve(ModelFiles.MiniLmTokenizerConfig)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    [Fact]
    public void E5MatchesPythonOracleFixtures()
    {
        RequireModels();

        var failures = new StringBuilder();
        foreach (var fixture in TokenizerFixtures.All)
        {
            var actual = E5.Value.Encode(fixture.Text);
            if (!actual.SequenceEqual(fixture.E5Ids))
            {
                failures.AppendLine(DescribeMismatch(fixture.Text, fixture.E5Ids, actual));
            }
        }

        Assert.True(failures.Length == 0, $"e5 fixture mismatches:{Environment.NewLine}{failures}");
    }

    [Fact]
    public void MiniLmMatchesPythonOracleFixtures()
    {
        RequireModels();

        var failures = new StringBuilder();
        foreach (var fixture in TokenizerFixtures.All)
        {
            var actual = MiniLm.Value.Encode(fixture.Text);
            if (!actual.SequenceEqual(fixture.MiniLMIds))
            {
                failures.AppendLine(DescribeMismatch(fixture.Text, fixture.MiniLMIds, actual));
            }
        }

        Assert.True(failures.Length == 0, $"MiniLM fixture mismatches:{Environment.NewLine}{failures}");
    }

    [Fact]
    public void MaxSequenceLengthComesFromTokenizerConfig()
    {
        RequireModels();

        // Both tokenizer_config.json files declare model_max_length: 512.
        Assert.Equal(512, E5.Value.MaxSequenceLength);
        Assert.Equal(512, MiniLm.Value.MaxSequenceLength);
    }

    [Fact]
    public void LongInputsAreTruncatedToMaxSequenceLength()
    {
        RequireModels();

        // ~600 pieces: beyond the 510-piece budget, so the result must be
        // exactly 510 pieces + the two template special tokens.
        var text = string.Join(' ', Enumerable.Repeat("word", 600));

        var e5Ids = E5.Value.Encode(text);
        Assert.Equal(512, e5Ids.Count);
        Assert.Equal(0, e5Ids[0]);
        Assert.Equal(2, e5Ids[^1]);

        var miniLmIds = MiniLm.Value.Encode(text);
        Assert.Equal(512, miniLmIds.Count);
        Assert.Equal(0, miniLmIds[0]);
        Assert.Equal(2, miniLmIds[^1]);
    }

    private static void RequireModels()
    {
        if (ModelFiles.ModelsDirectory is null)
        {
            Assert.Skip(
                "models/ directory not found; tokenizer fixture tests require the downloaded model files.");
        }
    }

    private static string DescribeMismatch(string text, int[] expected, IReadOnlyList<int> actual)
    {
        var firstDiff = -1;
        for (var i = 0; i < Math.Max(expected.Length, actual.Count); i++)
        {
            if (i >= expected.Length || i >= actual.Count || expected[i] != actual[i])
            {
                firstDiff = i;
                break;
            }
        }

        return $"{Describe(text)}: expected {expected.Length} ids, actual {actual.Count}; " +
               $"first difference at index {firstDiff}; " +
               $"expected = [{Window(expected, firstDiff)}], actual = [{Window(actual, firstDiff)}]";
    }

    private static string Window(IReadOnlyList<int> ids, int firstDiff)
    {
        var start = Math.Max(0, firstDiff - 3);
        return string.Join(",", ids.Skip(start).Take(8));
    }

    private static string Describe(string text) =>
        text.Length == 0
            ? "''"
            : text.Length <= 32
                ? $"'{text.Replace("\n", "\\n").Replace("\t", "\\t")}'"
                : $"'{text[..32].Replace("\n", "\\n")}...'";
}