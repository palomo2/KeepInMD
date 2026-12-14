using System.Text.Json;
using System.Text.Json.Nodes;
using KeepInMD.Domain;
using KeepInMD.Search;

namespace KeepInMD.Application;

/// <summary>
/// Loads and merges store configuration (architecture §7): the project
/// <c>config.json</c> is deep-merged over the global one and project values
/// win; arrays are replaced wholesale. Missing files contribute nothing, so
/// a store without any config still works with defaults. Malformed JSON or
/// out-of-range values raise <see cref="ErrorCode.Validation"/> (the config
/// is author-controlled, so a typo must surface, not be silently ignored).
/// </summary>
public static class ConfigLoader
{
    /// <summary>
    /// Effective settings for an operation: global config merged with project
    /// config. Either root may be null (store not detected / not initialized).
    /// </summary>
    public static StoreSettings Load(string? globalRoot, string? projectRoot)
    {
        var global = ReadConfigFile(globalRoot);
        var project = ReadConfigFile(projectRoot);

        JsonNode? merged;
        if (global is null)
        {
            merged = project;
        }
        else if (project is null)
        {
            merged = global;
        }
        else
        {
            Merge(global, project);
            merged = global;
        }

        return merged is null ? new StoreSettings() : MapSettings(merged);
    }

    /// <summary>Expands a leading <c>~</c> to the user profile (config values).</summary>
    public static string ExpandHomePath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, path[2..]);
        }

        return path;
    }

    private static JsonNode? ReadConfigFile(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        var configPath = Path.Combine(root, "config.json");
        if (!File.Exists(configPath))
        {
            return null;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(File.ReadAllText(configPath));
        }
        catch (JsonException ex)
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                $"config.json in '{root}' is not valid JSON: {ex.Message}");
        }

        if (node is null)
        {
            throw new KeepInMdException(ErrorCode.Validation, $"config.json in '{root}' is empty; expected a JSON object.");
        }

        if (node is not JsonObject)
        {
            throw new KeepInMdException(ErrorCode.Validation, $"config.json in '{root}' must be a JSON object.");
        }

        return node;
    }

    /// <summary>Deep-merges <paramref name="overrideNode"/> (project) into <paramref name="baseNode"/> (global), in place.</summary>
    private static void Merge(JsonNode baseNode, JsonNode overrideNode)
    {
        if (baseNode is not JsonObject baseObject || overrideNode is not JsonObject overrideObject)
        {
            return;
        }

        foreach (var (key, value) in overrideObject)
        {
            var existing = baseObject[key];
            if (existing is JsonObject existingObject && value is JsonObject valueObject)
            {
                Merge(existingObject, valueObject);
            }
            else
            {
                baseObject[key] = value is null ? null : JsonNode.Parse(value.ToJsonString());
            }
        }
    }

    private static StoreSettings MapSettings(JsonNode root)
    {
        var settings = new StoreSettings();
        var globalMemoryRoot = GetString(root, "globalMemoryRoot");
        var updateMode = GetString(root, "updateMode");
        var deleteMode = GetString(root, "deleteMode");
        var search = GetObject(root, "search");
        var rrf = GetObject(search, "rrf");
        var weights = GetObject(rrf, "weights");
        var logging = GetObject(root, "logging");
        var embedding = GetObject(root, "embedding");

        var topK = GetInt(search, "topK", 1, 50) ?? 6;
        var rrfK = GetInt(rrf, "k", 0, int.MaxValue) ?? 60;
        var summaryWeight = GetDouble(weights, "summary", 0d, double.MaxValue) ?? 0.40;
        var chunkWeight = GetDouble(weights, "chunk", 0d, double.MaxValue) ?? 0.35;
        var ftsWeight = GetDouble(weights, "fts", 0d, double.MaxValue) ?? 0.25;

        return new StoreSettings
        {
            GlobalMemoryRoot = globalMemoryRoot is null ? null : ExpandHomePath(globalMemoryRoot),
            UpdateMode = ParseUpdateMode(updateMode),
            DeleteMode = ParseDeleteMode(deleteMode),
            SearchTopK = topK,
            SearchOptions = new SearchOptions
            {
                RrfK = rrfK,
                SummaryWeight = summaryWeight,
                ChunkWeight = chunkWeight,
                FtsWeight = ftsWeight,
            },
            LoggingLevel = GetString(logging, "level"),
            EmbeddingModelPath = GetString(embedding, "modelPath"),
            EmbeddingTokenizerPath = GetString(embedding, "tokenizerPath"),
            EmbeddingDimension = GetInt(embedding, "dimension", 1, int.MaxValue) ?? 384,
            EmbeddingMaxTokens = GetInt(embedding, "maxTokens", 1, int.MaxValue) ?? 512,
        };
    }

    private static UpdateMode ParseUpdateMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => UpdateMode.Superseded,
        "superseded" => UpdateMode.Superseded,
        "overwrite" => UpdateMode.Overwrite,
        _ => throw Invalid("updateMode", "must be 'superseded' or 'overwrite'."),
    };

    private static DeleteMode ParseDeleteMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => DeleteMode.Soft,
        "soft" => DeleteMode.Soft,
        "hard" => DeleteMode.Hard,
        _ => throw Invalid("deleteMode", "must be 'soft' or 'hard'."),
    };

    private static KeepInMdException Invalid(string field, string expectation) =>
        new(ErrorCode.Validation, $"config field '{field}' {expectation}.");

    // ---------- typed accessors (missing key -> null; wrong type/value -> Validation) ----------

    private static JsonObject? GetObject(JsonNode? parent, string key)
    {
        if (parent is not JsonObject obj)
        {
            return null;
        }

        if (!obj.TryGetPropertyValue(key, out var node))
        {
            return null;
        }

        return node switch
        {
            null => null,
            JsonObject child => child,
            _ => throw Invalid(key, "must be a JSON object."),
        };
    }

    private static string? GetString(JsonNode? parent, string key)
    {
        if (parent is not JsonObject obj || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        return node is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : throw Invalid(key, "must be a string.");
    }

    private static int? GetInt(JsonNode? parent, string key, int min, int max)
    {
        var value = GetDouble(parent, key, min, max);
        if (value is null)
        {
            return null;
        }

        if (value.Value != Math.Floor(value.Value))
        {
            throw Invalid(key, "must be an integer.");
        }

        return (int)value.Value;
    }

    private static double? GetDouble(JsonNode? parent, string key, double min, double max)
    {
        if (parent is not JsonObject obj || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonValue value || !value.TryGetValue(out double number))
        {
            throw Invalid(key, "must be a number.");
        }

        if (double.IsNaN(number) || number < min || number > max)
        {
            throw Invalid(key, $"must be a number between {min} and {max}.");
        }

        return number;
    }
}