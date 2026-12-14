using System.Text.Json;
using KeepInMD.Embeddings;

namespace KeepInMD.Tests.Embeddings;

/// <summary>
/// Direct tests of <see cref="PrecompiledCharsmap"/> against cases verified
/// by the Python oracle (`tokenizer.normalizer.normalize_str`). Inputs avoid
/// runs of 2+ spaces on purpose: the oracle ran the full e5 normalizer chain
/// (charsmap + Replace), so multi-space results would not be charsmap-only
/// ground truth.
/// </summary>
public class PrecompiledCharsmapTests
{
    private static readonly Lazy<PrecompiledCharsmap> Charsmap = new(
        () => PrecompiledCharsmap.FromBase64(LoadCharsmapBase64()),
        LazyThreadSafetyMode.ExecutionAndPublication);

    [Theory]
    // NFKC compatibility folding.
    [InlineData("\uFF43\uFF41\uFF46\uFF45", "cafe")]          // fullwidth cafe
    [InlineData("\uFF21\uFF22\uFF11\uFF12\uFF13", "AB123")]   // fullwidth AB123
    [InlineData("\uFF11\uFF12\uFF13", "123")]                 // fullwidth digits
    [InlineData("\u2460\u2461", "12")]                        // circled digits
    [InlineData("\uFB01", "fi")]                              // ligature fi
    [InlineData("\u216B", "XII")]                             // roman numeral XII
    [InlineData("\u2166", "VII")]                             // roman numeral VII
    // Composition and whitespace mapping.
    [InlineData("a\u0301", "\u00E1")]                         // a + combining acute -> á
    [InlineData("\u3000", " ")]                               // ideographic space -> space
    [InlineData("x\u00A0y", "x y")]                           // NBSP -> space
    // Unchanged: the charsmap has no entry (verified against the oracle).
    [InlineData("\u300C\u30C6\u30B9\u30C8\u300D", "\u300C\u30C6\u30B9\u30C8\u300D")]
    [InlineData("\u0130\u0307", "\u0130\u0307")]
    [InlineData("\u363F", "\u363F")]
    [InlineData("\u201Cquote\u201D", "\u201Cquote\u201D")]
    public void NormalizesToOracleVerifiedValues(string input, string expected)
    {
        Assert.Equal(expected, Charsmap.Value.Normalize(input));
    }

    [Fact]
    public void EmptyInputNormalizesToEmpty()
    {
        Assert.Equal(string.Empty, Charsmap.Value.Normalize(string.Empty));
    }

    [Fact]
    public void UnmatchedCharactersPassThrough()
    {
        // ASCII letters have no charsmap entry; normalization is identity.
        Assert.Equal("keepinmd", Charsmap.Value.Normalize("keepinmd"));
    }

    private static string LoadCharsmapBase64()
    {
        if (ModelFiles.ModelsDirectory is null)
        {
            throw new InvalidOperationException(
                "models/ directory not found; charsmap tests require the tokenizer.json files.");
        }

        using var document = JsonDocument.Parse(
            File.ReadAllText(ModelFiles.Resolve(ModelFiles.E5Tokenizer)));

        // Search inside the normalizer node only: recursing into the whole
        // document would walk the 250k-entry vocabulary for nothing.
        return FindCharsmap(document.RootElement.GetProperty("normalizer"))
            ?? throw new InvalidDataException("No precompiled_charsmap found in tokenizer.json.");
    }

    private static string? FindCharsmap(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("precompiled_charsmap", out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }

                foreach (var property in element.EnumerateObject())
                {
                    var found = FindCharsmap(property.Value);
                    if (found != null)
                    {
                        return found;
                    }
                }

                return null;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var found = FindCharsmap(item);
                    if (found != null)
                    {
                        return found;
                    }
                }

                return null;

            default:
                return null;
        }
    }
}