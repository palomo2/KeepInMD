using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using KeepInMD.Application;
using KeepInMD.Embeddings;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KeepInMD.Mcp;

/// <summary>
/// Composes the MCP stdio server (contracts §3): the eight <c>memory_*</c>
/// tools registered through the SDK's direct path (no DI/Hosting) against an
/// <see cref="McpTools"/> target. Each tool gets the EXACT contracts §3
/// input schema injected after creation (required lists, enums, patterns,
/// defaults) so the wire contract does not depend on the SDK's schema
/// generation, while argument binding still uses the single wire serialization
/// path (<see cref="WireJson"/> — the same options as the CLI <c>--json</c>
/// output).
/// </summary>
public sealed class McpServerSession : IDisposable
{
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>
    /// The session-scoped embedding service, when THIS session created it
    /// (audit M1). A test-injected <see cref="McpHost.EmbeddingOverride"/>
    /// stays null here: the caller owns that instance and disposes it.
    /// </summary>
    private readonly IDisposable? _sessionEmbeddings;

    private McpServerSession(McpServer server, ILoggerFactory loggerFactory, IDisposable? sessionEmbeddings)
    {
        Server = server;
        _loggerFactory = loggerFactory;
        _sessionEmbeddings = sessionEmbeddings;
    }

    /// <summary>The underlying SDK server (exposed for tests and advanced hosting).</summary>
    public McpServer Server { get; }

    /// <summary>
    /// Builds the session: store detection for the logging config, the stderr
    /// logger (MCP default level: information — contracts §1.4 operational
    /// trace), the tool registrations and the stdio transport over the host
    /// streams.
    /// </summary>
    public static McpServerSession Create(McpHost? host = null)
    {
        host ??= new McpHost();

        // Store detection + merged config, shared with the CLI (the same
        // architecture §7 relocation applies).
        var (_, settings) = StoreBootstrap.Resolve(host.StartDirectory, host.GlobalRootOverride);

        var level = Cli.CliLogging.ResolveLevel(host.Verbose, settings.LoggingLevel, LogLevel.Information);
        var loggerFactory = Cli.CliLogging.Create(host.Stderr, level);
        var logger = loggerFactory.CreateLogger("keepinmd.mcp");

        // The SDK marks SerializerOptions read-only; options must have been
        // used for at least one serialization first (TypeInfoResolver cache).
        JsonSerializer.Serialize("prime", WireJson.Options);

        var serverOptions = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "keepinmd", Title = "KeepInMD", Version = AppVersion },
            ServerInstructions =
                "KeepInMD: local-first, offline memory for AI agents. Markdown files are the " +
                "source of truth and the SQLite index is disposable. Search before writing new " +
                "notes (memory_search); one immutable doc_key per topic; rebuild the index with " +
                "memory_reindex after manual file edits.",
            // Collections must be initialized manually or .Add throws NRE.
            ToolCollection = new McpServerPrimitiveCollection<McpServerTool>(StringComparer.Ordinal),
            ResourceCollection = new McpServerResourceCollection(),
            PromptCollection = new McpServerPrimitiveCollection<McpServerPrompt>(StringComparer.Ordinal),
        };

        // One embedding service per server session (audit M1): shared across
        // all tool calls instead of a fresh ONNX session per call, disposed
        // with the session. The factory resolves settings AT FIRST USE (not
        // here) with the same logic McpTools.BuildService uses for its
        // fail-fast check, so both agree on the model location. A test
        // override is passed through untouched (caller-owned, not disposed).
        IDisposable? sessionOwnedEmbeddings = null;
        IEmbeddingService sharedEmbeddings;
        if (host.EmbeddingOverride is not null)
        {
            sharedEmbeddings = host.EmbeddingOverride;
        }
        else
        {
            var wrapper = new LazyEmbeddingService(() =>
            {
                var (_, factorySettings) = StoreBootstrap.Resolve(host.StartDirectory, host.GlobalRootOverride);
                return Cli.ModelPaths.BuildEmbeddingService(factorySettings, host.ModelsDir);
            });
            sharedEmbeddings = wrapper;
            sessionOwnedEmbeddings = wrapper;
        }

        var tools = new McpTools(host, logger, sharedEmbeddings);

        RegisterTool(serverOptions, tools, "memory_init", nameof(McpTools.Init),
            "Initialize a memory store (global or project): creates the folder structure, default config, empty database and INDEX.md. Idempotent.",
            InitSchema);
        RegisterTool(serverOptions, tools, "memory_create", nameof(McpTools.Create),
            "Create a NEW memory note. Refuses if docKey already exists (returns existing metadata so the caller decides between updating or choosing a new docKey).",
            CreateSchema);
        RegisterTool(serverOptions, tools, "memory_update", nameof(McpTools.Update),
            "Update an existing note. Applies updateMode (default \"superseded\": the old version stays on disk marked superseded, a new file with the same docKey becomes active). Returns previousTitle and impactedReferences.",
            UpdateSchema);
        RegisterTool(serverOptions, tools, "memory_search", nameof(McpTools.Search),
            "Hybrid search (semantic + full-text, RRF fusion) over memory notes. Use BEFORE writing new notes, to check whether a topic already exists.",
            SearchSchema, readOnly: true);
        RegisterTool(serverOptions, tools, "memory_get", nameof(McpTools.Get),
            "Get the full content of a note by docKey (active version by default).",
            GetSchema, readOnly: true);
        RegisterTool(serverOptions, tools, "memory_link", nameof(McpTools.Link),
            "Add or update a relation between two existing notes.",
            LinkSchema);
        RegisterTool(serverOptions, tools, "memory_delete", nameof(McpTools.Delete),
            "Soft-delete a note (move to .archive, status=archived, excluded from default search) or hard-delete with \"hard\": true. Returns impactedReferences: active notes that linked to it.",
            DeleteSchema, destructive: true);
        RegisterTool(serverOptions, tools, "memory_reindex", nameof(McpTools.Reindex),
            "Re-scan the store folder and reconcile the disposable index with the .md files (SHA-256 diff). Use after manual edits/moves outside the tool, or after deleting memory.db.",
            ReindexSchema);

        var transport = new StreamServerTransport(host.InputStream, host.OutputStream, "keepinmd");
        var server = McpServer.Create(transport, serverOptions);
        return new McpServerSession(
            server,
            loggerFactory,
            // Only dispose what THIS session created; a test override is caller-owned.
            sessionOwnedEmbeddings);
    }

    /// <summary>Runs the server until the cancellation token fires (client disconnect / shutdown).</summary>
    public Task RunAsync(CancellationToken cancellationToken) => Server.RunAsync(cancellationToken);

    public void Dispose()
    {
        (Server as IDisposable)?.Dispose();
        _sessionEmbeddings?.Dispose(); // releases the shared ONNX session (audit M1/L5)
        _loggerFactory.Dispose();
    }

    private static void RegisterTool(
        McpServerOptions options,
        McpTools target,
        string name,
        string methodName,
        string description,
        string inputSchema,
        bool readOnly = false,
        bool destructive = false)
    {
        var method = typeof(McpTools).GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Tool method '{methodName}' not found on {nameof(McpTools)}.");

        var tool = McpServerTool.Create(method, target, new McpServerToolCreateOptions
        {
            Name = name,
            Description = description,
            ReadOnly = readOnly,
            Destructive = destructive,
            SerializerOptions = WireJson.Options,
        });

        // Replace the auto-generated schema with the exact contracts §3 schema
        // (deserialized into a detached JsonElement — the parse document may
        // be disposed freely).
        tool.ProtocolTool.InputSchema = JsonSerializer.Deserialize<JsonElement>(inputSchema);

        // ToolCollection is declared nullable on McpServerOptions but always
        // set by Create() (the SDK throws NRE otherwise — probe-verified).
        options.ToolCollection!.Add(tool);
    }

    private static string AppVersion =>
        typeof(McpServerSession).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(McpServerSession).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    // ---------- contracts §3 input schemas (verbatim) ----------

    private const string InitSchema = """
    {
      "type": "object",
      "properties": {
        "store": { "type": "string", "enum": ["project", "global"], "default": "project" }
      }
    }
    """;

    private const string CreateSchema = """
    {
      "type": "object",
      "properties": {
        "store":     { "type": "string", "enum": ["project", "global"] },
        "docKey":    { "type": "string", "pattern": "^[a-z0-9]+(-[a-z0-9]+)*$" },
        "title":     { "type": "string", "minLength": 1 },
        "kind":      { "type": "string", "enum": ["architecture", "troubleshooting", "guides", "sessions"] },
        "summary":   { "type": "string" },
        "tags":      { "type": "array", "items": { "type": "string" } },
        "relations": {
          "type": "object",
          "properties": {
            "related":    { "type": "array", "items": { "type": "string" } },
            "supersedes": { "type": "array", "items": { "type": "string" } }
          }
        },
        "contentMd": { "type": "string", "minLength": 1 }
      },
      "required": ["docKey", "title", "kind", "contentMd"]
    }
    """;

    private const string UpdateSchema = """
    {
      "type": "object",
      "properties": {
        "store":     { "type": "string", "enum": ["project", "global"] },
        "docKey":    { "type": "string" },
        "title":     { "type": "string" },
        "summary":   { "type": "string" },
        "tags":      { "type": "array", "items": { "type": "string" } },
        "contentMd": { "type": "string" },
        "mode":      { "type": "string", "enum": ["superseded", "overwrite"] }
      },
      "required": ["docKey"]
    }
    """;

    private const string SearchSchema = """
    {
      "type": "object",
      "properties": {
        "query":   { "type": "string", "minLength": 1 },
        "kind":    { "type": "string", "enum": ["architecture", "troubleshooting", "guides", "sessions"] },
        "tags":    { "type": "array", "items": { "type": "string" } },
        "status":  { "type": "string", "enum": ["active", "superseded", "archived", "all"], "default": "active" },
        "topK":    { "type": "integer", "minimum": 1, "maximum": 50 },
        "store":   { "type": "string", "enum": ["project", "global", "both"] }
      },
      "required": ["query"]
    }
    """;

    private const string GetSchema = """
    {
      "type": "object",
      "properties": {
        "docKey":      { "type": "string" },
        "store":       { "type": "string", "enum": ["project", "global"] },
        "allVersions": { "type": "boolean", "default": false }
      },
      "required": ["docKey"]
    }
    """;

    private const string LinkSchema = """
    {
      "type": "object",
      "properties": {
        "sourceKey": { "type": "string" },
        "targetKey": { "type": "string" },
        "type":      { "type": "string", "enum": ["related", "supersedes"] },
        "store":     { "type": "string", "enum": ["project", "global"] }
      },
      "required": ["sourceKey", "targetKey", "type"]
    }
    """;

    private const string DeleteSchema = """
    {
      "type": "object",
      "properties": {
        "docKey": { "type": "string" },
        "hard":   { "type": "boolean", "default": false },
        "store":  { "type": "string", "enum": ["project", "global"] }
      },
      "required": ["docKey"]
    }
    """;

    private const string ReindexSchema = """
    {
      "type": "object",
      "properties": {
        "full":  { "type": "boolean", "default": false },
        "store": { "type": "string", "enum": ["project", "global"] }
      }
    }
    """;
}