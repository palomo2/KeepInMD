namespace KeepInMD.Embeddings;

/// <summary>
/// Why an embedding is computed. e5-family models were trained with
/// asymmetric task prefixes ("query: " / "passage: "); other models ignore
/// the distinction. See brief §8.3.
/// </summary>
public enum EmbeddingPurpose
{
    /// <summary>Text used as a search query.</summary>
    Query,

    /// <summary>Text used as an indexed document or chunk (default).</summary>
    Passage,
}
