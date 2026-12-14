using System.Text.Json;
using KeepInMD.Mcp;
using KeepInMD.Tests.Application;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace KeepInMD.Tests.Mcp;

/// <summary>
/// Disposable MCP harness: a fake project repo (with a <c>.git</c> marker so
/// store detection stops there), a stand-in global root, the REAL server
/// session running in-process over pipe streams and a connected
/// <see cref="McpClient"/> driving it. Only the embedding service is the
/// deterministic stand-in; everything else (tool registration, schema
/// injection, argument binding, serialization, logging) is the production
/// path.
/// </summary>
internal sealed class McpHarness : IAsyncDisposable
{
    private readonly TempStore _temp;
    private readonly CancellationTokenSource _cts;
    private readonly Task _serverTask;

    private McpHarness(
        TempStore temp,
        CancellationTokenSource cts,
        Task serverTask,
        McpServerSession session,
        McpClient client,
        StringWriter stderr)
    {
        _temp = temp;
        _cts = cts;
        _serverTask = serverTask;
        Session = session;
        Client = client;
        Stderr = stderr;
    }

    public static async Task<McpHarness> CreateAsync()
    {
        var temp = new TempStore("keepinmd-mcp");

        // Detection walks up from StartDirectory until .memory/ or .git;
        // the marker pins the project root to this temp repo.
        var repoRoot = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".git"));

        var clientToServer = new PipeStream();
        var serverToClient = new PipeStream();
        var stderr = new StringWriter();

        var session = McpServerSession.Create(new McpHost
        {
            StartDirectory = repoRoot,
            GlobalRootOverride = Path.Combine(temp.Path, "global"),
            EmbeddingOverride = new TestEmbeddingService(),
            Stderr = stderr,
            InputStream = clientToServer,
            OutputStream = serverToClient,
        });

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serverTask = Task.Run(() => session.RunAsync(cts.Token));

        var client = await McpClient.CreateAsync(new StreamClientTransport(clientToServer, serverToClient));
        return new McpHarness(temp, cts, serverTask, session, client, stderr);
    }

    /// <summary>Project memory store root (<c>&lt;repo&gt;/.memory</c>).</summary>
    public string ProjectRoot => Path.Combine(RepoRoot, ".memory");

    /// <summary>Fake project repository root.</summary>
    public string RepoRoot => Path.Combine(_temp.Path, "repo");

    /// <summary>Global store root (stands in for <c>~/.keepinmd</c>).</summary>
    public string GlobalRoot => Path.Combine(_temp.Path, "global");

    /// <summary>Captured stderr log lines (contracts §1.4: logs never go to the protocol).</summary>
    public StringWriter Stderr { get; }

    public McpServerSession Session { get; }

    public McpClient Client { get; }

    public Task<CallToolResult> CallAsync(string toolName, Dictionary<string, object?>? args = null) =>
        Client.CallToolAsync(toolName, args ?? new Dictionary<string, object?>()).AsTask();

    /// <summary>Calls a tool expecting success; returns the parsed JSON payload.</summary>
    public async Task<JsonElement> CallOkAsync(string toolName, Dictionary<string, object?>? args = null)
    {
        var result = await CallAsync(toolName, args);
        Assert.True(result.IsError is not true, $"tool '{toolName}' failed unexpectedly: {TextOf(result)}");
        return JsonDocument.Parse(TextOf(result)).RootElement;
    }

    /// <summary>Calls a tool expecting <c>isError</c>; returns the parsed error payload.</summary>
    public async Task<JsonElement> CallErrorAsync(string toolName, Dictionary<string, object?>? args = null)
    {
        var result = await CallAsync(toolName, args);
        Assert.True(result.IsError is true, $"tool '{toolName}' succeeded unexpectedly: {TextOf(result)}");
        return JsonDocument.Parse(TextOf(result)).RootElement;
    }

    /// <summary>Concatenated text content blocks of a tool result.</summary>
    public static string TextOf(CallToolResult result) =>
        string.Join(string.Empty, result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        _cts.Cancel();

        // The server must observe the cancellation; never hang the test run.
        await Task.WhenAny(_serverTask, Task.Delay(TimeSpan.FromSeconds(5)));
        try
        {
            await _serverTask;
        }
        catch
        {
            // Shutdown races (pipe teardown vs cancellation) are expected.
        }

        Session.Dispose();
        _cts.Dispose();
        _temp.Dispose();
    }
}