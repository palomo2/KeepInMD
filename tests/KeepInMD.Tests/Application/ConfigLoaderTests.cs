using KeepInMD.Application;
using KeepInMD.Domain;

namespace KeepInMD.Tests.Application;

/// <summary>
/// Config merge semantics (architecture §7): project wins over global, deep
/// merge per key (siblings survive), arrays replaced wholesale, malformed or
/// out-of-range values surface as Validation errors.
/// </summary>
public class ConfigLoaderTests : IDisposable
{
    private readonly TempStore _temp = new("keepinmd-config");
    private readonly string _globalRoot;
    private readonly string _projectRoot;

    public ConfigLoaderTests()
    {
        _globalRoot = Path.Combine(_temp.Path, "global");
        _projectRoot = Path.Combine(_temp.Path, "project");
        Directory.CreateDirectory(_globalRoot);
        Directory.CreateDirectory(_projectRoot);
    }

    [Fact]
    public void MissingFiles_FallBackToDefaults()
    {
        var settings = ConfigLoader.Load(_globalRoot, _projectRoot);

        Assert.Equal(UpdateMode.Superseded, settings.UpdateMode);
        Assert.Equal(DeleteMode.Soft, settings.DeleteMode);
        Assert.Equal(6, settings.SearchTopK);
        Assert.Equal(60, settings.SearchOptions.RrfK);
        Assert.Equal(0.40, settings.SearchOptions.SummaryWeight);
        Assert.Equal(0.35, settings.SearchOptions.ChunkWeight);
        Assert.Equal(0.25, settings.SearchOptions.FtsWeight);
        Assert.Equal(384, settings.EmbeddingDimension);
        Assert.Equal(512, settings.EmbeddingMaxTokens);
        Assert.Null(settings.GlobalMemoryRoot);
        Assert.Null(settings.LoggingLevel);
    }

    [Fact]
    public void NullRoots_FallBackToDefaults()
    {
        var settings = ConfigLoader.Load(null, null);

        Assert.Equal(UpdateMode.Superseded, settings.UpdateMode);
        Assert.Equal(6, settings.SearchTopK);
    }

    [Fact]
    public void DeepMerge_ProjectWinsButSiblingsSurvive()
    {
        File.WriteAllText(Path.Combine(_globalRoot, "config.json"), """
        {
          "updateMode": "overwrite",
          "search": {
            "topK": 3,
            "rrf": { "k": 30, "weights": { "summary": 0.50 } }
          }
        }
        """);
        File.WriteAllText(Path.Combine(_projectRoot, "config.json"), """
        {
          "search": { "topK": 9 }
        }
        """);

        var settings = ConfigLoader.Load(_globalRoot, _projectRoot);

        // Project scalar wins...
        Assert.Equal(9, settings.SearchTopK);
        // ...global scalar survives (project has no updateMode)...
        Assert.Equal(UpdateMode.Overwrite, settings.UpdateMode);
        // ...and deep merge keeps the global siblings of the overridden object.
        Assert.Equal(30, settings.SearchOptions.RrfK);
        Assert.Equal(0.50, settings.SearchOptions.SummaryWeight);
        Assert.Equal(0.35, settings.SearchOptions.ChunkWeight); // untouched default
    }

    [Fact]
    public void GlobalMemoryRoot_ExpandsTilde()
    {
        File.WriteAllText(Path.Combine(_globalRoot, "config.json"), """
        { "globalMemoryRoot": "~/keepinmd-custom" }
        """);

        var settings = ConfigLoader.Load(_globalRoot, _projectRoot);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, "keepinmd-custom"), settings.GlobalMemoryRoot);
    }

    [Fact]
    public void MalformedJson_ThrowsValidation()
    {
        File.WriteAllText(Path.Combine(_projectRoot, "config.json"), "{ not json ");

        var ex = Assert.Throws<KeepInMdException>(() => ConfigLoader.Load(_globalRoot, _projectRoot));
        Assert.Equal(ErrorCode.Validation, ex.Code);
        Assert.Contains("config.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidUpdateMode_ThrowsValidation()
    {
        File.WriteAllText(Path.Combine(_globalRoot, "config.json"), """{ "updateMode": "banana" }""");

        var ex = Assert.Throws<KeepInMdException>(() => ConfigLoader.Load(_globalRoot, _projectRoot));
        Assert.Equal(ErrorCode.Validation, ex.Code);
        Assert.Contains("updateMode", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OutOfRangeTopK_ThrowsValidation()
    {
        File.WriteAllText(Path.Combine(_globalRoot, "config.json"), """{ "search": { "topK": 0 } }""");
        Assert.Equal(
            ErrorCode.Validation,
            Assert.Throws<KeepInMdException>(() => ConfigLoader.Load(_globalRoot, _projectRoot)).Code);

        File.WriteAllText(Path.Combine(_globalRoot, "config.json"), """{ "search": { "topK": 51 } }""");
        Assert.Equal(
            ErrorCode.Validation,
            Assert.Throws<KeepInMdException>(() => ConfigLoader.Load(_globalRoot, _projectRoot)).Code);
    }

    [Fact]
    public void NonIntegerTopK_ThrowsValidation()
    {
        File.WriteAllText(Path.Combine(_globalRoot, "config.json"), """{ "search": { "topK": 2.5 } }""");

        var ex = Assert.Throws<KeepInMdException>(() => ConfigLoader.Load(_globalRoot, _projectRoot));
        Assert.Equal(ErrorCode.Validation, ex.Code);
        Assert.Contains("integer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WrongTypeForSearch_ThrowsValidation()
    {
        File.WriteAllText(Path.Combine(_globalRoot, "config.json"), """{ "search": 7 }""");

        var ex = Assert.Throws<KeepInMdException>(() => ConfigLoader.Load(_globalRoot, _projectRoot));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    public void Dispose() => _temp.Dispose();
}
