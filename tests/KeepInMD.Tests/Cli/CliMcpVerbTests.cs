using KeepInMD.Cli;
using KeepInMD.Tests.Application;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace KeepInMD.Tests.Cli;

/// <summary>
/// The <c>mcp</c> verb (contracts §2.9) at the CLI level: the verb starts
/// the real server over injected protocol streams (no options of its own —
/// the globals apply), stdout stays free of logs/protocol, and the process
/// exit code is 0 on a normal shutdown.
/// </summary>
public sealed class CliMcpVerbTests
{
    [Fact]
    public async Task McpVerb_StartsServer_ServesTools_Exit0OnShutdown()
    {
        using var temp = new TempStore("keepinmd-cli-mcp");
        var repoRoot = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".git"));

        var clientToServer = new Mcp.PipeStream();
        var serverToClient = new Mcp.PipeStream();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var app = new CliApp(new CliHost
        {
            StartDirectory = repoRoot,
            GlobalRootOverride = Path.Combine(temp.Path, "global"),
            EmbeddingOverride = new TestEmbeddingService(),
            Stdout = stdout,
            Stderr = stderr,
            McpInputStream = clientToServer,
            McpOutputStream = serverToClient,
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runTask = app.RunAsync(["mcp"], cts.Token);

        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(clientToServer, serverToClient)))
        {
            var tools = await client.ListToolsAsync();
            Assert.Equal(8, tools.Count);

            var init = await client.CallToolAsync("memory_init");
            Assert.False(init.IsError ?? false);
            Assert.True(Directory.Exists(Path.Combine(repoRoot, ".memory")));
        }

        // Normal shutdown: cancellation ends the server loop, exit code 0.
        cts.Cancel();
        Assert.Equal(0, await runTask);

        // stdout carries neither logs nor protocol (contracts §1.4); the
        // operational trace went to stderr.
        Assert.Equal(string.Empty, stdout.ToString());
        Assert.Contains("[INFO", stderr.ToString());
        Assert.Contains("memory_init", stderr.ToString());
    }

    [Fact]
    public async Task McpVerb_StdinEof_GracefulShutdown_Exit0()
    {
        using var temp = new TempStore("keepinmd-cli-mcp-eof");
        var repoRoot = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".git"));

        var clientToServer = new Mcp.PipeStream();
        var serverToClient = new Mcp.PipeStream();
        var app = new CliApp(new CliHost
        {
            StartDirectory = repoRoot,
            GlobalRootOverride = Path.Combine(temp.Path, "global"),
            EmbeddingOverride = new TestEmbeddingService(),
            Stdout = new StringWriter(),
            Stderr = new StringWriter(),
            McpInputStream = clientToServer,
            McpOutputStream = serverToClient,
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runTask = app.RunAsync(["mcp"], cts.Token);

        // The client closes stdin without any further request: the server
        // must treat EOF as a normal shutdown, not a crash (audit M8 noted
        // this path was untested).
        clientToServer.CompleteWriting();

        Assert.Equal(0, await runTask);
    }

    [Fact]
    public async Task McpVerb_Help_ListedAmongVerbs()
    {
        using var temp = new TempStore("keepinmd-cli-mcp-help");
        var repoRoot = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".git"));

        var app = new CliApp(new CliHost
        {
            StartDirectory = repoRoot,
            GlobalRootOverride = Path.Combine(temp.Path, "global"),
            EmbeddingOverride = new TestEmbeddingService(),
            Stdout = new StringWriter(),
            Stderr = new StringWriter(),
        });

        Assert.Equal(0, await app.RunAsync(["mcp", "--help"]));
    }
}