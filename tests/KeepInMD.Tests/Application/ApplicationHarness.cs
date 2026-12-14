using KeepInMD.Application;

namespace KeepInMD.Tests.Application;

/// <summary>
/// Disposable project + global store pair wired into a <see cref="MemoryService"/>
/// with a deterministic embedding service. Both roots live under a fresh temp
/// directory, so tests never touch the real <c>~/.keepinmd</c> or any real project.
/// </summary>
internal sealed class ApplicationHarness : IDisposable
{
    private readonly TempStore _temp = new("keepinmd-app");

    /// <summary>Project memory store root (<c>&lt;repo&gt;/.memory</c>).</summary>
    public string ProjectRoot => Path.Combine(_temp.Path, "repo", ".memory");

    /// <summary>Global store root (stands in for <c>~/.keepinmd</c>).</summary>
    public string GlobalRoot => Path.Combine(_temp.Path, "global");

    public TestEmbeddingService Embeddings { get; } = new();

    public MemoryService CreateService() => new(
        new StoreResolver { ProjectRoot = ProjectRoot, GlobalRoot = GlobalRoot },
        Embeddings);

    /// <summary>Writes <paramref name="json"/> as the project store's config.json.</summary>
    public async Task WriteProjectConfigAsync(string json)
    {
        Directory.CreateDirectory(ProjectRoot);
        await File.WriteAllTextAsync(Path.Combine(ProjectRoot, "config.json"), json);
    }

    public void Dispose() => _temp.Dispose();
}
