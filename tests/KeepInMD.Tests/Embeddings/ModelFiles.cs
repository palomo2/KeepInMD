namespace KeepInMD.Tests.Embeddings;

/// <summary>
/// Locates the gitignored models/ directory at the repository root. Tests
/// that need the real model and tokenizer files skip when it is absent
/// (fresh clones, machines without the downloaded artifacts).
/// </summary>
internal static class ModelFiles
{
    public const string E5Onnx = "multilingual-e5-small.onnx";
    public const string E5Tokenizer = "multilingual-e5-small.tokenizer.json";
    public const string E5TokenizerConfig = "multilingual-e5-small.tokenizer_config.json";

    public const string MiniLmOnnx = "paraphrase-multilingual-MiniLM-L12-v2.onnx";
    public const string MiniLmTokenizer = "paraphrase-multilingual-MiniLM-L12-v2.tokenizer.json";
    public const string MiniLmTokenizerConfig = "paraphrase-multilingual-MiniLM-L12-v2.tokenizer_config.json";

    /// <summary>Absolute path of the models/ directory, or null when absent.</summary>
    public static string? ModelsDirectory { get; } = Find();

    /// <summary>Resolves a file name inside models/.</summary>
    public static string Resolve(string fileName) =>
        ModelsDirectory is null
            ? throw new InvalidOperationException(
                "models/ directory not found; skip the test before resolving model files.")
            : System.IO.Path.Combine(ModelsDirectory, fileName);

    private static string? Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = System.IO.Path.Combine(directory.FullName, "models");
            if (Directory.Exists(candidate)
                && File.Exists(System.IO.Path.Combine(candidate, E5Tokenizer)))
            {
                return candidate;
            }
        }

        return null;
    }
}