using System.Text;
using KeepInMD.Cli;
using KeepInMD.Tests.Application;

namespace KeepInMD.Tests.Cli;

/// <summary>
/// Disposable CLI host: a fake project repo (with a <c>.git</c> marker so
/// store detection stops there), a stand-in global root, captured stdout and
/// stderr writers and the deterministic embedding service. Tests drive the
/// real command graph through <see cref="CliApp.RunAsync"/> and assert on
/// exit codes, captured output and on-disk state.
/// </summary>
internal sealed class CliHarness : IDisposable
{
    private readonly TempStore _temp = new("keepinmd-cli");

    public CliHarness(bool withEmbeddingOverride = true)
    {
        // Detection walks up from StartDirectory until .memory/ or .git;
        // the marker pins the project root to this temp repo.
        Directory.CreateDirectory(Path.Combine(RepoRoot, ".git"));
        UseEmbeddingOverride = withEmbeddingOverride;
    }

    /// <summary>Fake project repository root.</summary>
    public string RepoRoot => Path.Combine(_temp.Path, "repo");

    /// <summary>Project memory store root (<c>&lt;repo&gt;/.memory</c>).</summary>
    public string ProjectRoot => Path.Combine(RepoRoot, ".memory");

    /// <summary>Global store root (stands in for <c>~/.keepinmd</c>).</summary>
    public string GlobalRoot => Path.Combine(_temp.Path, "global");

    /// <summary>The temp directory root (content files, empty model dirs, ...).</summary>
    public string TempPath => _temp.Path;

    public StringWriter Stdout { get; } = new();

    public StringWriter Stderr { get; } = new();

    public TestEmbeddingService Embeddings { get; } = new();

    public bool UseEmbeddingOverride { get; }

    /// <summary>
    /// Runs the CLI with the given args; returns the process exit code.
    /// Both capture buffers are cleared first, so each run observes ONLY its
    /// own output (tests chain several commands on one harness).
    /// </summary>
    public Task<int> RunAsync(string[] args, string? stdin = null)
    {
        Stdout.GetStringBuilder().Clear();
        Stderr.GetStringBuilder().Clear();
        return new CliApp(new CliHost
        {
            StartDirectory = RepoRoot,
            GlobalRootOverride = GlobalRoot,
            EmbeddingOverride = UseEmbeddingOverride ? Embeddings : null,
            Stdout = Stdout,
            Stderr = Stderr,
            Stdin = new StringReader(stdin ?? string.Empty),
        }).RunAsync(args);
    }

    /// <summary>Writes a Markdown body file and returns its path.</summary>
    public string WriteContentFile(string name, string content)
    {
        var path = Path.Combine(_temp.Path, name);
        File.WriteAllText(path, content, Encoding.UTF8);
        return path;
    }

    /// <summary>Parses the captured stdout as JSON (fails the test when not JSON).</summary>
    public System.Text.Json.JsonDocument ParseStdoutJson() =>
        System.Text.Json.JsonDocument.Parse(Stdout.ToString());

    public void Dispose() => _temp.Dispose();
}
