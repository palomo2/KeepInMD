using KeepInMD.Application;
using KeepInMD.Domain;
using KeepInMD.Embeddings;

namespace KeepInMD.Cli;

/// <summary>
/// Resolves the ONNX model and tokenizer file paths (architecture §6
/// "Percorso modelli"). Base directories, in priority order:
/// <c>--models-dir</c> flag, <c>KEEPINMD_MODELS</c> env, <c>models/</c>
/// next to the executable, next to the executable. Config values
/// (<c>embedding.modelPath</c> / <c>embedding.tokenizerPath</c>) name the
/// file; relative values resolve against those bases (a configured
/// <c>./models/x.onnx</c>-style path is tolerated and reduced to its file
/// name). The first existing candidate wins; when none exists, a
/// <see cref="ErrorCode.Validation"/> error lists what was tried — v1 never
/// downloads models automatically.
/// </summary>
public static class ModelPaths
{
    /// <summary>Default model file name (brief v10: multilingual-e5-small, eval MRR 1.000).</summary>
    public const string DefaultModelFileName = "multilingual-e5-small.onnx";

    /// <summary>Environment variable pointing at the models directory.</summary>
    public const string ModelsDirEnvironmentVariable = "KEEPINMD_MODELS";

    /// <summary>
    /// Resolved file set for <see cref="OnnxEmbeddingService"/> construction.
    /// </summary>
    /// <param name="ModelPath">Existing ONNX model file.</param>
    /// <param name="TokenizerPath">Existing tokenizer JSON file.</param>
    /// <param name="TokenizerConfigPath">Optional tokenizer config file (null when absent).</param>
    /// <param name="ApplyTaskPrefixes">True for e5-family models ("query: "/"passage: " prefixes).</param>
    public sealed record Resolved(
        string ModelPath,
        string TokenizerPath,
        string? TokenizerConfigPath,
        bool ApplyTaskPrefixes);

    public static Resolved Resolve(StoreSettings settings, string? modelsDirFlag)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var bases = BuildBases(modelsDirFlag);

        var configuredModel = string.IsNullOrWhiteSpace(settings.EmbeddingModelPath)
            ? DefaultModelFileName
            : settings.EmbeddingModelPath!;
        var modelPath = ResolveExisting(configuredModel, bases, "embedding model");

        var modelFileName = Path.GetFileName(modelPath);
        var configuredTokenizer = string.IsNullOrWhiteSpace(settings.EmbeddingTokenizerPath)
            ? Path.GetFileNameWithoutExtension(modelFileName) + ".tokenizer.json"
            : settings.EmbeddingTokenizerPath!;
        var tokenizerPath = ResolveExisting(configuredTokenizer, bases, "tokenizer file");

        // tokenizer_config.json is optional (OnnxEmbeddingService treats it as such).
        var tokenizerConfigPath = TryResolveExisting(
            Path.GetFileNameWithoutExtension(modelFileName) + ".tokenizer_config.json",
            bases);

        // e5-family models require the asymmetric task prefixes (brief v10).
        var applyTaskPrefixes = modelFileName.Contains("e5", StringComparison.OrdinalIgnoreCase);

        return new Resolved(modelPath, tokenizerPath, tokenizerConfigPath, applyTaskPrefixes);
    }

    /// <summary>
    /// Resolves the files and constructs the ONNX embedding service (shared by
    /// the CLI verbs and the MCP tools). Load failures become validation
    /// errors naming the model file; the tokenizer/ONNX load itself happens
    /// inside the service constructor.
    /// </summary>
    public static IEmbeddingService BuildEmbeddingService(StoreSettings settings, string? modelsDirFlag)
    {
        var resolved = Resolve(settings, modelsDirFlag);
        try
        {
            return new OnnxEmbeddingService(
                resolved.ModelPath,
                resolved.TokenizerPath,
                resolved.TokenizerConfigPath,
                resolved.ApplyTaskPrefixes);
        }
        catch (Exception ex) when (ex is not KeepInMdException)
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                $"failed to load the embedding model at '{resolved.ModelPath}': {ex.Message}",
                innerException: ex);
        }
    }

    private static IReadOnlyList<string> BuildBases(string? modelsDirFlag)
    {
        var bases = new List<string>();

        var fromFlagOrEnv = !string.IsNullOrWhiteSpace(modelsDirFlag)
            ? modelsDirFlag
            : Environment.GetEnvironmentVariable(ModelsDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromFlagOrEnv))
        {
            bases.Add(ConfigLoader.ExpandHomePath(fromFlagOrEnv.Trim()));
        }

        bases.Add(Path.Combine(AppContext.BaseDirectory, "models"));
        bases.Add(AppContext.BaseDirectory);
        return bases.Distinct(PathComparer.Instance).ToList();
    }

    private static string ResolveExisting(string configured, IReadOnlyList<string> bases, string what) =>
        TryResolveExisting(configured, bases)
            ?? throw new KeepInMdException(
                ErrorCode.Validation,
                $"{what} not found (looked for '{configured}' in: " +
                $"{string.Join(", ", CandidatePaths(configured, bases))}). " +
                $"Place the model files there, adjust embedding.modelPath in config.json, " +
                $"or pass --models-dir / set {ModelsDirEnvironmentVariable}.");

    private static string? TryResolveExisting(string configured, IReadOnlyList<string> bases)
    {
        if (Path.IsPathRooted(configured) || configured.StartsWith("~", StringComparison.Ordinal))
        {
            var absolute = Path.GetFullPath(ConfigLoader.ExpandHomePath(configured));
            return File.Exists(absolute) ? absolute : null;
        }

        foreach (var candidate in CandidatePaths(configured, bases))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Candidate paths for a configured value: the configured relative path
    /// AND the bare file name against each base, in order (tolerates legacy
    /// "./models/x.onnx" values when the base already points at the models
    /// directory).
    /// </summary>
    private static IEnumerable<string> CandidatePaths(string configured, IReadOnlyList<string> bases)
    {
        var fileName = Path.GetFileName(configured);
        foreach (var baseDirectory in bases)
        {
            yield return Path.GetFullPath(Path.Combine(baseDirectory, configured));
            if (!string.Equals(fileName, configured, StringComparison.Ordinal))
            {
                yield return Path.GetFullPath(Path.Combine(baseDirectory, fileName));
            }
        }
    }

    // OrdinalIgnoreCase on Windows, Ordinal elsewhere: base directories come
    // from the same machine, so this only prevents duplicate entries.
    private static class PathComparer
    {
        public static readonly StringComparer Instance =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }
}
