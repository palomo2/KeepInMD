using KeepInMD.Embeddings;

namespace KeepInMD.Mcp;

/// <summary>
/// Environment seams of the MCP server (mirrors <c>CliHost</c>): where
/// store detection starts, where logs go, which streams carry the protocol
/// and which embedding service to use. Production leaves everything at the
/// console defaults; tests inject temp roots, in-memory pipe streams and
/// the deterministic test embedding service.
/// </summary>
public sealed record McpHost
{
    /// <summary>Directory store detection starts from (default: current directory).</summary>
    public string? StartDirectory { get; init; }

    /// <summary>Explicit global store root; bypasses <c>~/.keepinmd</c> and the config relocation.</summary>
    public string? GlobalRootOverride { get; init; }

    /// <summary>Replaces the ONNX embedding service (tests: deterministic stub).</summary>
    public IEmbeddingService? EmbeddingOverride { get; init; }

    /// <summary>Models directory override (the CLI <c>--models-dir</c> global option).</summary>
    public string? ModelsDir { get; init; }

    /// <summary><c>--verbose</c> flag: debug logging (contracts §1.4 priority: flag &gt; env &gt; config &gt; default).</summary>
    public bool Verbose { get; init; }

    /// <summary>Every log line goes here (contracts §1.4); never to the protocol streams.</summary>
    public TextWriter Stderr { get; init; } = Console.Error;

    /// <summary>Protocol input stream (client → server). Production: stdin.</summary>
    public Stream InputStream { get; init; } = Console.OpenStandardInput();

    /// <summary>Protocol output stream (server → client). Production: stdout.</summary>
    public Stream OutputStream { get; init; } = Console.OpenStandardOutput();
}