---
title: "AI Memory CLI & MCP Server - Architecture & Requirements Brief"
project_name: "KeepInMD"
status: "requirements-frozen"
date: "2026-12-14"
stack: [".NET", "C#", "SQLite", "FTS5", "ONNX Runtime", "MCP (stdio)", "Markdown"]
target_llms: ["Qwen4 (local, 128k context, vision)", "OpenCode", "Unsloth Desktop"]
---

# AI Memory CLI & MCP Server — Functional Specification and Project Summary

> **v2 (2026-12-13):** Added section 0 "Competitive Landscape" (verified survey of competing projects) as the basis for positioning and naming.

> **v3 (2026-12-14):** Review session — decisions on naming (KeepInMD, CLI `keepinmd`), hybrid fusion (RRF), chunking, index invalidation (SHA-256), `memory_create`/`memory_update` split, `doc_key` identity, concurrency (WAL), secrets policy, deterministic INDEX.md, and code language (English). SQLite schema designed in `doc/sqlite-schema-design-v1.md`.

> **v4 (2026-12-14):** C#/.NET architecture designed in `doc/dotnet-architecture-design-v1.md` (stack, layering, CLI/MCP operational contracts, flows, risks, open decisions); backlog §8.2 updated.

> **v5 (2026-12-14):** Architectural decisions Q1–Q4 confirmed (single project, System.CommandLine, YamlDotNet, global store `~/.keepinmd/` — aligned across all docs); contracts defined in `doc/cli-mcp-contracts-v1.md`.

> **v6 (2026-12-14):** Logging decided: `Microsoft.Extensions.Logging` on stderr (stdout never used), defaults CLI `warning` / MCP `info`, operation id in logs and errors, note content and query text never logged (architecture §6.1, contracts §1.4).

> **v7 (2026-12-14):** Scaffold verified: solution `KeepInMD.slnx` (XML format, SDK 11 default) + `src/KeepInMD` + `tests/KeepInMD.Tests` on `net10.0` (LTS confirmed by the user); packages pinned to the latest stable (Sqlite 11.0.1, OnnxRuntime 1.32.0, MCP 2.4.1, System.CommandLine 3.0.1 — now stable, YamlDotNet 18.1.1, Logging 11.0.1, xunit.v3 4.0.4); tests on Microsoft.Testing Platform (`global.json` → `test.runner`, test project = exe); **FTS5 verified in the SQLitePCLRaw bundle** (smoke test passed → risk §10.1 closed). Clean build: 0 warnings.

> **v8 (2026-12-14):** **Domain + Storage + Index** layers implemented and tested — 89 tests green, build 0 warnings. Consolidated decisions: INDEX.md line format `- kind | doc_key | title | tags | status` (ordered kind → title → doc_key, no volatile timestamps, written only on mutations); name collision within the same month → suffix `-N` (N ≥ 2) via `ResolveAvailablePath`, also used for `.archive/`; heading-aware chunker (H2/H3 with `heading_path`, atomic code fences even oversize, paragraphs as split units, overlap ≤ budget chosen from the closing chunk's trailing paragraphs); deterministic frontmatter emitter (fixed key order §4, double-quoted scalars, inline arrays, UTC timestamps to the second); `doc_key` validation split (parse → `FrontmatterException` = scan warning that does not kill the reindex, write → `DocKeyValidator` = Validation error); supersede order (first mark the old one as superseded, then write the successor — a crash midway converges, the reverse order would violate the "at most one active" invariant). Bugs caught by the tests and fixed: the selected chunker overlap computed **after** the builder reset (always empty) and `VectorCodec.Encode` writing through `array[range]` — in C# range indexing on an array **copies** the slice (`RuntimeHelpers.GetSubArray`), writes silently lost; now `AsSpan`/`Slice`.

> **v9 (2026-12-14):** **Embeddings** layer — faithful C# port of the XLM-R Unigram tokenizer (`XlmRobertaTokenizer` + `UnigramModel` + `PrecompiledCharsmap`, ported from the Rust `tokenizers` 0.22.2 source + `spm_precompiled`), validated with fixtures generated at dev time against the Python `tokenizers` 0.22.2 oracle (16 cases: accents, fullwidth, CJK, emoji, control chars, empty/whitespace-only inputs). **Empirical verification of the alternatives** (user request): `Microsoft.ML.Tokenizers` 3.0.0 now has Unigram support (`CreateFromTokenizerJson`) but **fails 4/16 e5 fixtures and 2/16 MiniLM** against the oracle — structural losses (empty input without `<s>…</s>`, trailing `▁` lost with WhitespaceSplit, control chars → `unk` instead of charsmap removal, `removeExtraWhitespaces` approximation of e5's `Replace(" {2,}")`). The hand-rolled port remains the choice: token fidelity = vector fidelity; the fixture suite is the entry gate for any future re-evaluation. Consolidated choices: a single port for both models (differences only in the pipeline config of `tokenizer.json`); truncation at 512 (`model_max_length` from tokenizer_config.json, the `truncation`/`padding` nodes of tokenizer.json ignored); pooling = masked mean + L2; `query: `/`passage: ` prefixes for e5 at the service level (`EmbeddingPurpose`), MiniLM without prefixes; `OnnxEmbeddingService` with lazy ONNX session, SHA-256 fingerprint of the model file, int64 inputs `input_ids`/`attention_mask`/`token_type_ids`, output `last_hidden_state` [batch, seq, 384]. Three real bugs caught by the validation loop and fixed: (1) the Unigram DP set `hasSingleNode` on a trie node even when **not a leaf** (a strict prefix of a piece), suppressing unk where Rust would offer it — the check belongs inside the leaf branch; (2) `bounds[bn++] = bounds[bn-1] + n` — in C# the left-hand side of the assignment (side effects included) is evaluated **before** the right-hand side, so every character boundary read the empty cell: boundaries silently corrupted (gotcha added to AGENTS.md); (3) the fixture generator emitted `\u1F680` for 🚀 — in C# `\u` takes exactly 4 hex digits (it became U+1F68 + "0"): non-BMP requires 8-digit `\U`. **State: 116/116 tests green, build 0 warnings** — 16/16 fixtures for both models, end-to-end ONNX inference (unit norm, determinism, e5 prefixes, semantic similarity, fingerprint).

> **v10 (2026-12-14):** **Default model choice: `multilingual-e5-small`** (backlog §8.3 closed) via eval harness (§8.3) on a realistic synthetic corpus — 12 IT/EN troubleshooting notes with code snippets (21 chunks via the default `Storage.Chunker`) + 20 queries with known relevance, production pipeline as-is (Chunker → `OnnxEmbeddingService`, cosine over L2 vectors). Metrics: **e5-small MRR 1.000 (20/20 at rank 1)**, P@6 0.292 (ceiling ~0.33: the relevant note contributes with 1–2 chunks out of K=6); **MiniLM MRR 0.938** — two real misses: "Activate.ps1 refused" (prefers `powershell-execution-policy`, a legitimate but unexpected ambiguity) and "git credentials with PAT token" (git note at rank 4, `wifi-dns-flush` on top). Score separation: MiniLM wider (relevant 0.47–0.85 vs irrelevant 0.16–0.46), e5 compressed (0.86–0.92 vs 0.79–0.85) — irrelevant for search because the fusion is RRF over **ranks**, not scores; only relevant for future relevance thresholds. Identical latency (~21–23 ms/embedding, CPU Ryzen 9 9950X, 41 inferences each). Decision motivation: perfect ranking on the battery + native retrieval task (`query:`/`passage:` prefixes already implemented and tested) + same size (384 dim) and speed. MiniLM remains a documented option (prefix-less fallback). Harness in `.opencode/temp/evalharness/` (results.md included): re-run when real notes exist; promotable to the repo if it becomes a regression tool. **State unchanged: 116/116 tests green, build 0 warnings.**

> **v11 (2026-12-14):** **Search** layer implemented and tested — 146/146 tests green, build 0 warnings. `HybridSearchEngine` (Search namespace, new file `src/KeepInMD/Search/`): per store it runs three candidate channels — document vectors from `document_embeddings` (text "title+summary+tags", not a chunk), chunk vectors from `chunk_embeddings` aggregated to the document via the best chunk, and full-text over `documents_fts` + `chunks_fts` in a single `UNION ALL` ordered by bm25 — then fuses the ranks with **weighted RRF** (`score = Σ w_c/(k + rank_c)`, k=60, weights 0.40/0.35/0.25 on summary/chunk/fts, defined in `SearchOptions`). Recorded choices: (1) **deviation from architecture doc §3.5** — the `MultiStoreSearchEngine` planned as a separate class is **folded into `HybridSearchEngine`** (multi-store constructor; every hit carries its own store label; resolving the request's `Store` field stays with the caller layer, CLI/MCP/application); (2) a single query embedding per search (`EmbeddingPurpose.Query`) reused by both vector channels; (3) FTS MATCH expression = each whitespace-separated term quoted (inner quotes doubled) joined with **OR** — a recall-oriented choice (the vector channels bring precision, bm25 will still favor multi-term matches); the double quotes make the user text inert to FTS operators; (4) filters applied **in SQL** on the candidate sets (`status` default `active`, optional `kind`, `tags` with **OR semantics** — documented); (5) representative snippet: priority chunk > FTS > summary; vector preview = first text collapsed onto one line, max 200 chars; FTS snippet via `snippet()` ~32 tokens; (6) final rank tie-break: store position in the constructor list, then `DocKey` ordinal; (7) stored vector dim ≠ query vector dim → `KeepInMDException(Internal)` (loud failure of corruption; the rebuild on model change should prevent it); no candidate cap in v1 (brute force up to 50–100k chunks per schema doc §4). New surface: `Cosine.Similarity` (double accumulation, zero-norm → 0, length mismatch → `ArgumentException`), `RrfFusion` (`Fuse`/`Score`/`ChannelContributions` over `RrfCandidate`), `StoreIndex(name, repository)`, `SearchFilter` in Domain (with `From(SearchRequest)`), `EmbeddingSearchRow`/`FtsSearchRow` in Index, three new repo methods (`LoadSummarySearchRows`/`LoadChunkSearchRows`/`SearchFullTextRows` — additive, the existing vector methods remain). Tests: cosine, RRF fusion (weight sum, missing channels, tie-break), and end-to-end engine over **real SQLite** (production schema + repo + FTS triggers) with a scripted `IEmbeddingService` and deterministic vectors — ranking, best-chunk aggregation, status/kind/tags-OR filter, TopK with re-numbering, multi-store with the same `doc_key` in two stores, inert special FTS characters, diacritic folding ("perche" matches "perché"), delimited snippet, dim mismatch. Wiring of the `config.json` weights deferred to the Application layer. Next layers: Application services → CLI → MCP (`doc/cli-mcp-contracts-v1.md`).

> **v12 (2026-12-14):** **Application** layer implemented and tested — **201/201 tests green, build 0 warnings**. New files in `src/KeepInMD/Application/`: `StoreResolver`, `StoreContext`, `StoreSettings`, `ConfigLoader`, `ImpactedReferenceFinder`, `ServiceDtos`, `MemoryService`; 55 new tests in `tests/KeepInMD.Tests/Application/` (real stores in temp dirs + deterministic embedding service with a call counter). Recorded choices: (1) **`StoreResolver`** — `Detect` walks up the tree from a starting dir until `.memory/` or a git root; global default `~/.keepinmd`; `IsInitialized` = existing root + `config.json`; `ResolveWriteTarget`: explicit wins, `auto` = project with global fallback, `both` → **Validation** (writes target a single store); `ResolveReadTargets` (search/get): `both`/`auto` = all initialized stores, project first; none → `StoreNotInitialized`. (2) **`StoreContext`** — per-operation bundle (store files + SQLite lazily opened and migrated on first access to `Repository`); disk-only operations (get) never touch the DB; the caller owns the lifecycle (dispose per operation). (3) **`ConfigLoader`** — deep-merge of the global `config.json` with the project one (project wins per key, sibling objects survive, arrays are replaced wholesale, missing files contribute nothing); malformed JSON or out-of-range values → **Validation** (config is author-controlled: a typo must surface); `~` expansion; defaults identical to `DefaultConfigJson` (topK 6, rrf k=60, weights 0.40/0.35/0.25, superseded/soft). (4) **`SearchRequest.TopK`** — the domain default stays **6** (the engine tests depended on it); **0 = "unset" sentinel**: the CLI/MCP surface passes 0 when the user did not specify, `MemoryService` substitutes `search.topK` from config and clamps to 1..50. (5) **`MemoryService`** — one method per operation (init/create/update/search/get/link/delete/reindex); **file-first**: every mutation lands on disk (atomic write) before the index; the service **never logs** (contents and queries must not reach the logs — contracts §1.4; opId logging belongs to the surfaces); returns DTOs that CLI `--json` and MCP will serialize unchanged (single serialization path). (6) **Create conflict** → `CreateConflictException` (typed subclass; `KeepInMdException` from sealed to open) carrying `ExistingNoteInfo` (title/summary/status/updated_at); existence is verified on **disk before** the index (a stale DB must not hide a conflict nor resurrect deleted keys); the message never echoes the note content. (7) **Update** — disk is authoritative (`FindActiveAsync`; missing → NotFound); no field changed → Validation; **superseded** mode (default): new file same doc_key, the old one stays on disk marked `status: superseded` + `relations.superseded_by`, the old row goes to `UpdateStatus(Superseded, successorPath)`; **overwrite** mode: same file rewritten, and if the **body is unchanged** (editing only title/summary/tags) re-chunking and re-embedding are skipped (the stored vectors remain valid) — verified by tests with the call counter; the successor inherits the v1 relations (`supersededBy` cleared). (8) New repo method **`UpdateFileInfo(docId, filePath, status, contentHash)`** for soft delete: preserves doc_id → chunks and vectors survive; the FTS triggers do not fire (they observe only title/summary). (9) **Delete** operates on **all** versions: soft (default or `deleteMode` from config) = `MoveToArchiveAsync` + `UpdateFileInfo` (or `UpsertDocument` if the row is missing — stale index); hard = `DeleteAsync` + `DeleteByDocId` (cascade to chunks/vectors/FTS); `impactedReferences` computed **before** the mutation. (10) **Link** — unidirectional arc: only the source's frontmatter is rewritten (`relationsUpdated: 1`), both keys must exist (any version), self-link → Validation, DB sync via `UpsertDocument`. (11) **Get** — disk only, zero DB; with `both`/`auto` the first store containing the key wins; `allVersions` attaches the chain (status/path/created_at per version). (12) **Reindex** — model fingerprint = `IEmbeddingService.ModelFingerprint` vs `system_info.embedding_model_hash` (written only by reindex itself; first reindex → never a mismatch); mismatch or `--full` → `ClearAll` + full rebuild; SHA-256 diff per file (created/updated/unchanged); files with invalid frontmatter → **warning** (relative path + reason) and the existing row is **kept** (the file still exists); orphan rows (file gone) removed; `.archive/` indexed as `archived`; then INDEX.md regenerated + `last_reindex_at`. The summary channel text = **title + summary (if non-empty) + tags** (schema doc §3), no fallback to the body. (13) `ImpactedReferenceFinder`: `FindLinkingDocKeys(target)` → source keys with an arc toward the target, filtered to **active** versions, ordinal sort, dedup, self-arc excluded. Minor adjacent changes: `KeepInMdException` open for typed subclasses; `UpdateFileInfo` on `IIndexRepository`/`SqliteIndexRepository`; comment on `TopK` in `SearchModels`. Next layers: **CLI** (System.CommandLine, verbs per contracts §2) → **MCP** (stdio, `memory_*` tools per contracts §3) with `JsonStringEnumConverter` + opId logging.

> **v13 (2026-12-14):** **CLI** layer implemented and tested — **245/245 tests green, build 0 warnings**. New files: `Cli/CliApp.cs` (RootCommand + 8 verbs per contracts §2: init/create/update/search/get/link/delete/reindex; the `mcp` verb not yet present), `Cli/CliLogging.cs`, `Cli/ModelPaths.cs`, `Embeddings/LazyEmbeddingService.cs`, `Application/WireJson.cs` (shared with MCP); `Program.cs` reduced to `new CliApp().RunAsync(args)`. Recorded choices: (1) **System.CommandLine 3.0.1 gotcha** — the only `Option<T>` ctor is `(name, params aliases)`: a positional description is silently registered as an alias (ArgumentException on whitespace) — descriptions go through the `Description` property with object initializers; parse errors exit with 1, so the **domain enums (kind/status/mode/type) are parsed manually** in the actions to give exit 4; `RootCommand` adds `--help`/`--version` by itself and `--version` prints the entry assembly's InformationalVersion (csproj `<Version>0.1.0</Version>`); `Task<int>` actions propagate the exit code via `InvokeAsync`. (2) **Single wire serialization path shared with MCP**: `WireJson` (`JsonSerializerDefaults.Web` + camelCase enum converter), `ToWireCode()` snake_case for error codes, `SerializeError` → `{code, message, opId}` + `existing` on conflict; the error payload goes to **stdout** under `--json` (stdout = data only), logs always to stderr. (3) **CLI logging**: minimal custom MEL provider (`ContractLogProvider`/`ContractLogger`) on an injectable `TextWriter` (production `Console.Error`, tests with capturing writers) — chosen over a `ConsoleFormatter` subclass because `LogEntry<T>` does not expose the Timestamp and the console writer is not redirectable in tests; level priority: `--verbose` > env `KEEPINMD_LOG_LEVEL` > config `logging.level` > surface default (CLI warning); one opId per invocation; queries logged only as length + truncated SHA-256 (contracts §1.4). (4) **Model resolution** (`ModelPaths`): bases in order = `--models-dir` ?? env `KEEPINMD_MODELS`, `<AppDir>/models`, `<AppDir>`; for each base the configured path is tried then the file name alone; rooted/`~/` paths used as-is; tokenizer derived with `ChangeExtension(model, ".tokenizer.json")` (optional in config); `applyTaskPrefixes = fileName contains "e5"` (case-insensitive). The embedding-capable verbs **fail fast before touching the store** (exit 4) if the model files are missing — via `LazyEmbeddingService`, which defers ONNX construction to the first real use (`init` never requires models). (5) **GlobalMemoryRoot in two passes**: `Detect()` → load settings → if `settings.GlobalMemoryRoot` differs, rebuild the resolver (`with { GlobalRoot }`) and reload; `CliHost.GlobalRootOverride` (test) always wins and skips the relocation. (6) **`CliHost` record as testability seam**: StartDirectory, GlobalRootOverride, EmbeddingOverride, Stdout/Stderr/Stdin writers — the tests exercise the real command graph on real stores; only the embedding service is the deterministic stand-in. (7) Long content **never from argv**: `--content-file <path>` or `--content-file -` for stdin. (8) **AtomicFileWriter hardening**: the final swap (`File.Replace`/`File.Move`) retries on IOException with a backoff schedule [0, 50, 150, 400] ms — transient antivirus/indexer locks on freshly written files are routine on Windows (observed in the smoke: reindex failed right after an update with "Unable to remove the file to be replaced"); tests both for success after a transient lock and for a persistent lock that fails loudly, preserving the original content and cleaning up the `.tmp-*`. Tests: 40 CLI behavioral tests (exit codes 0/1/2/3/4/5, `--json` payload, stdin, `existing` from metadata on conflict, query privacy in logs, log level priority) + 4 AtomicFileWriter tests = 245 total. **End-to-end smoke test with the real multilingual-e5-small model passed**: all verbs, expected exit codes, verbose logs with `queryLength=`/`querySha=` and no query text; `models/` not copied into the build output (fail-fast verified). Next layer: **MCP** (stdio, `memory_*` tools per contracts §3) with the same `WireJson` + opId logging.

> **v14 (2026-12-14):** The question "what do we have over the known solutions for tokenization/embeddings in .NET?" closed permanently — new **§10 "Alternatives considered for the embeddings pipeline"**: (a) HF→ONNX tokenizer via ONNX Runtime Extensions (yuniko/tokenizer-to-onnx-model + the r/dotnet demo with bge-m3) rejected — per-platform custom-op native dependency with an ABI coupled to the ORT version, black-box tokenizer not unit-testable in-process, manual glue in the samples (offset sorting, hand-built mask), Python conversion step + a `tokenizer.onnx` artifact to ship; (b) BERTTokenizers (ORT C# tutorial) not applicable — wordpiece only and XLM-R/e5 is Unigram, no embeddings post-processing; (c) `Microsoft.ML.Tokenizers` 3.0+ already rejected empirically in v9 (4/16 e5 fixtures, 2/16 MiniLM against the oracle). Added value of the port: 16/16 fidelity vs the Python `tokenizers` 0.22.2 oracle on both models, complete pipeline with loud failure on unsupported nodes, zero dependencies beyond `Microsoft.ML.OnnxRuntime`. Declared trade-offs: no result cache, no offset tracking, scope limited to the two candidate models. Note: the semantic+keyword hybrid of the Reddit post (bge-m3 dense+sparse+ColBERT) is already covered internally by e5 vectors + FTS5 + RRF; e5-small 448 MB FP32 vs bge-m3 ~2.3 GB, consistent with the local-first constraint. **No code changes: 245/245 tests unchanged.**

> **v15 (2026-12-14):** **MCP** layer implemented and tested — **271/271 tests green, build 0 warnings**; the last layer of the implementation. New files: `Mcp/McpHost.cs` (environment seams mirroring `CliHost`: StartDirectory, GlobalRootOverride, EmbeddingOverride, ModelsDir, Verbose, Stderr, protocol streams), `Mcp/McpServerSession.cs` (server composition + §3 schemas verbatim), `Mcp/McpTools.cs` (8 tool methods); the **`mcp`** verb in `Cli/CliApp.cs` (contracts §2.9: no options of its own, globals `--verbose`/`--models-dir`; stdout = protocol only, logs on stderr; startup failure = log line + exit code) + `CliHost.McpInputStream`/`McpOutputStream` (default: console streams; tests: in-memory pipes). Recorded choices: (1) **SDK 2.4.1 via the direct path, verified empirically** (round-trip probe in `.opencode/temp/mcpprobe/` before writing code): no DI/Hosting — `McpServerOptions { ServerInfo, ToolCollection/ResourceCollection/PromptCollection initialized by hand (otherwise `.Add` NREs), McpServerTool.Create(MethodInfo, target, McpServerToolCreateOptions { Name, Description, ReadOnly, Destructive, SerializerOptions }) }` → `McpServer.Create(new StreamServerTransport(stdin, stdout, "keepinmd"), options)` → `RunAsync(ct)`; **`SerializerOptions` must be "primed" with a dummy serialization before use** (the SDK marks it read-only after the first Use). (2) **§3 schemas injected verbatim** after Create via `tool.ProtocolTool.InputSchema` (detached JsonElement): required list, enum, `doc_key` pattern, defaults stay exact — the wire contract does not depend on the SDK's schema generation; **argument binding** still uses `WireJson.Options` (single serialization path, camelCase/enums consistent with the CLI `--json`). (3) **All tool parameters optional/nullable at the SDK level and validated manually**: a missing argument would otherwise produce the SDK's generic error ("error occurred invoking...") without code nor opId; so every failure exits with our `{code, message, opId}` payload (+ `existing` on conflict) via `WireJson.SerializeError` — same codes and same messages as the CLI (enums parsed with `WireParsing`, format `'{param}' must be one of: a | b | c (got 'x').`). (4) **Fresh MemoryService per tool call** (StoreBootstrap + config reloaded): stores created via `memory_init` or config changes mid-session take effect from the next call; per call one opId with start/ok/failed lines on stderr (default **info** for MCP, contracts §1.4), queries logged only as `queryLength` + `querySha` (never text, never content). (5) **CLI↔MCP shared extractions (behavior-preserving)**: `Application/StoreBootstrap.Resolve` (Detect + ConfigLoader + `globalMemoryRoot` relocation — previously inside `CliApp.ResolveStores`), `ModelPaths.BuildEmbeddingService` (Resolve + ONNX construction with exceptions wrapped in Validation), `Application/WireParsing.ParseEnumValue` (the CLI delegates with its own option name `--kind`); `CliApp` is now just wiring. (6) `RelationsInput` (public record) as the wire shape of the nested `relations` parameter of `memory_create` (only caller-declared arcs; `supersededBy` service-managed, ignored in input). (7) **Product fix discovered by the tests**: `Microsoft.Data.Sqlite` has **connection pooling ON by default** — a `Dispose` on the connection returns the handle to the pool instead of closing it, and on Windows the `memory.db` file stays locked while the process lives (it blocked store deletion; critical for the long-running MCP server): `ConnectionFactory` now opens with `Pooling = false` (low-frequency operations, negligible cost). (8) SDK gotchas: `StreamClientTransport` lives in the `ModelContextProtocol.Protocol` namespace (not `.Client`); `McpClient.CallToolAsync` returns `ValueTask` and accepts `IReadOnlyDictionary<string, object?>`; annotations (`readOnlyHint`/`destructiveHint`) travel on `ProtocolTool.Annotations`. Tests: `Mcp/PipeStream` (per-channel duplex in-memory, copied from the probe), `Mcp/McpHarness` (fake repo with `.git` marker + REAL session + connected `McpClient`; only the embedding is the deterministic stand-in), 24 tool-level tests (listing + exact schemas/annotations, full lifecycle init→create→search→get→update-superseded→link→delete soft/hard, reindex after `memory.db` deletion, validation/conflict/not_found payloads with messages identical to the CLI, logs only on stderr never carrying content/query text, opId correlation log↔payload) + 2 tests on the CLI verb with injected streams (server served via pipe, empty stdout, exit 0). **End-to-end smoke test passed with the real exe + the real e5-small model** (`.opencode/temp/mcp-smoke.ps1`): `initialize` handshake (protocol 2025-11-25), `tools/list` with 8 tools, init/create/search/get/delete via newline-delimited JSON-RPC on the process stdio, graceful shutdown on stdin EOF with exit 0, stderr trace with opId per call and queries only as digest. Next steps: `SKILL.md` for the harness (secrets/PII policy) and pre-publish audit.

> **v16 (2026-12-14):** Pre-release prep — **harness skill + audit + README** (backlog §8.7 closed). (1) **`SKILL.md` written** at `skill/keepinmd/SKILL.md`: frontmatter with trigger-based description; tool table with the **exact wire signatures** (parameters from `McpTools.cs`, enum values from `DocumentEnums.cs`: kind architecture/troubleshooting/guides/sessions, store project/global/both/auto, update mode superseded/overwrite, link type related/supersedes, search status active/superseded/archived/all, reindex full?); workflows aligned with §7: search-before-write (with `conflict` handling via the returned `existing` metadata), project/global scope choice, note structure (keyword-dense summary, Problem/Cause/Solution/LINQPad script sections for troubleshooting, kebab-case tags, exact shape of `relations`: `{"related": [...], "supersedes": [...]}`), image handling (descriptive note next to the assets in `assets/`), `impactedReferences` review via `memory_get`, **secrets/PII policy** (no redaction in the tool: the agent is the only line of defense; secrets are referenced by location, never by value); note on `INDEX.md` as a deterministically readable catalog. Installation: copy the folder into the harness's skill dir (OpenCode project `.opencode/skills/keepinmd/`, global `~/.config/opencode/skills/keepinmd/`; compatible `.claude/skills`, `.agents/skills`). (2) **Pre-publish audit executed** (`pre-publish-audit` workflow over the whole working tree minus gitignored paths): **clean** on all surfaces — no local absolute paths/username, no PII (email/IP/hostname), no secrets/credentials/connection strings, no TODO/FIXME/debug leftovers, no temp/backup/`.env` files; "Acme" in the docs = fictional example name. Gaps found → fixed: `.gitignore` now covers `.env`/`.env.*` and `.vscode/`, and the `memory.db*` patterns become `**/.memory/...` (previously root-anchored: a nested store would not have been ignored). (3) **`README.md` written** (English): overview + highlights, requirements (.NET 10 + external ONNX models with expected file names, no auto-download), build, CLI quickstart (exact verbs + options from `CliApp.cs`), model resolution order (`--models-dir` > `KEEPINMD_MODELS` > `models/` next to exe > exe dir, from `ModelPaths.cs`), MCP client config + skill install, exit codes, store/config structure, references to the docs. Still open (already in §8): purge/TTL, publish/trimming decision, name availability check, license choice.

> **v17 (2026-12-14):** **All documentation translated to English** — `README.md` (including the sample note), this brief, `cli-mcp-contracts-v1.md`, `sqlite-schema-design-v1.md`, `dotnet-architecture-design-v1.md`, and `AGENTS.md` are now fully in English. The language policy of principle 6 (§1) is extended accordingly: all technical documentation is in English; only memory-note content may remain in Italian. Example note slugs in the docs were aligned to the English README sample (`acme-fix-export-timeout`). No code changes: 271/271 tests unchanged.

> **v18 (2026-12-14):** **Release readiness: name availability verified + publish decision finalized** (backlog §8.5 and §8.6 closed). (1) **Naming check — all clear:** GitHub user/org `KeepInMD` (API 404 = unregistered), npm `keepinmd` (404), PyPI `keepinmd` (404), crates.io `keepinmd` (404), NuGet `KeepInMD` (0 search hits), domains `keepinmd.com` / `.dev` / `.io` / `.app` (RDAP 404 = unregistered). Web scan finds no exact "KeepInMD"; nearest neighbors: **KeepMD** (keepmd.org — VertexMD Inc's personal health record app, commercial, founded 2024) and **KeepInMind** (mental-health nonprofit). Neither is in the developer-tools space; KeepMD differs by one character and in meaning ("keep medical data"). Residual risk low but to monitor; registries can still reject similar names at upload time (PyPI/crates.io similarity policies). (2) **Publish configuration decided and empirically verified:** win-x64, `--self-contained`, `PublishSingleFile=true`, **`IncludeNativeLibrariesForSelfExtract=true`**, **no trimming**. Artifact: single `KeepInMD.exe` of 95.95 MB, smoke-tested end-to-end with the real binary + real model (init/create/search/get with real ONNX inference on an Italian note; all three RRF channels contributing; `--version` reports `0.1.0+<commit>` — the SDK embeds the source revision automatically). First-run native extraction is fast (< 1 s, cached afterwards). Two findings recorded as gotchas: (a) **without `IncludeNativeLibrariesForSelfExtract` the single-file bundle silently omits `onnxruntime.dll`** (NETSDK1236 names it; the file is neither bundled nor copied next to the exe) — inference dies at runtime; (b) the remaining NETSDK1236 about `.lib` import libraries is benign. (3) **Trimming experiment — empirical, rejected:** `-p:PublishTrimmed=true` shrinks the exe to 38.34 MB (−60%) but emits 5 IL2026 warnings and **breaks `create` at runtime**: reflection-based `System.Text.Json` is disabled by the trimmer → `InvalidOperationException` ("Reflection-based serialization has been disabled") in `DocumentMapper.EncodeAssets`; the same reflection-based paths cover `WireJson.Serialize` and MCP argument binding (the single serialization path of CLI `--json` and MCP). `--version`/`init`/`get` survive, but a memory tool that cannot write index rows is broken. A source-generated `JsonSerializerContext` migration could re-enable trimming; not worth the churn for ~58 MB. **Decision: publish untrimmed.** Artifacts in `.opencode/temp/publish/win-x64/` (gitignored); the failed trimmed experiment kept in `publish/win-x64-trimmed/` for reference. No code changes: 271/271 tests unchanged.

> **v19 (2026-12-14):** **Binary renamed to lowercase `keepinmd`** (user request: the executable name should match the CLI/product name). Implementation: `<AssemblyName>keepinmd</AssemblyName>` in `src/KeepInMD/KeepInMD.csproj` — build/publish artifacts become `keepinmd.dll` / `keepinmd.exe` (`keepinmd` without extension on Unix); `RootNamespace` and every namespace stay `KeepInMD.*`, so **zero code changes** (the only assembly-metadata readers — `InformationalVersion` for the MCP ServerInfo and `app_version` in `system_info` — do not depend on the name). Verified: **271/271 tests green**; the win-x64 single-file artifact republished as `keepinmd.exe` (95.95 MB) passes the end-to-end smoke with the real model (version/init/create/search/get, real ONNX inference, version string `0.1.0+<commit>` unchanged). Docs aligned: README (publish instructions expanded into a full subsection with the lowercase artifact name), `CliAppTests` comment. **Transition note (Windows):** NTFS is case-insensitive — a stale `KeepInMD.exe` artifact cannot coexist with the new `keepinmd.exe`, and a cleanup command aimed at the old name deletes the new one too (hit live during the republish: `Remove-Item KeepInMD.exe` also removed `keepinmd.exe`); clean the publish folder before republishing after this rename. Historical entries above keep the old spelling — they describe the artifacts as they were. No behavior changes: 271/271 tests unchanged.

> **v20 (2026-12-14):** **The project store is not versioned in this repo** (user decision): `.gitignore` now excludes the whole `**/.memory/` folder (previously only the `memory.db*` sidecars, which assumed versioned notes). Rationale + impact assessment, recorded for the per-project versioning decision ahead: notes may carry **local absolute paths** (usernames, machine layout), **pasted credentials** (the tool does no redaction — agent discipline is the only line of defense, §7), **PII about clients** (the skill explicitly targets client histories), internal hostnames/topology, and unpublished decisions — all of which would travel to every remote, public ones included. KeepInMD-specific amplifier: the **supersede model preserves old versions** — a secret fixed in an active note still lives in its superseded copy and in `.archive/` (soft-delete) until hard-deleted; `INDEX.md` and `assets/` travel along. Existing mitigations are procedural only (no-secrets policy in `SKILL.md`/§7; logging never carries note content or query text — length + SHA-256 only); there is **no enforcement in the tool** (no redaction, no scanner). Guidance: public repos → keep `.memory/` unversioned (the default here) or audit before every commit (pre-publish audit / secret scanner as a pre-commit hook); private corporate repos → versioning is reasonable within the private perimeter and recovers the team-memory value. **Design unchanged**: the product still supports versioned project memory as its recommendation; committing is a per-project choice and this repo opts out. README highlight bullet, `SKILL.md` privacy section, §3.6 store description, and the secrets risk row aligned to the per-project framing. No code changes: 271/271 tests unchanged.

> **v21 (2026-12-14):** **Skill versioning + dedicated install guide** (user request). (1) `SKILL.md` now carries its own version — frontmatter `version: 0.1.0` plus a "Versioning" section in the body (OpenCode strips frontmatter when loading a skill into context, so the body line is what the agent sees; both are bumped together on every skill change) — so an installed copy (static files, nothing updates them automatically) can be drift-checked against the repository copy. (2) New user-facing guide **`doc/install.md`** (English): binary acquisition (single-file publish recipe with the v18/v19 hard rules, or build from source), install location + model resolution + PATH, store layout and the per-project versioning caveat, MCP client configuration for **OpenCode** (V2 `mcp.servers` shape, `protocol: "legacy"` rationale, prefixed tool names, pool default, live-apply on save) and **Claude Code** (`claude mcp add --scope user -- keepinmd mcp`, `.mcp.json` stdio entry, automatic protocol negotiation down), generic stdio clients, skill installation paths (including OpenCode's `.claude/skills` / `~/.claude/skills` compatibility discovery — one copy serves both clients), end-to-end verification. (3) **README slimmed accordingly**: the stale V1-shape MCP config example (server name directly under `mcp` — wrong shape for OpenCode V2) removed in favor of a link to the guide, the agent-skill table condensed to prose + link, the publish subsection moved into the guide, `install.md` added to the Documentation list. The user's installed skill copies synced and hash-verified (SHA-256 match) in **both** client directories: `~/.config/opencode/skills/keepinmd/` and `~/.claude/skills/keepinmd/` (the latter created this session — Claude Code discovers personal skills there, same folder Pinokio-managed skills already use). No code changes: 271/271 tests unchanged.

> **v22 (2026-12-14):** **License: MIT** (backlog closed). `LICENSE` file added at the repo root (standard MIT text, "Copyright (c) 2026 Nicola Costanzo"); README gained a MIT badge in the header and a License section linking to the file. Rationale: permissive maximizes adoption for a tool harnesses (OpenCode, Claude Code, other MCP clients) integrate; KeepInMD is local-first with no server-side component, so copyleft (GPL/AGPL) and source-available (BUSL/Elastic) variants protect nothing worth protecting and would only slow integration; the dependency tree is license-clean (ONNX Runtime, System.CommandLine, MCP SDK, Microsoft.Extensions.* — MIT; SQLitePCLRaw — public domain). Apache 2.0 considered (explicit patent grant) and rejected as unnecessary at this scope. GitHub repo description finalized for publication: "Agent memory that lives in Markdown — local-first, fully offline hybrid search over plain .md notes. .NET CLI + MCP stdio server, no cloud, no telemetry." (~154 chars, under GitHub's 350 limit). No code changes: 271/271 tests unchanged.

**Note for resuming this session:** this document summarizes all architectural, functional, and business decisions taken so far. Paste it at the start of a new conversation to continue directly with the CLI/MCP contracts, the C#/.NET implementation, and the harness's `SKILL.md`. The SQLite schema is already designed in `doc/sqlite-schema-design-v1.md`.

---

## 0. Competitive Landscape (survey — 2026-12-13)

The "memory for AI agents" field is **crowded**: almost every candidate name is already taken by memory/LLM projects, often with a nearly identical positioning (local-first + MCP). Summary of the verified name collisions and the project's real differentiators.

### 0.1 Names already taken in the "memory for AI agents" domain

| Name | Who occupies it |
| :--- | :--- |
| Palimpsest | ≥4 memory/agent projects (starhound/palimpsest-memory, JiaY-77/Palimpsest, "Palimpsesto", etc.) |
| Clew | `ClewCode/clew-memory` — MCP + SQLite + FTS5 hybrid: practically our spec |
| Eidetic | ≥3 memory layer projects for Claude Code |
| Anamnesis | anamnesis.smtry.ai — memory for AI sessions with provenance and temporal revision |
| Cairn / agentcairn | several cross-session memory projects for coding agents (Markdown + provenance) |
| Memento | `runmemento.com` (Node, Apache-2.0) and `lfrmonteiro99/memento-mcp` (Node, MIT) — both MCP over SQLite |
| Vestige | `conorluddy/Vestige` — local-first memory for coding agents with CLI + MCP + SQLite |
| Deja / deja-vu | persistent memory for agents over SQLite, with recall via hooks and MCP |
| Reliquary | `c0ze/reliquary` and Reliquary-TC — MCP memory server (Mem0/Qdrant, Obsidian) |
| Quipu | ≥2 local-first agent memory projects with `quipu` CLI + MCP |
| Quire | `Heni-Loukil/quire` — interconnected Markdown wiki from git repos |
| Colophon / Marginalia / Florilegium / Glossa | adjacent note/KB/lint projects (not pure memory-per-agent, but name collisions) |
| Stemma | `theorytoe/stemma` — Markdown knowledge base tool with wikilinks + citations (rejected) |

**Naming conclusion:** the name must be a neologism or a real but rare word not yet claimed by the domain. Remaining candidates to verify on GitHub/npm/PyPI/crates.io: **Scholia**, **Relict**, **Ostinato**. → **Closed on 2026-12-14: the project is named KeepInMD, CLI `keepinmd` (see §0.4).**

### 0.2 Real differentiators vs the closest competitors (the two "Memento")

Both Mementos are **DB-first**: the source of truth lives in SQLite rows (or machine-oriented JSON), unreadable by a human without dedicated tools. Our project is **file-first** in a structural, not declarative, way.

| Aspect | Memento / competitors | Us |
| :--- | :--- | :--- |
| Source of truth | Opaque DB rows | `.md` files with YAML frontmatter, readable/editable/diffable (`ripgrep`, `git diff`, any editor) |
| Derived index | The DB *is* the store (delicate backup/migrations) | Disposable `memory.db`: deletable and rebuildable via `memory_reindex` |
| Note versioning | Audit log / internal supersede in the DB | Natural git on the repo + `supersedes`/`superseded_by` chain in the files themselves |
| Embeddings | Optional, often via cloud APIs (OpenAI/Anthropic keys) | **100% offline in-process ONNX**, zero keys, zero network |
| Distribution | Node.js ≥20 via npm/npx | Single-file self-contained `.NET` executable + `models/` |
| Memory in the git repo | Machine-oriented JSON (team sync) or absent | Project `.memory/` as a curated archive versioned in the customer repo |
| Relations between notes | Absent (`related`, `impacted_references` not planned) | Full relation model with impact feedback to the agent (`impacted_references`) |
| Images/diagrams | Not handled | Local VLM/OCR generating the descriptive `.md` for the `assets/` |
| Target harness | Claude Code / Cursor / Copilot (Node ecosystem) | Local Qwen4 128k + Unsloth Desktop + OpenCode, **.NET-first** |
| Global/project scope | Single store under `$HOME` or per-project | Dual scope with config inheritance (global → project `config.json`) |

### 0.3 Implications for positioning

1. The pitch to differentiate on is not "memory for agents" (generic, saturated) but: **markdown-native, 100% offline, with a disposable index and memory in the project's git repo**.
2. To stress in the README/skill: "delete `memory.db` anytime — your memory is the files, not the index".
3. The name must convey persistence/file-first (or at least not "DB engine") so we are not lumped into the "vector memory server" category.
4. Before cementing the name: verify availability on GitHub org/user, npm, PyPI, crates.io, and domain; register it also as a 3–6 letter CLI prefix (e.g. `s. search`). → **Decision 2026-12-14: CLI `keepinmd` (see §0.4); the 3–6 letter constraint was relaxed in favor of explicitness.**

### 0.4 Naming decision (2026-12-14)

**Product name: KeepInMD. CLI command: `keepinmd`.**

Availability check outcomes:
- **`kmd` rejected:** on npm there is `@bartolli/kmd`, a Markdown vault for Claude Code/Codex with a SQLite index and MCP server (`kmd sync`, `kmd mcp`, `kmd search`, config in `~/.kmd/`) — practically our spec with the CLI name we were considering; on PyPI `kmd` is taken by `stefanholek/kmd` (interpreter framework).
- **`KeepInMD`:** no direct collision found; formal confirmation on GitHub org/user, registries, and domain remains a pre-release ToDo (backlog §8).
- **`keepinmd` as a command:** explicit, conveys the concept ("keep it in Markdown"), no known conflicts.

Market observation: the pattern "Markdown as source of truth + disposable derived index" is converging (`zilliztech/memsearch`, `Bronya0/llm-md-memory`, `@bartolli/kmd`). Validation of the direction; the differentiator remains execution: 100% offline in-process ONNX, dual scope with config inheritance, the `superseded` + `impacted_references` model, `SKILL.md`.

---

## 1. Tool Goal and Vision

Build a **100% local, standalone, portable, harness-independent long-term memory system** (usable from the command line, OpenCode, Unsloth Desktop, or other .NET applications).

The system combines the advantages of **Agentic File Search** (transparency, human readability, versionability, intact code/queries) with those of **hybrid RAG over SQLite** (fast semantic and keyword search even on large archives), avoiding dependencies on cloud, external services, or separate runtimes.

### Core Principles
1. **Markdown as the Single Source of Truth:** all knowledge lives in self-contained `.md` files with YAML frontmatter, directly readable by both the user and any LLM.
2. **SQLite as a Derived Index (`memory.db`):** a single SQLite database file rebuildable at any time from the `.md` files. It speeds up retrieval through hybrid search (vectors + `FTS5` + metadata + relations).
3. **Zero External Dependencies:** a single `.NET` executable (`self-contained`) acting as both a **CLI** and an **MCP server (`stdio`)**, with embeddings generated in-process via **ONNX Runtime** (no need for Ollama or external APIs).
4. **Dual scope:**
   * **Global (`~/.keepinmd/`):** rules, patterns, cross-cutting solutions, and knowledge reusable across projects.
   * **Project (`<project-root>/.memory/`):** memory specific to a project/customer, saved in the repository folder so it is portable and can travel with the project itself. Committing it to git is a **per-project decision** (v20): notes may carry sensitive content, so projects with public remotes may keep the folder unversioned.
5. **Dedicated harness skill (`SKILL.md` / `AGENTS.md`):** the tool will be accompanied by a standard skill to instruct the LLM agent on *when* to search memory, *how* to structure synthesis notes, and *how* to manage updates and linked notes.
6. **Code in English:** source code, comments, identifiers (variables, methods, tables), CLI/MCP/log messages, and the tool's technical documentation are in **English**, so readers can contribute even if not Italian-speaking. Project briefs and memory-note content may remain in Italian. *(Updated in v17: all technical documentation, including this brief, is now in English; only memory-note content may remain in Italian.)*

---

## 2. Summary of Decisions Taken

| Area | Question / Problem | Consolidated decision |
| :--- | :--- | :--- |
| **AI approach** | RAG/external memory vs fine-tuning? | **External memory (hybrid RAG + MD files):** data changes often, contains C#/LINQPad/SQL code that must not be altered, and requires traceability to the source. |
| **Paradigm** | Supermemory, Agentic File Search, or pure RAG? | **Hybrid:** real `.md` files on disk, also explorable with `ripgrep`/`read_file` + a SQLite index (`vectors + FTS5 + relations`) to immediately locate the relevant files. |
| **LLM context management** | How to avoid saturating Qwen4's 128k tokens? | The LLM never loads the archive into chat: it queries the index via MCP, retrieving only the relevant metadata/chunks, and reads whole only the individual `.md` files needed. |
| **Images and diagrams** | How to index schematics, screenshots, and diagrams? | A local multimodal/OCR model (Qwen4 or a compact VLM/OCR) generates a descriptive `.md` saved in memory, linked to the original binary file kept in `assets/`. |
| **Indexing perimeter** | Should the tool automatically index all the repo's code/MD? | **No.** The tool only manages the `memory/` folder (global or project). Any existing `.md` in the project are imported explicitly at the user's request or via MCP tools. |
| **Update policy** | Overwrite existing notes or keep history? | **Configurable (`updateMode`):** default **`superseded`** (keeps history by creating the new version and marking the previous one as superseded), with an **`overwrite`** option to update in place. |
| **Reference and deletion management** | How to handle relations when a note is modified or deleted? | **No automatic cascading `superseded`:** linked (`related`) notes stay active. The tool returns to the LLM the list of impacted active notes (`referencing_docs` / `orphan_references`), leaving the agent the semantic verification of the linked contents. Deletion as `soft-delete` (`.archive/`) by default. |
| **Vectorization strategy** | What to vectorize in SQLite? | **Two levels + FTS5:**<br>1. Summary vector (`title + summary/description + tags`) for broad conceptual searches.<br>2. Section *chunk* vectors for deep technical details.<br>3. `FTS5` text index for exact matches (customer names, SQL tables, errors, codes). |
| **Tech stack** | Language, distribution, and embeddings? | **.NET / C#** (`Microsoft.Data.Sqlite` + `Microsoft.ML.OnnxRuntime` + official MCP SDK), distributed as a `self-contained` executable + `models/` folder for the local ONNX model. |
| **Agent instruction** | How to ensure the LLM uses the tool well? | Define a **`SKILL.md`** for the harness (OpenCode / Unsloth Desktop) with rules on pre-search, standard note templates, and impacted-reference review. |
| **Hybrid results fusion** | Weighted sum of cosine and BM25 is fragile (incomparable scales) | **Reciprocal Rank Fusion (RRF):** per-channel score computed on ranks, per-channel weights in config (`k = 60`). No score normalization. |
| **Chunking** | How to segment notes for embedding? | **Heading-aware:** split on H2/H3, target ~300–500 tokens, minimal overlap (~50). Code blocks (LINQPad scripts, SQL queries) are **atomic chunks**: truncation only at embedding time, the boundary is never split. Each chunk saves the `heading_path` as an anchor in the results. |
| **Index invalidation** | Hash or mtime to know what to re-index? | **SHA-256 over file content** (never mtime: git checkout and copies invalidate it). Comparison with `documents.content_hash` at reindex time; full rebuild only if the embedding model changes. |
| **Note identity** | GUID or readable keys? What if a model reuses a doc_key for a different topic? | **No GUID.** Identity = `doc_key` (validated slug, immutable) within the store; each store has its own `memory.db`, so scope is implicit. Write **split into `memory_create` / `memory_update`**: create on an existing key is *refused* and returns the existing note's metadata; update on a missing key errors. No silent upsert. |
| **File versioning** | How do stable doc_key and multiple versions coexist? | **Topic = identity, file = version.** An update in `superseded` mode creates a new file with the **same doc_key**; at most **one** `active` version per doc_key (DB constraint). `memory_get` by doc_key returns the active version. |
| **Concurrency** | Two harnesses writing to the same store? | **From day one (cost ≈ zero):** SQLite in WAL + `busy_timeout`, atomic `.md` writes (temp file → replace). Last-writer-wins acceptable in a single harness. |
| **Secrets and PII in notes** | Risk of credentials in `.memory/` versioned in the customer repo | **Delegated to the caller:** explicit rule in the `SKILL.md` (never credentials, connection strings, tokens in notes). No redaction in the tool for now. Versioning is a **per-project opt-in** (v20): this repo does not commit `.memory/`; note that superseded/archive copies preserve old content even after a fix, so auditing must cover them too. |
| **INDEX.md** | Git churn on every upsert? | **Deterministic regeneration** (stable order by kind/title/doc_key, no volatile timestamps) and **only on mutations** (create/update/delete/reindex), never during searches. Kept versioned in the repo. |
| **Code language** | Which language to write the tool in? | **English** for code, comments, identifiers, CLI/MCP/log messages, and technical docs (principle 6 in §1). |
| **Distribution** | .NET trimming yes or no? | To be decided at publish time; default **self-contained without trimming**, `models/` external. |
| **Logging** | How to trace operations without leaking content? | **`Microsoft.Extensions.Logging` on stderr** (never stdout: protocol and `--json`). Defaults: CLI `warning`, MCP `info`; override `--verbose` / env / config. **Operation id** in logs and errors. Note content and query text **never** in logs (only length + hash). Detail: architecture §6.1. |

---

## 3. Reference Management Rules (Modification and Deletion)

Responsibility is split between **structural integrity** (automatic in the .NET tool) and **semantic coherence** (guided by the LLM agent through the Skill):

1. **Modification in `superseded` mode (default):**
   * The original note (`v1`, same `doc_key`) is marked `status: "superseded"` and receives `superseded_by: "<file_path_v2>"` (pointer to the successor file; rebuildable via reindex if broken by manual renames). Its history stays frozen.
   * The new note (`v2`) has the **same `doc_key`** (the topic's identity) and a new file `<YYYY-MM>_<doc_key>.md`; it inherits the `related` links of `v1` (unless indicated otherwise). The `supersedes` frontmatter field stays reserved for *cross-topic merge* cases (a new note replacing several different `doc_key`s).
   * External notes linked via `related` are **not** marked `superseded` in cascade (they are distinct entities, not versions of the same document).
2. **Deletion (`memory_delete`):**
   * **Soft-delete (default):** the `.md` file is moved to `.memory/.archive/`, the status becomes `archived`, and it is excluded from standard searches, keeping reference traceability.
   * **Hard-delete (optional):** physically removes the `.md` file and cleans the rows in the SQLite index.
3. **Impact feedback toward the agent:**
   * Every `memory_update` (with `superseded`) or `memory_delete` operation explicitly returns in the tool response the list of active `doc_key`s that referenced the modified/removed note (`impacted_references`). `memory_update` also reports the **previous title**, so the agent immediately realizes if it was updating the wrong note.
   * The agent (instructed by the `SKILL.md`) inspects such linked notes via `memory_get` and proposes or applies updates only if their content became inconsistent.

---

## 4. Standard On-Disk Hierarchy

The structure is identical for both global storage (`~/.keepinmd/`) and project-local storage (`<project>/.memory/`):

```text
.memory/
├── config.json              # Local configuration (optional, inherits from the global)
├── INDEX.md                 # Synthetic map auto-generated from the SQLite index
├── memory.db                # Derived SQLite index (rebuildable from the .md files)
├── architecture/            # Specs, architectural decisions (ADRs), flows
├── troubleshooting/         # Solved problems, customer analyses, LINQPad scripts and SQL queries
├── guides/                  # Conventions, operating procedures, recurring how-tos
├── sessions/                # Structured summaries of work sessions
├── assets/                  # Images, diagrams, screenshots referenced by the .md files
└── .archive/                # Notes archived via soft-delete
```

### File Naming Convention and YAML Frontmatter
* **File name:** `<YYYY-MM>_<doc_key>.md` (e.g. `2026-12_acme-fix-export-timeout.md`).
* **YAML frontmatter (at the top of every `.md` file):**

```yaml
---
doc_key: "acme-fix-export-timeout"
title: "Fix invoice export timeout with SQL query and LINQPad script"
kind: "troubleshooting" # architecture | troubleshooting | guides | sessions
status: "active"        # active | superseded | archived
tags: ["acme", "linqpad", "sql-server", "billing"]
created_at: "2026-12-13T10:00:00Z"
updated_at: "2026-12-13T10:00:00Z"
relations:
  supersedes: []
  superseded_by: null
  related: ["billing-module-architecture"]
assets: ["assets/2026-12_acme-execution-plan.png"]
summary: "Resolved timeout on Acme customer invoice export caused by a lock on the Movements table. Includes LINQPad verification script and optimized SQL query."
---
```

### Identity and Versioning (decision 2026-12-14)

* **The `doc_key` is the stable identity of the topic**, not of the single version: all files of successive versions reuse the same `doc_key`. At most **one** `active` note per `doc_key` per store.
* **`doc_key` format:** validated slug `^[a-z0-9]+(-[a-z0-9]+)*$` (e.g. `acme-fix-export-timeout`). Immutable after creation: a new topic takes a new `doc_key`, never reuse one.
* **The file is the version:** in `superseded` mode every update creates a new file with the current `<YYYY-MM>` prefix; old files stay on disk with `status: superseded`.
* **No GUID:** identity stays readable by humans, LLMs, and `git diff` (a GUID would be opaque and break the file-first philosophy).
* **Cross-store:** `related` relations are intra-store; references to notes in other stores remain textual mentions in the body.

---

## 5. Configuration (`config.json`)

```json
{
  "globalMemoryRoot": "~/.keepinmd",
  "updateMode": "superseded",
  "deleteMode": "soft",
  "embedding": {
    "provider": "onnx",
    "modelPath": "./models/embedding-model.onnx",
    "tokenizerPath": "./models/tokenizer.json",
    "dimension": 384,
    "maxTokens": 512
  },
  "search": {
    "topK": 6,
    "rrf": {
      "k": 60,
      "weights": { "summary": 0.40, "chunk": 0.35, "fts": 0.25 }
    }
  }
}
```

The weights are no longer score multipliers (cosine and BM25 have incomparable scales) but **RRF weights applied to each channel's ranks**: `score(d) = Σ w_c / (k + rank_c(d))`, with `k = 60` as the standard constant.

---

## 6. Planned Operations (Unified CLI + MCP Interface)

The `.NET` executable must expose the same functionality both as CLI subcommands (e.g. `keepinmd search ...`) and as MCP tools (`stdio`):

1. **`memory_init`**: initializes the `.memory/` folder (global or project), creates `config.json`, the subfolders, and `memory.db`.
2. **`memory_create`**: creates a new note (`scope`, `doc_key`, `title`, `kind`, `tags`, `summary`, `relations`, `content_md`). If the key already exists in the store it **refuses** the operation and returns the existing note's metadata (`title`, `summary`, `status`, `updated_at`), so the caller decides whether to run a deliberate update or use a new `doc_key`. Computes the ONNX embeddings (summary + chunks), updates the `.md`, SQLite, and `INDEX.md`.
3. **`memory_update`**: updates an existing note (`doc_key` + fields to change). Applies `updateMode`: `superseded` (new file, same doc_key, v1 marked superseded) or `overwrite` (in place). If the `doc_key` does not exist → error. Updates the `.md`, SQLite, and `INDEX.md`, recomputes the embeddings, and returns the previous title + any `impacted_references`.
4. **`memory_search`**: hybrid search (summary vector + chunk vectors + `FTS5`, fused with **RRF**) with optional filters on `kind`, `tags`, `status` (excludes `superseded` and `archived` by default) and selection of the store to query (`project`, `global`, or both — results labeled per store).
5. **`memory_get`**: retrieves the full content of a document via `doc_key` (including metadata, status, and links to related/previous notes; returns the active version).
6. **`memory_link`**: adds or updates relations (`related`, `supersedes`) between existing `doc_key`s, syncing the YAML frontmatter and the relations table in SQLite.
7. **`memory_delete`**: archives (`soft-delete` into `.archive/`) or removes (`hard-delete`) a note via `doc_key`, returning the list of active notes referencing it (`impacted_references`).
8. **`memory_reindex`**: scans the store's `.md` files, compares the SHA-256 hashes against the index, and re-indexes only changed/new files (full rebuild only if the embedding model changes); updates `INDEX.md` and returns a report (created/updated/unchanged/removed + warnings on invalid frontmatter).

---

## 7. Harness Skill Requirements (`SKILL.md`)

Beyond the .NET binary, a standard `SKILL.md` must be defined for OpenCode / Unsloth Desktop instructing the agent on:
* **Pre-search:** consult `memory_search` (and `INDEX.md` when needed) before tackling already-seen troubleshooting, customer questions, or architectural decisions.
* **Scope choice:** distinguish between project memory (local `.memory/`) and cross-cutting rules/knowledge (`global`).
* **Structured session saving:** generate well-formatted `.md` summaries with a keyword-dense `summary`, coherent sections (`Problem`, `Cause`, `Solution`, `LINQPad script / SQL query`), and exact `tags`.
* **Image handling:** use Qwen4's vision to generate a descriptive `.md` when a diagram or screenshot is saved in `assets/`.
* **Impacted-reference review:** when `memory_update` or `memory_delete` report `impacted_references`, inspect the linked notes with `memory_get` and update them if necessary.
* **No secrets in notes:** never credentials, connection strings, tokens, or sensitive personal data in the memory `.md` files — `.memory/` lives in the customer repo and may be committed. Verification is delegated to the agent (no redaction in the tool).
* **Search before writing:** always use `memory_search`/`memory_get` to establish whether a note exists before choosing between `memory_create` and `memory_update`; on a `memory_create` refusal, evaluate the returned metadata instead of forcing the write.

---

## 8. Next Development Steps (Technical Backlog)

1. ~~**SQLite Schema Design**~~ — **Done:** see `doc/sqlite-schema-design-v1.md` (full DDL, search/reindex flows, concurrency pragmas).
2. ~~**C#/.NET Architecture Design**~~ — **Done:** see `doc/dotnet-architecture-design-v1.md` (stack, single-project layering, CLI/MCP operational contracts, flows, risks). The open decisions Q1–Q4 in the doc's §11 remain to be confirmed.
3. ~~**Multilingual (Italian/English + Code) ONNX Model Choice:**~~ — **Done (v10, 2026-12-14):** default = `multilingual-e5-small` (384 dim, `query:`/`passage:` prefixes); eval harness on a synthetic corpus (12 IT/EN notes + 20 queries): e5 MRR 1.000 vs MiniLM 0.938. Detail in changelog v10 and `.opencode/temp/evalharness/results.md`. Requirement confirmed and honored: **in-process** inference via ONNX Runtime, no Ollama/external inference engine. Re-run the harness with real notes when available.
4. **Curation and retention:** design explicit `memory_purge` on `archived`/`superseded` notes (e.g. `--older-than`) and any retention TTL — applied only to explicit operations, never automatically. To discuss.
5. ~~**Publish decision:**~~ — **Done (v18, 2026-12-14):** self-contained single-file win-x64 with `IncludeNativeLibrariesForSelfExtract=true`, **no trimming** — empirically verified: trimming breaks reflection-based `System.Text.Json` and `create` fails at runtime; the untrimmed artifact (~96 MB) passes the end-to-end smoke with the real model. `models/` stays external.
6. ~~**Pre-release naming check:**~~ — **Done (v18, 2026-12-14):** `KeepInMD`/`keepinmd` available on GitHub org/user, npm, PyPI, crates.io, and NuGet; domains `keepinmd.com`/`.dev`/`.io`/`.app` unregistered. Nearest neighbor: KeepMD (health app, different space). Detail in changelog v18.
7. ~~**Writing the definitive `SKILL.md`:** aligned with the exact signatures of the implemented MCP tools.~~ — **Done (v16, 2026-12-14):** `skill/keepinmd/SKILL.md` — exact wire signatures from `McpTools.cs`/`DocumentEnums.cs`, complete §7 workflows, secrets/PII policy.
8. **Logging evolution:** optional rolling log files and the MCP logging capability (`notifications/message`, `logging/setLevel`) — deferred by the 2026-12-14 decision (architecture §6.1).
9. ~~**License choice:**~~ — **Done (v22, 2026-12-14):** MIT — `LICENSE` at the repo root, README badge + License section. Rationale in changelog v22 (adoption-first; no server-side value to protect with copyleft; dependency-clean tree).


## 9. Outcomes of the 2026-12-14 Review (former open points)

The doubts raised in v2 have been resolved; the decisions are consolidated in §2, with the detail below.

1. **Hybrid weights fusion → closed.** **RRF (Reciprocal Rank Fusion)** instead of the weighted sum of cosine and BM25; per-channel weights in config (`k = 60`). See §2 and §5.
2. **Chunking → closed in principle.** Heading-aware (H2/H3), code blocks as atomic chunks, ~300–500 tokens, minimal overlap. The exact parameters (size/overlap) will be validated empirically together with the embedding model.
3. **Index invalidation → closed.** **SHA-256** over file content (never mtime). **Doc_key collision across scopes → closed:** each store has its own `memory.db`, so the same `doc_key` in different stores does not collide; cross-store results are labeled per store. See `doc/sqlite-schema-design-v1.md`.
4. **ONNX model → closed (v10, 2026-12-14).** Default: **`multilingual-e5-small`** (384 dim, `query:`/`passage:` prefixes); eval harness on a synthetic corpus (12 IT/EN notes + 20 queries): e5 MRR 1.000 vs MiniLM 0.938 (detail changelog v10, backlog §8.3). **In-process** inference via ONNX Runtime, no external dependencies (neither Ollama nor separate inference engines). MiniLM documented as fallback.
5. **Concurrency → closed.** WAL + `busy_timeout` + atomic `.md` writes (temp → replace) from day one (§2). Last-writer-wins acceptable in a single harness.
6. **CLI name → closed.** `keepinmd`; `kmd` rejected due to collision with `@bartolli/kmd` (npm, memory tool nearly identical to our spec) and `kmd` taken on PyPI. See §0.4.

**Still open (non-blocking):** chunking parameters to validate, purge/TTL project (§8.4), logging evolution (§8.8). Closed since: trimming decision (§8.5) and name availability check (§8.6) — see v18.

---

## 10. Alternatives Considered for the Embeddings Pipeline (consolidated decision 2026-12-14)

Recurring question: "what do we have over the known solutions to run tokenizers/embeddings in .NET?" The full survey is recorded here so the decision is not reopened. The code state does not change: the current port (`XlmRobertaTokenizer` + `UnigramModel` + `OnnxEmbeddingService`) remains the production implementation.

### 10.1 HF → ONNX tokenizer with ONNX Runtime Extensions

References: [yuniko-software/tokenizer-to-onnx-model](https://github.com/yuniko-software/tokenizer-to-onnx-model) and the demo on r/dotnet ("I finally got embedding models running natively in .NET", with bge-m3). **Approach:** convert the HF `tokenizer.json` into an ONNX graph via ORT Extensions' custom ops and run tokenization inside ONNX Runtime, together with the model.

Why not adopted:

- **Extra native dependency**: the custom-op library must be shipped per platform (win/linux/mac) and its ABI is coupled to the ORT version — one more failure mode for a local-first CLI distributed as a single binary. We depend only on `Microsoft.ML.OnnxRuntime`, already required for inference.
- **Black-box tokenizer**: tokenization becomes an opaque graph, not unit-testable in-process; the official samples require manual glue (sorting tokens by offset, hand-built attention mask).
- **Conversion step**: one-time Python notebook + a `tokenizer.onnx` artifact to version and distribute together with the model.
- **Scope**: their strength is generality (any HF tokenizer, C#/Java/Python); our scope is two known models (e5-small, MiniLM), for which the port covers the entire pipeline with verified fidelity.

Trigger to re-evaluate: the need for a tokenizer family outside the port (e.g. BPE/WordPiece for different embedding models) or a real cross-language requirement. In any case the fixture suite (v9) remains the gate: no alternative enters without 16/16 against the Python oracle.

### 10.2 BERTTokenizers (official ONNX Runtime C# tutorial)

The `bert-nlp-csharp-console-app` tutorial uses the `BERTTokenizers` NuGet package: wordpiece for the BERT family (vocabularies hardcoded per base model) and a demo QA model. Not applicable: XLM-R/e5 is **Unigram** — wordpiece cannot tokenize it correctly — and the tutorial has no embeddings post-processing (no pooling, L2, or e5 prefixes) nor oracle verification. Rejected for family incompatibility, not quality.

### 10.3 Microsoft.ML.Tokenizers 3.0+

Already verified empirically in **v9**: `SentencePieceTokenizer.CreateFromTokenizerJson` supports Unigram from `tokenizer.json`, but **fails 4/16 e5 fixtures and 2/16 MiniLM** against the Python `tokenizers` 0.22.2 oracle (structural losses: empty input without `<s>…</s>`, trailing `▁` lost with WhitespaceSplit, control chars → `unk` instead of charsmap removal, `removeExtraWhitespaces` approximation of e5's `Replace(" {2,}")`). Rejected; full detail in v9. The fixture suite is the entry gate for any future re-evaluation.

### 10.4 Consolidated rationale and declared trade-offs

The port's value is not "works in .NET" (all three alternatives offer that) but:

1. **Token fidelity = vector fidelity**: different id → different vector → silent retrieval degradation. Verified 16/16 on both models against the Python oracle, including the Unigram DP tie-break semantics (strict `>` comparison, increasing positions, duplicate-piece last-write-wins, `K_UNK_PENALTY`, `fuse_unk`/`is_optimized`).
2. **Complete pipeline**: added tokens with two-stage normalization, per-split normalizer, Metaspace + `MergedWithNext`, `</s>…<s>` template, truncation from `model_max_length`; loud failure on unsupported node types instead of silent degradation.
3. **Zero extra dependencies** beyond `Microsoft.ML.OnnxRuntime`.
4. **Integration already in place**: model SHA-256 fingerprint → automatic reindex on model change, e5 prefixes at the service level (`EmbeddingPurpose`), lazy ONNX session, immutable and thread-safe tokenizer.

Accepted trade-offs (also documented in the code's XML docs): no result cache (the original library's Rust has one), no offset tracking, scope limited to the Unigram/XLM-R pipeline of the two candidate models.

Note on the comparison with bge-m3 (the Reddit post's angle): their semantic+keyword hybrid we cover internally (e5 vector channel + FTS5 + RRF, changelog v11), so no ColBERT-style model is needed; at equal role our model is ~5× smaller (e5-small 448 MB FP32, measured on `models/`, vs bge-m3 ~2.3 GB), consistent with the local-first constraint and with the v10 eval harness choice (MRR 1.000 vs 0.938).






