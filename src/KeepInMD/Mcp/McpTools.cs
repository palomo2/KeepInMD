using System.Diagnostics;
using KeepInMD.Application;
using KeepInMD.Cli;
using KeepInMD.Domain;
using KeepInMD.Embeddings;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace KeepInMD.Mcp;

/// <summary>
/// The eight <c>memory_*</c> tool methods (contracts §3): thin wrappers on
/// <see cref="MemoryService"/>. Every parameter is OPTIONAL at the SDK level
/// on purpose: the exact contracts schemas (with their required lists) are
/// injected on the registered tools, and missing/invalid values must produce
/// OUR validation payload — not the SDK's generic "error occurred invoking"
/// message, which carries no code and no opId.
/// <para>
/// Per call: a fresh store detection + config + service (runtime config
/// edits and stores created via <c>memory_init</c> mid-session are picked
/// up), one operation id, start/ok/failed log lines on stderr. Note content
/// and query text are NEVER logged (contracts §1.4): queries appear only
/// as length + truncated SHA-256.
/// </para>
/// <para>
/// The embedding service is SESSION-scoped (audit M1): ONE instance shared
/// across all tool calls instead of a fresh ONNX session per call (model
/// load from disk every time) — the wrapper is disposed by
/// <see cref="McpServerSession"/> at shutdown. Known trade-off: a model-path
/// config change mid-session does not rebuild the already-loaded service;
/// restart the server for that.
/// </para>
/// <para>
/// KNOWN DIVERGENCE (audit M9, accepted): argument-TYPE binding happens
/// inside the SDK (MEAI <c>AIFunction</c> parameter binding) BEFORE the tool
/// method runs, so a wrong-typed value (e.g. <c>topK: "abc"</c> where the
/// schema says integer, or <c>tags: "string"</c> where it says array) never
/// reaches the manual validation below — the client receives the SDK's
/// generic "An error occurred invoking 'X'." error instead of our
/// {code,message,opId} payload. Missing or wrong-ENUM/FORMAT values DO
/// arrive as null/invalid strings and produce our payload (all parameters
/// are optional at the SDK level for exactly that reason). The remaining
/// interception points are the SDK's [Experimental] request filters; not
/// worth the experimental dependency for a rare client bug. Behavior is
/// pinned by <c>Validation_WrongTypedArgument_SdkGenericError_PinnedDivergence</c>.
/// </para>
/// </summary>
internal sealed class McpTools
{
    private readonly McpHost _host;
    private readonly ILogger _logger;
    private readonly IEmbeddingService _embeddings;

    public McpTools(McpHost host, ILogger logger, IEmbeddingService embeddings)
    {
        _host = host;
        _logger = logger;
        _embeddings = embeddings;
    }

    // ---------- memory_init ----------

    public async Task<CallToolResult> Init(
        string? store = null,
        CancellationToken cancellationToken = default)
    {
        var call = Begin("memory_init", $"store={store ?? "project"}");
        try
        {
            var result = await BuildService(needsEmbeddings: false)
                .InitializeAsync(new InitRequest { Store = store }, cancellationToken);
            call.Succeed($"storeRoot={result.StoreRoot} alreadyInitialized={result.AlreadyInitialized}");
            return McpResults.Ok(result);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- memory_create ----------

    public async Task<CallToolResult> Create(
        string? store = null,
        string? docKey = null,
        string? title = null,
        string? kind = null,
        string? summary = null,
        IReadOnlyList<string>? tags = null,
        RelationsInput? relations = null,
        string? contentMd = null,
        CancellationToken cancellationToken = default)
    {
        var call = Begin("memory_create", $"store={store ?? "auto"} docKey={docKey}");
        try
        {
            var request = new CreateNoteRequest
            {
                DocKey = Require("docKey", docKey),
                Title = Require("title", title),
                Kind = WireParsing.ParseEnumValue<DocumentKind>(kind, "kind")
                    ?? throw new KeepInMdException(ErrorCode.Validation, "missing required parameter 'kind'."),
                Summary = summary,
                Tags = tags ?? [],
                // SupersededBy is ignored on create (DTO contract); only the
                // caller-declared arcs (related / supersedes) are stored.
                Relations = relations is null
                    ? null
                    : new NoteRelations
                    {
                        Related = [.. relations.Related ?? []],
                        Supersedes = [.. relations.Supersedes ?? []],
                        SupersededBy = null,
                    },
                ContentMd = Require("contentMd", contentMd),
                Store = ParseStore(store),
            };

            var result = await BuildService(needsEmbeddings: true).CreateNoteAsync(request, cancellationToken);
            call.Succeed($"docKey={result.DocKey} store={result.Store} filePath={result.FilePath}");
            return McpResults.Ok(result);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- memory_update ----------

    public async Task<CallToolResult> Update(
        string? store = null,
        string? docKey = null,
        string? title = null,
        string? summary = null,
        IReadOnlyList<string>? tags = null,
        string? contentMd = null,
        string? mode = null,
        CancellationToken cancellationToken = default)
    {
        var call = Begin("memory_update", $"store={store ?? "auto"} docKey={docKey}");
        try
        {
            var request = new UpdateNoteRequest
            {
                DocKey = Require("docKey", docKey),
                // Null fields stay unchanged; "no field to change" is a
                // service-level validation error (contracts §3.3).
                Title = title,
                Summary = summary,
                Tags = tags,
                ContentMd = contentMd,
                Mode = WireParsing.ParseEnumValue<UpdateMode>(mode, "mode"),
                Store = ParseStore(store),
            };

            var result = await BuildService(needsEmbeddings: true).UpdateNoteAsync(request, cancellationToken);
            call.Succeed($"docKey={result.DocKey} status={result.Status} filePath={result.FilePath}");
            return McpResults.Ok(result);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- memory_search ----------

    public async Task<CallToolResult> Search(
        string? query = null,
        string? kind = null,
        IReadOnlyList<string>? tags = null,
        string? status = null,
        int? topK = null,
        string? store = null,
        CancellationToken cancellationToken = default)
    {
        // Query text never reaches logs (contracts §1.4): length + truncated
        // SHA-256 only — even at debug level.
        var queryDigest = query is null
            ? "queryLength=0"
            : $"queryLength={query.Length} querySha={ContentHasher.Sha256Hex(query)[..12]}";
        var call = Begin("memory_search", $"{queryDigest} store={store ?? "auto"}");
        try
        {
            var request = new SearchRequest
            {
                Query = Require("query", query),
                Kind = WireParsing.ParseEnumValue<DocumentKind>(kind, "kind"),
                Tags = tags ?? [],
                Status = WireParsing.ParseEnumValue<SearchStatusFilter>(status, "status")
                    ?? SearchStatusFilter.Active,
                // 0 = "unset": the application layer substitutes the configured
                // default (search.topK) and clamps to 1..50 (contracts §3.4).
                TopK = topK ?? 0,
                Store = ParseStore(store),
            };

            var result = await BuildService(needsEmbeddings: true).SearchAsync(request, cancellationToken);
            call.Succeed($"results={result.Count}");
            return McpResults.Ok(result);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- memory_get ----------

    public async Task<CallToolResult> Get(
        string? docKey = null,
        string? store = null,
        bool? allVersions = null,
        CancellationToken cancellationToken = default)
    {
        var call = Begin("memory_get", $"store={store ?? "auto"} docKey={docKey}");
        try
        {
            // Validate BEFORE BuildService (audit L20): the receiver of the
            // await chain is evaluated first, so an inlined BuildService(...)
            // would surface store_not_initialized instead of the validation
            // error when no store exists yet.
            var docKeyValidated = Require("docKey", docKey);
            var storeScope = ParseStore(store);
            var result = await BuildService(needsEmbeddings: false).GetNoteAsync(
                new GetNoteRequest
                {
                    DocKey = docKeyValidated,
                    Store = storeScope,
                    AllVersions = allVersions ?? false,
                },
                cancellationToken);
            call.Succeed($"docKey={result.DocKey} status={result.Status} filePath={result.FilePath}");
            return McpResults.Ok(result);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- memory_link ----------

    public async Task<CallToolResult> Link(
        string? sourceKey = null,
        string? targetKey = null,
        string? type = null,
        string? store = null,
        CancellationToken cancellationToken = default)
    {
        var call = Begin("memory_link", $"store={store ?? "auto"} sourceKey={sourceKey} targetKey={targetKey}");
        try
        {
            // Validate BEFORE BuildService — see the Get comment (audit L20).
            var source = Require("sourceKey", sourceKey);
            var target = Require("targetKey", targetKey);
            var relationType = WireParsing.ParseEnumValue<RelationType>(type, "type")
                ?? throw new KeepInMdException(ErrorCode.Validation, "missing required parameter 'type'.");
            var storeScope = ParseStore(store);

            var result = await BuildService(needsEmbeddings: false).LinkNotesAsync(
                new LinkNoteRequest
                {
                    SourceKey = source,
                    TargetKey = target,
                    Type = relationType,
                    Store = storeScope,
                },
                cancellationToken);
            call.Succeed($"sourceKey={result.SourceKey} targetKey={result.TargetKey} relationsUpdated={result.RelationsUpdated}");
            return McpResults.Ok(result);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- memory_delete ----------

    public async Task<CallToolResult> Delete(
        string? docKey = null,
        bool? hard = null,
        string? store = null,
        CancellationToken cancellationToken = default)
    {
        var call = Begin("memory_delete", $"store={store ?? "auto"} docKey={docKey} hard={hard ?? false}");
        try
        {
            // Validate BEFORE BuildService — see the Get comment (audit L20).
            var docKeyValidated = Require("docKey", docKey);
            var storeScope = ParseStore(store);

            var result = await BuildService(needsEmbeddings: false).DeleteNoteAsync(
                new DeleteNoteRequest
                {
                    DocKey = docKeyValidated,
                    Hard = hard, // null takes the configured deleteMode (default soft)
                    Store = storeScope,
                },
                cancellationToken);
            call.Succeed($"docKey={result.DocKey} mode={result.Mode}");
            return McpResults.Ok(result);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- memory_reindex ----------

    public async Task<CallToolResult> Reindex(
        bool? full = null,
        string? store = null,
        CancellationToken cancellationToken = default)
    {
        var call = Begin("memory_reindex", $"store={store ?? "auto"} full={full ?? false}");
        try
        {
            var report = await BuildService(needsEmbeddings: true).ReindexAsync(
                new ReindexRequest
                {
                    Full = full ?? false,
                    Store = ParseStore(store),
                },
                cancellationToken);
            call.Succeed(
                $"created={report.Created} updated={report.Updated} unchanged={report.Unchanged} " +
                $"removed={report.Removed} modelRebuild={report.ModelRebuild} warnings={report.Warnings.Count}");
            return McpResults.Ok(report);
        }
        catch (KeepInMdException ex)
        {
            return call.Fail(ex);
        }
        catch (Exception ex)
        {
            return call.FailUnexpected(ex);
        }
    }

    // ---------- per-call plumbing ----------

    /// <summary>
    /// Builds a fresh service per tool call: store detection walks up from
    /// the start directory again and the config is reloaded, so stores
    /// created via <c>memory_init</c> or config edits mid-session take
    /// effect on the next call (contracts §4 idempotency/restart).
    /// The embedding service is the session-scoped one shared across calls
    /// (audit M1) — only the store/config detection is per call.
    /// </summary>
    private MemoryService BuildService(bool needsEmbeddings)
    {
        var (resolver, settings) = StoreBootstrap.Resolve(_host.StartDirectory, _host.GlobalRootOverride);

        if (needsEmbeddings && _host.EmbeddingOverride is null)
        {
            // Fail fast on missing model files BEFORE touching the store
            // (same rule as the CLI verbs). Cheap existence checks only —
            // the tokenizer/ONNX load stays lazy until the first call. The
            // shared service resolves its own paths with the same logic on
            // first use, so check and service agree on the model location.
            ModelPaths.Resolve(settings, _host.ModelsDir);
        }

        return new MemoryService(resolver, _embeddings);
    }

    private CallScope Begin(string tool, string detail)
    {
        var opId = KeepInMdException.NewOpId();
        _logger.LogInformation("op={OpId} {Tool} start {Detail}", opId, tool, detail);
        return new CallScope(this, tool, opId, Stopwatch.StartNew());
    }

    private static string Require(string paramName, string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new KeepInMdException(ErrorCode.Validation, $"missing required parameter '{paramName}'.")
            : value;

    private static StoreScope ParseStore(string? value) =>
        WireParsing.ParseEnumValue<StoreScope>(value, "store") ?? StoreScope.Auto;

    /// <summary>One tool invocation: operation id, timing and log/payload mapping.</summary>
    private readonly record struct CallScope(McpTools Owner, string Tool, string OpId, Stopwatch Stopwatch)
    {
        public void Succeed(string detail) =>
            Owner._logger.LogInformation(
                "op={OpId} {Tool} ok {Detail} duration={Duration}ms",
                OpId, Tool, detail, Stopwatch.ElapsedMilliseconds);

        /// <summary>
        /// Maps a domain failure to the shared error payload (contracts §1.4):
        /// the SURFACE operation id (not the exception's own) so the stderr
        /// log line and the <c>opId</c> field correlate — same rule as the
        /// CLI <c>--json</c> errors.
        /// </summary>
        public CallToolResult Fail(KeepInMdException ex)
        {
            Owner._logger.LogError(
                "op={OpId} {Tool} failed code={Code} duration={Duration}ms message={Message}",
                OpId, Tool, ex.Code.ToWireCode(), Stopwatch.ElapsedMilliseconds, ex.Message);
            return McpResults.Error(ex.Code, ex.Message, OpId, (ex as CreateConflictException)?.Existing);
        }

        public CallToolResult FailUnexpected(Exception ex)
        {
            // Full exception details go to stderr only; the tool payload never
            // echoes unexpected messages, which may carry note content or
            // personal paths (contracts §1.3 "internal").
            Owner._logger.LogError(
                ex,
                "op={OpId} {Tool} internal error duration={Duration}ms",
                OpId, Tool, Stopwatch.ElapsedMilliseconds);
            return McpResults.Error(
                ErrorCode.Internal,
                "unexpected internal error; details were written to stderr",
                OpId);
        }
    }
}

/// <summary>
/// Wire shape of the <c>memory_create</c> <c>relations</c> parameter
/// (contracts §3.2): only the caller-declared arcs; <c>supersededBy</c> is
/// service-managed and ignored on input.
/// </summary>
public sealed record RelationsInput
{
    public IReadOnlyList<string>? Related { get; init; }

    public IReadOnlyList<string>? Supersedes { get; init; }
}

/// <summary>
/// Tool result construction (contracts §1.2): success carries the DTO
/// serialized through the SINGLE wire path (<see cref="WireJson"/> — the
/// same options as the CLI <c>--json</c> output); failure carries
/// <c>isError: true</c> with the shared <c>{ code, message, opId }</c>
/// payload plus the create-conflict <c>existing</c> metadata.
/// </summary>
internal static class McpResults
{
    public static CallToolResult Ok<TValue>(TValue payload) => new()
    {
        Content = [new TextContentBlock { Text = WireJson.Serialize(payload) }],
    };

    public static CallToolResult Error(
        ErrorCode code,
        string message,
        string opId,
        ExistingNoteInfo? existing = null) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = WireJson.SerializeError(code, message, opId, existing) }],
    };
}