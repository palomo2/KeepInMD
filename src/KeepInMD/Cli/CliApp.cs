using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using KeepInMD.Application;
using KeepInMD.Domain;
using KeepInMD.Embeddings;
using KeepInMD.Mcp;
using Microsoft.Extensions.Logging;

namespace KeepInMD.Cli;

/// <summary>
/// The keepinmd command graph (contracts §2): one thin verb per operation,
/// each wrapping a <see cref="MemoryService"/> call. Responsibilities of
/// this layer: build the service from the environment (store detection,
/// merged config, model paths), map exceptions to exit codes (the
/// <see cref="ErrorCode"/> values ARE the exit codes, contracts §1.3),
/// print human output or <c>--json</c> DTOs through the single serialization
/// path (<see cref="WireJson"/>), and log to stderr with an operation id
/// (contracts §1.4) — never note content or query text.
/// </summary>
public sealed class CliApp
{
    private readonly CliHost _host;

    // Global options (contracts §2): visible to every verb via Recursive.
    // NOTE: Option<T>'s only ctor in SCL 3.0.1 is (name, params aliases) —
    // descriptions go through the Description property, never a positional
    // second argument (that would silently register as an alias).
    private readonly Option<bool> _verbose = new("--verbose")
    {
        Description = "Log debug lines to stderr (priority: flag > KEEPINMD_LOG_LEVEL env > config logging.level > default).",
        Recursive = true,
    };

    private readonly Option<string?> _modelsDir = new("--models-dir")
    {
        Description = $"Directory holding the ONNX model + tokenizer files (overrides {ModelPaths.ModelsDirEnvironmentVariable} and the models/ folder next to the executable).",
        Recursive = true,
    };

    public CliApp(CliHost? host = null)
    {
        _host = host ?? new CliHost();
    }

    /// <summary>
    /// Parses <paramref name="args"/> and invokes the matching verb; returns
    /// the process exit code (0 ok, 1 internal/parse, 2 not_found,
    /// 3 conflict, 4 validation, 5 store_not_initialized).
    /// </summary>
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        var parseResult = BuildRoot().Parse(args);
        var invocation = new InvocationConfiguration
        {
            Output = _host.Stdout,
            Error = _host.Stderr,
        };
        return await parseResult.InvokeAsync(invocation, cancellationToken);
    }

    // ---------- graph ----------

    private RootCommand BuildRoot()
    {
        var root = new RootCommand(
            "KeepInMD — local-first, offline memory for AI agents: Markdown files are the source of truth, the SQLite index is disposable.");

        root.Add(_verbose);
        root.Add(_modelsDir);

        root.Add(BuildInit());
        root.Add(BuildCreate());
        root.Add(BuildUpdate());
        root.Add(BuildSearch());
        root.Add(BuildGet());
        root.Add(BuildLink());
        root.Add(BuildDelete());
        root.Add(BuildReindex());
        root.Add(BuildMcp());
        return root;
    }

    private Command BuildInit()
    {
        var global = new Option<bool>("--global") { Description = "Initialize the global store (~/.keepinmd) instead of the project store." };
        var rootOption = new Option<string?>("--root") { Description = "Explicit store root (overrides project detection)." };
        var json = JsonOption();

        var command = new Command(
            "init",
            "Initialize a memory store: folders, default config, database schema and INDEX.md. Idempotent.");
        command.Add(global);
        command.Add(rootOption);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("init", parseResult, json, needsEmbeddings: false, cancellationToken,
                async (op, service) =>
                {
                    var rootValue = parseResult.GetValue(rootOption);
                    var request = new InitRequest
                    {
                        Store = parseResult.GetValue(global) ? "global" : null,
                        RootOverride = string.IsNullOrWhiteSpace(rootValue)
                            ? null
                            : ConfigLoader.ExpandHomePath(rootValue),
                    };

                    var result = await service.InitializeAsync(request, cancellationToken);
                    op.Logger.LogInformation(
                        "op={OpId} init storeRoot={StoreRoot} alreadyInitialized={AlreadyInitialized} duration={Duration}ms",
                        op.OpId, result.StoreRoot, result.AlreadyInitialized, op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        stdout.WriteLine(result.AlreadyInitialized
                            ? $"store already initialized: {result.StoreRoot}"
                            : $"initialized store: {result.StoreRoot}");
                        stdout.WriteLine($"  config: {result.ConfigPath}");
                    });
                    return 0;
                }));

        return command;
    }

    private Command BuildCreate()
    {
        var docKey = new Option<string>("--doc-key") { Description = "Note doc_key: lowercase slug (e.g. acme-fix-export-timeout). Immutable.", Required = true };
        var title = new Option<string>("--title") { Description = "Note title.", Required = true };
        var kind = new Option<string>("--kind") { Description = "Note kind: architecture | troubleshooting | guides | sessions.", Required = true };
        var summary = new Option<string?>("--summary") { Description = "One-line summary (indexed separately from the body)." };
        var tags = new Option<string?>("--tags") { Description = "Comma-separated tag list (e.g. acme,timeout)." };
        var contentFile = new Option<string?>("--content-file")
        {
            Description = "Path to the Markdown body file, or '-' to read the body from stdin. Required: long content never passes as a command argument.",
        };
        var store = StoreOption();
        var json = JsonOption();

        var command = new Command(
            "create",
            "Create a new memory note. Refuses (exit 3) when the doc_key already exists and returns its metadata.");
        command.Add(docKey);
        command.Add(title);
        command.Add(kind);
        command.Add(summary);
        command.Add(tags);
        command.Add(contentFile);
        command.Add(store);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("create", parseResult, json, needsEmbeddings: true, cancellationToken,
                async (op, service) =>
                {
                    var noteKind = ParseEnumValue<DocumentKind>(parseResult.GetValue(kind), "--kind")
                        ?? throw new KeepInMdException(ErrorCode.Validation, "--kind must not be empty.");
                    var content = await ReadContentAsync(parseResult.GetValue(contentFile), cancellationToken);

                    var request = new CreateNoteRequest
                    {
                        DocKey = parseResult.GetValue(docKey)!,
                        Title = parseResult.GetValue(title)!,
                        Kind = noteKind,
                        Summary = parseResult.GetValue(summary),
                        Tags = ParseTagList(parseResult.GetValue(tags)) ?? [],
                        ContentMd = content,
                        Store = ParseEnumValue<StoreScope>(parseResult.GetValue(store), "--store") ?? StoreScope.Auto,
                    };

                    var result = await service.CreateNoteAsync(request, cancellationToken);
                    op.Logger.LogInformation(
                        "op={OpId} create docKey={DocKey} store={Store} filePath={FilePath} duration={Duration}ms",
                        op.OpId, result.DocKey, result.Store, result.FilePath, op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        stdout.WriteLine($"created {result.DocKey} in the '{result.Store}' store");
                        stdout.WriteLine($"  file: {result.FilePath}");
                    });
                    return 0;
                }));

        return command;
    }

    private Command BuildUpdate()
    {
        var docKeyArg = new Argument<string>("doc-key") { Description = "Doc key of the note to update." };
        var title = new Option<string?>("--title") { Description = "New title." };
        var summary = new Option<string?>("--summary") { Description = "New summary." };
        var tags = new Option<string?>("--tags") { Description = "Replacement tag list (comma-separated)." };
        var contentFile = new Option<string?>("--content-file") { Description = "Path to the new Markdown body, or '-' to read it from stdin." };
        var mode = new Option<string?>("--mode") { Description = "superseded (default: the old version stays on disk) | overwrite (replace in place)." };
        var store = StoreOption();
        var json = JsonOption();

        var command = new Command(
            "update",
            "Update an existing note. At least one field must change; the response carries the previous title and the impacted references.");
        command.Add(docKeyArg);
        command.Add(title);
        command.Add(summary);
        command.Add(tags);
        command.Add(contentFile);
        command.Add(mode);
        command.Add(store);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("update", parseResult, json, needsEmbeddings: true, cancellationToken,
                async (op, service) =>
                {
                    var contentFileValue = parseResult.GetValue(contentFile);
                    var request = new UpdateNoteRequest
                    {
                        DocKey = parseResult.GetValue(docKeyArg)!,
                        Title = parseResult.GetValue(title),
                        Summary = parseResult.GetValue(summary),
                        Tags = ParseTagList(parseResult.GetValue(tags)),
                        ContentMd = contentFileValue is null
                            ? null
                            : await ReadContentAsync(contentFileValue, cancellationToken),
                        Mode = ParseEnumValue<UpdateMode>(parseResult.GetValue(mode), "--mode"),
                        Store = ParseEnumValue<StoreScope>(parseResult.GetValue(store), "--store") ?? StoreScope.Auto,
                    };

                    var result = await service.UpdateNoteAsync(request, cancellationToken);
                    op.Logger.LogInformation(
                        "op={OpId} update docKey={DocKey} status={Status} impactedCount={ImpactedCount} duration={Duration}ms",
                        op.OpId, result.DocKey, result.Status, result.ImpactedReferences.Count, op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        stdout.WriteLine($"updated {result.DocKey}");
                        stdout.WriteLine($"  previous title: \"{result.PreviousTitle}\"");
                        stdout.WriteLine($"  file: {result.FilePath}  status: {result.Status}");
                        if (result.ImpactedReferences.Count > 0)
                        {
                            stdout.WriteLine($"  impacted references: {string.Join(", ", result.ImpactedReferences)}");
                        }
                    });
                    return 0;
                }));

        return command;
    }

    private Command BuildSearch()
    {
        var queryArg = new Argument<string>("query") { Description = "Search query (hybrid semantic + full-text search)." };
        var kind = new Option<string?>("--kind") { Description = "Filter by note kind." };
        var tag = new Option<string[]>("--tag")
        {
            Description = "Filter by tag (repeatable; tags combine with OR semantics).",
            AllowMultipleArgumentsPerToken = true,
        };
        var topK = new Option<int>("--top-k") { Description = "Result cap (1-50); default comes from config search.topK." };
        var status = new Option<string?>("--status") { Description = "Status filter: active (default) | superseded | archived | all." };
        var store = StoreOption();
        var json = JsonOption();

        var command = new Command(
            "search",
            "Search memory notes (hybrid semantic + full-text, RRF fusion). Use before writing new notes.");
        command.Add(queryArg);
        command.Add(kind);
        command.Add(tag);
        command.Add(topK);
        command.Add(status);
        command.Add(store);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("search", parseResult, json, needsEmbeddings: true, cancellationToken,
                async (op, service) =>
                {
                    var query = parseResult.GetValue(queryArg)!;
                    var request = new SearchRequest
                    {
                        Query = query,
                        Kind = ParseEnumValue<DocumentKind>(parseResult.GetValue(kind), "--kind"),
                        Tags = ParseTags(parseResult.GetValue(tag)),
                        Status = ParseEnumValue<SearchStatusFilter>(parseResult.GetValue(status), "--status")
                            ?? SearchStatusFilter.Active,
                        // 0 = "unset": the application layer substitutes the configured default.
                        TopK = parseResult.GetValue(topK),
                        Store = ParseEnumValue<StoreScope>(parseResult.GetValue(store), "--store") ?? StoreScope.Auto,
                    };

                    var result = await service.SearchAsync(request, cancellationToken);

                    // Query text never reaches logs (contracts §1.4): length +
                    // truncated SHA-256 only.
                    op.Logger.LogInformation(
                        "op={OpId} search queryLength={QueryLength} querySha={QuerySha} results={Count} duration={Duration}ms",
                        op.OpId, query.Length, ContentHasher.Sha256Hex(query)[..12], result.Count,
                        op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        if (result.Count == 0)
                        {
                            stdout.WriteLine("no matches.");
                            return;
                        }

                        stdout.WriteLine($"{result.Count} match(es):");
                        foreach (var hit in result.Hits)
                        {
                            stdout.WriteLine($"{hit.Rank}. {hit.DocKey} | {hit.Title}");
                            stdout.WriteLine(
                                $"   {hit.Kind.ToDbValue()}/{hit.Status.ToDbValue()} @ {hit.Store}" +
                                $"  score={FormatScore(hit.Score)}" +
                                $" (summary={FormatScore(hit.ChannelScores.Summary)} chunk={FormatScore(hit.ChannelScores.Chunk)} fts={FormatScore(hit.ChannelScores.Fts)})");
                            if (!string.IsNullOrWhiteSpace(hit.HeadingPath))
                            {
                                stdout.WriteLine($"   heading: {hit.HeadingPath}");
                            }

                            if (!string.IsNullOrWhiteSpace(hit.Snippet))
                            {
                                stdout.WriteLine($"   snippet: {hit.Snippet}");
                            }
                        }
                    });
                    return 0;
                }));

        return command;
    }

    private Command BuildGet()
    {
        var docKeyArg = new Argument<string>("doc-key") { Description = "Doc key of the note to retrieve." };
        var store = StoreOption();
        var allVersions = new Option<bool>("--all-versions") { Description = "Include the full version chain (status, file, created date per version)." };
        var json = JsonOption();

        var command = new Command(
            "get",
            "Get the full content of a note by doc_key (active version by default).");
        command.Add(docKeyArg);
        command.Add(store);
        command.Add(allVersions);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("get", parseResult, json, needsEmbeddings: false, cancellationToken,
                async (op, service) =>
                {
                    var request = new GetNoteRequest
                    {
                        DocKey = parseResult.GetValue(docKeyArg)!,
                        Store = ParseEnumValue<StoreScope>(parseResult.GetValue(store), "--store") ?? StoreScope.Auto,
                        AllVersions = parseResult.GetValue(allVersions),
                    };

                    var result = await service.GetNoteAsync(request, cancellationToken);
                    op.Logger.LogInformation(
                        "op={OpId} get docKey={DocKey} allVersions={AllVersions} duration={Duration}ms",
                        op.OpId, result.DocKey, request.AllVersions, op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        stdout.WriteLine($"doc_key: {result.DocKey}");
                        stdout.WriteLine($"title:   {result.Title}");
                        stdout.WriteLine($"kind:    {result.Kind}");
                        stdout.WriteLine($"status:  {result.Status}");
                        if (result.Tags.Count > 0)
                        {
                            stdout.WriteLine($"tags:    {string.Join(", ", result.Tags)}");
                        }

                        if (!string.IsNullOrWhiteSpace(result.Summary))
                        {
                            stdout.WriteLine($"summary: {result.Summary}");
                        }

                        stdout.WriteLine($"file:    {result.FilePath}");
                        stdout.WriteLine($"created: {FormatDate(result.CreatedAt)}");
                        stdout.WriteLine($"updated: {FormatDate(result.UpdatedAt)}");

                        var relationParts = new List<string>();
                        if (result.Relations.Related.Count > 0)
                        {
                            relationParts.Add($"related=[{string.Join(", ", result.Relations.Related)}]");
                        }

                        if (result.Relations.Supersedes.Count > 0)
                        {
                            relationParts.Add($"supersedes=[{string.Join(", ", result.Relations.Supersedes)}]");
                        }

                        if (!string.IsNullOrWhiteSpace(result.Relations.SupersededBy))
                        {
                            relationParts.Add($"supersededBy={result.Relations.SupersededBy}");
                        }

                        if (relationParts.Count > 0)
                        {
                            stdout.WriteLine($"relations: {string.Join(" ", relationParts)}");
                        }

                        if (result.Versions is not null)
                        {
                            stdout.WriteLine("versions:");
                            foreach (var version in result.Versions)
                            {
                                stdout.WriteLine($"  {version.Status}  {version.FilePath}  {FormatDate(version.CreatedAt)}");
                            }
                        }

                        stdout.WriteLine("---");
                        stdout.WriteLine(result.Content);
                    });
                    return 0;
                }));

        return command;
    }

    private Command BuildLink()
    {
        var sourceArg = new Argument<string>("source-key") { Description = "Doc key of the source note." };
        var targetArg = new Argument<string>("target-key") { Description = "Doc key of the target note." };
        var type = new Option<string>("--type") { Description = "Relation type: related | supersedes.", Required = true };
        var store = StoreOption();
        var json = JsonOption();

        var command = new Command(
            "link",
            "Add or update a one-way relation between two existing notes (syncs frontmatter and the relations table).");
        command.Add(sourceArg);
        command.Add(targetArg);
        command.Add(type);
        command.Add(store);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("link", parseResult, json, needsEmbeddings: false, cancellationToken,
                async (op, service) =>
                {
                    var relationType = ParseEnumValue<RelationType>(parseResult.GetValue(type), "--type")
                        ?? throw new KeepInMdException(ErrorCode.Validation, "--type must not be empty.");
                    var request = new LinkNoteRequest
                    {
                        SourceKey = parseResult.GetValue(sourceArg)!,
                        TargetKey = parseResult.GetValue(targetArg)!,
                        Type = relationType,
                        Store = ParseEnumValue<StoreScope>(parseResult.GetValue(store), "--store") ?? StoreScope.Auto,
                    };

                    var result = await service.LinkNotesAsync(request, cancellationToken);
                    op.Logger.LogInformation(
                        "op={OpId} link sourceKey={SourceKey} targetKey={TargetKey} type={Type} duration={Duration}ms",
                        op.OpId, result.SourceKey, result.TargetKey, result.Type, op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        stdout.WriteLine($"linked {result.SourceKey} --{result.Type}--> {result.TargetKey}");
                        stdout.WriteLine($"  relations updated: {result.RelationsUpdated}");
                    });
                    return 0;
                }));

        return command;
    }

    private Command BuildDelete()
    {
        var docKeyArg = new Argument<string>("doc-key") { Description = "Doc key of the note to delete." };
        var hard = new Option<bool>("--hard") { Description = "Remove the file and database rows instead of archiving (default comes from config deleteMode)." };
        var store = StoreOption();
        var json = JsonOption();

        var command = new Command(
            "delete",
            "Delete a note: soft-delete moves it to .archive (status=archived), --hard removes file and rows.");
        command.Add(docKeyArg);
        command.Add(hard);
        command.Add(store);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("delete", parseResult, json, needsEmbeddings: false, cancellationToken,
                async (op, service) =>
                {
                    var request = new DeleteNoteRequest
                    {
                        DocKey = parseResult.GetValue(docKeyArg)!,
                        Hard = parseResult.GetValue(hard) ? true : null,
                        Store = ParseEnumValue<StoreScope>(parseResult.GetValue(store), "--store") ?? StoreScope.Auto,
                    };

                    var result = await service.DeleteNoteAsync(request, cancellationToken);
                    op.Logger.LogInformation(
                        "op={OpId} delete docKey={DocKey} mode={Mode} duration={Duration}ms",
                        op.OpId, result.DocKey, result.Mode, op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        stdout.WriteLine($"deleted {result.DocKey} (mode: {result.Mode})");
                        if (result.ImpactedReferences.Count > 0)
                        {
                            stdout.WriteLine($"  impacted references: {string.Join(", ", result.ImpactedReferences)}");
                        }
                    });
                    return 0;
                }));

        return command;
    }

    private Command BuildReindex()
    {
        var full = new Option<bool>("--full") { Description = "Force a complete rebuild (treat every file as changed)." };
        var store = StoreOption();
        var json = JsonOption();

        var command = new Command(
            "reindex",
            "Reconcile the disposable index with the Markdown files (SHA-256 diff); use after manual edits or a deleted memory.db.");
        command.Add(full);
        command.Add(store);
        command.Add(json);

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
            await RunVerbAsync("reindex", parseResult, json, needsEmbeddings: true, cancellationToken,
                async (op, service) =>
                {
                    var request = new ReindexRequest
                    {
                        Full = parseResult.GetValue(full),
                        Store = ParseEnumValue<StoreScope>(parseResult.GetValue(store), "--store") ?? StoreScope.Auto,
                    };

                    var result = await service.ReindexAsync(request, cancellationToken);
                    op.Logger.LogInformation(
                        "op={OpId} reindex created={Created} updated={Updated} unchanged={Unchanged} removed={Removed} modelRebuild={ModelRebuild} duration={Duration}ms",
                        op.OpId, result.Created, result.Updated, result.Unchanged, result.Removed,
                        result.ModelRebuild, op.Stopwatch.ElapsedMilliseconds);

                    PrintResult(json, parseResult, result, stdout =>
                    {
                        stdout.WriteLine(
                            $"created={result.Created} updated={result.Updated} unchanged={result.Unchanged} " +
                            $"removed={result.Removed} modelRebuild={(result.ModelRebuild ? "true" : "false")}");
                        foreach (var warning in result.Warnings)
                        {
                            stdout.WriteLine($"  warning: {warning}");
                        }
                    });
                    return 0;
                }));

        return command;
    }

    /// <summary>
    /// The <c>mcp</c> verb (contracts §2.9): starts the MCP stdio server. No
    /// options of its own — the global <c>--verbose</c> and
    /// <c>--models-dir</c> apply. stdout carries the protocol only and logs
    /// go to stderr (contracts §1.4), so there is no payload surface here:
    /// startup failures are reported as a log line + exit code.
    /// </summary>
    private Command BuildMcp()
    {
        var command = new Command(
            "mcp",
            "Run the MCP stdio server (memory_* tools). stdout carries the protocol only; logs go to stderr.");

        command.SetAction(async (ParseResult parseResult, CancellationToken cancellationToken) =>
        {
            var host = new McpHost
            {
                StartDirectory = _host.StartDirectory,
                GlobalRootOverride = _host.GlobalRootOverride,
                EmbeddingOverride = _host.EmbeddingOverride,
                ModelsDir = parseResult.GetValue(_modelsDir),
                Verbose = parseResult.GetValue(_verbose),
                Stderr = _host.Stderr,
                InputStream = _host.McpInputStream,
                OutputStream = _host.McpOutputStream,
            };

            McpServerSession session;
            try
            {
                session = McpServerSession.Create(host);
            }
            catch (KeepInMdException ex)
            {
                _host.Stderr.WriteLine(CliLogging.FormatLine(
                    LogLevel.Error,
                    $"mcp startup failed code={ex.Code.ToWireCode()} {ex.Message}"));
                return ex.ExitCode;
            }
            catch (Exception ex)
            {
                // Audit M8: anything else (corrupt config IOException during
                // store detection, etc.) must not escape as an unhandled
                // crash. Same contract as the verb pipeline: full details to
                // stderr only, sanitized line + exit 1 on the wire.
                _host.Stderr.WriteLine(ex);
                _host.Stderr.WriteLine(CliLogging.FormatLine(
                    LogLevel.Error,
                    $"mcp startup failed code={ErrorCode.Internal} unexpected internal error; details were written to stderr"));
                return (int)ErrorCode.Internal;
            }

            using (session)
            {
                try
                {
                    await session.RunAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Cancellation (Ctrl+C / harness shutdown) is a normal stop.
                }
            }

            return 0;
        });

        return command;
    }

    // ---------- execution pipeline ----------

    /// <summary>
    /// One operation: resolve stores + config, build the logger and the
    /// service, run <paramref name="action"/>, and map every failure to its
    /// exit code (plus the <c>--json</c> error payload). The stopwatch covers
    /// the whole verb so durations in logs include setup.
    /// </summary>
    private async Task<int> RunVerbAsync(
        string verb,
        ParseResult parseResult,
        Option<bool> jsonOption,
        bool needsEmbeddings,
        CancellationToken cancellationToken,
        Func<CliOperation, MemoryService, Task<int>> action)
    {
        var opId = KeepInMdException.NewOpId();
        var stopwatch = Stopwatch.StartNew();

        StoreResolver resolver;
        StoreSettings settings;
        try
        {
            (resolver, settings) = ResolveStores();
        }
        catch (KeepInMdException ex)
        {
            // Store/config resolution failed before the logger could be built
            // (the configured level may live in the very config that failed).
            _host.Stderr.WriteLine(CliLogging.FormatLine(
                LogLevel.Error,
                $"op={opId} {verb} failed code={ex.Code.ToWireCode()} duration={stopwatch.ElapsedMilliseconds}ms {ex.Message}"));
            ReportErrorPayload(parseResult, jsonOption, ex.Code, ex.Message, opId, existing: null);
            return ex.ExitCode;
        }

        var level = CliLogging.ResolveLevel(
            parseResult.GetValue(_verbose), settings.LoggingLevel, LogLevel.Warning);
        using var loggerFactory = CliLogging.Create(_host.Stderr, level);
        var logger = loggerFactory.CreateLogger("keepinmd.cli");

        MemoryService service;
        try
        {
            IEmbeddingService embeddings;
            if (_host.EmbeddingOverride is not null)
            {
                // Tests: deterministic stand-in, no model files involved.
                embeddings = _host.EmbeddingOverride;
            }
            else
            {
                if (needsEmbeddings)
                {
                    // Fail fast on missing model files BEFORE touching the
                    // store. Cheap existence checks only — the tokenizer/ONNX
                    // load stays lazy until the first embedding call.
                    ModelPaths.Resolve(settings, parseResult.GetValue(_modelsDir));
                }

                embeddings = new LazyEmbeddingService(() => BuildOnnxEmbeddings(parseResult, settings));
            }

            service = new MemoryService(resolver, embeddings);
        }
        catch (KeepInMdException ex)
        {
            return ReportFailure(logger, verb, opId, parseResult, jsonOption, ex, stopwatch);
        }

        var operation = new CliOperation(opId, settings, logger, _host, stopwatch);
        try
        {
            logger.LogDebug("op={OpId} {Verb} start", opId, verb);
            return await action(operation, service);
        }
        catch (KeepInMdException ex)
        {
            return ReportFailure(logger, verb, opId, parseResult, jsonOption, ex, stopwatch);
        }
        catch (Exception ex)
        {
            // Full exception details go to stderr only; the stdout payload
            // (and any human surface) never echoes unexpected messages,
            // which may carry note content or personal paths.
            logger.LogError(
                ex,
                "op={OpId} {Verb} internal error duration={Duration}ms",
                opId, verb, stopwatch.ElapsedMilliseconds);
            ReportErrorPayload(
                parseResult, jsonOption, ErrorCode.Internal,
                "unexpected internal error; details were written to stderr", opId, existing: null);
            return (int)ErrorCode.Internal;
        }
    }

    /// <summary>
    /// Store detection + merged config, with the <c>globalMemoryRoot</c>
    /// relocation applied (architecture §7) — shared with the MCP surface
    /// through <see cref="StoreBootstrap"/>. An explicit
    /// <see cref="CliHost.GlobalRootOverride"/> (tests) always wins.
    /// </summary>
    private (StoreResolver Resolver, StoreSettings Settings) ResolveStores() =>
        StoreBootstrap.Resolve(_host.StartDirectory, _host.GlobalRootOverride);

    private IEmbeddingService BuildOnnxEmbeddings(ParseResult parseResult, StoreSettings settings) =>
        ModelPaths.BuildEmbeddingService(settings, parseResult.GetValue(_modelsDir));

    private int ReportFailure(
        ILogger logger,
        string verb,
        string opId,
        ParseResult parseResult,
        Option<bool> jsonOption,
        KeepInMdException ex,
        Stopwatch stopwatch)
    {
        logger.LogError(
            "op={OpId} {Verb} failed code={Code} duration={Duration}ms message={Message}",
            opId, verb, ex.Code.ToWireCode(), stopwatch.ElapsedMilliseconds, ex.Message);
        ReportErrorPayload(parseResult, jsonOption, ex.Code, ex.Message, opId, (ex as CreateConflictException)?.Existing);
        return ex.ExitCode;
    }

    private void ReportErrorPayload(
        ParseResult parseResult,
        Option<bool> jsonOption,
        ErrorCode code,
        string message,
        string opId,
        ExistingNoteInfo? existing)
    {
        if (!parseResult.GetValue(jsonOption))
        {
            return; // human surfaces already received the error on stderr
        }

        _host.Stdout.WriteLine(WireJson.SerializeError(code, message, opId, existing));
    }

    // ---------- input helpers ----------

    private async Task<string> ReadContentAsync(string? contentFile, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(contentFile))
        {
            throw new KeepInMdException(
                ErrorCode.Validation,
                "note content is required: pass --content-file PATH, or --content-file - to read the body from stdin.");
        }

        if (contentFile == "-")
        {
            return await _host.Stdin.ReadToEndAsync(cancellationToken);
        }

        var path = contentFile.StartsWith("~", StringComparison.Ordinal)
            ? ConfigLoader.ExpandHomePath(contentFile)
            : contentFile;
        if (!File.Exists(path))
        {
            throw new KeepInMdException(ErrorCode.Validation, $"content file not found: '{contentFile}'.");
        }

        return await File.ReadAllTextAsync(path, cancellationToken);
    }

    private static TEnum? ParseEnumValue<TEnum>(string? value, string optionName)
        where TEnum : struct, Enum => WireParsing.ParseEnumValue<TEnum>(value, optionName);

    /// <summary><c>--tags t1,t2</c> (create/update): null stays null ("no change"); the list may be empty.</summary>
    private static IReadOnlyList<string>? ParseTagList(string? value) =>
        value is null
            ? null
            : [.. value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>Search <c>--tag</c> tokens (repeatable, each optionally comma-separated).</summary>
    private static IReadOnlyList<string> ParseTags(string[]? values) =>
        values is null or { Length: 0 }
            ? []
            : [.. values.SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))];

    // ---------- output helpers ----------

    private void PrintResult<TValue>(Option<bool> jsonOption, ParseResult parseResult, TValue result, Action<TextWriter> human)
    {
        if (parseResult.GetValue(jsonOption))
        {
            _host.Stdout.WriteLine(WireJson.Serialize(result));
        }
        else
        {
            human(_host.Stdout);
        }
    }

    private static Option<string?> StoreOption() =>
        new("--store") { Description = "Target store: project | global | both (reads only) | auto (default)." };

    private static Option<bool> JsonOption() =>
        new("--json") { Description = "Emit the machine-readable payload (identical to the MCP tool result) instead of human output." };

    private static string FormatScore(double score) => score.ToString("F4", CultureInfo.InvariantCulture);

    private static string FormatDate(DateTimeOffset value) =>
        value.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    /// <summary>Per-operation context handed to verb actions.</summary>
    private sealed record CliOperation(
        string OpId,
        StoreSettings Settings,
        ILogger Logger,
        CliHost Host,
        Stopwatch Stopwatch);
}

/// <summary>
/// Environment seams of the CLI: where store detection starts, where the
/// global store lives, where output goes and which embedding service to
/// use. Production leaves everything at defaults; tests inject temp roots,
/// captured writers/stdin and the deterministic test embedding service.
/// </summary>
public sealed record CliHost
{
    /// <summary>Directory store detection starts from (default: current directory).</summary>
    public string? StartDirectory { get; init; }

    /// <summary>Explicit global store root; bypasses <c>~/.keepinmd</c> and the config relocation.</summary>
    public string? GlobalRootOverride { get; init; }

    /// <summary>Replaces the ONNX embedding service (tests: deterministic stub).</summary>
    public IEmbeddingService? EmbeddingOverride { get; init; }

    public TextWriter Stdout { get; init; } = Console.Out;

    public TextWriter Stderr { get; init; } = Console.Error;

    public TextReader Stdin { get; init; } = Console.In;

    /// <summary>Protocol input stream of the <c>mcp</c> verb (tests: in-memory pipes).</summary>
    public Stream McpInputStream { get; init; } = Console.OpenStandardInput();

    /// <summary>Protocol output stream of the <c>mcp</c> verb (tests: in-memory pipes).</summary>
    public Stream McpOutputStream { get; init; } = Console.OpenStandardOutput();
}
