---
title: "KeepInMD — .NET Architecture Design"
project_name: "KeepInMD"
status: "design-v1 (for review)"
date: "2026-12-14"
parent_doc: "memory-tool-architecture-brief-v2.md"
---

# C#/.NET Architecture v1

> Design document. Code/comments/identifiers in English (principle 6 of the brief); prose is in English too.
> Companion of `sqlite-schema-design-v1.md`. Operational contracts are compactly stated here; the full JSON schemas of the MCP tools and the exhaustive CLI reference live in a dedicated document (§11).

---

## 1. Stack and dependencies

| Component | Choice | Notes |
| :--- | :--- | :--- |
| Target framework | **.NET 10 (LTS)** | `net10.0`; current LTS until November 2028 (confirmed 2026-12-14: LTS, not the 11 STS). |
| SQLite | `Microsoft.Data.Sqlite` 11.0.1 | Includes the native `e_sqlite3` via SQLitePCLRaw. **FTS5 verified on day 1 (2026-12-14): the `Fts5AvailabilityTests` smoke test passed** → risk §10.1 closed. |
| Embedding | `Microsoft.ML.OnnxRuntime` 1.32.0 | In-process CPU inference; no external service (requirement brief §9.4). |
| Tokenizer | **to be chosen together with the ONNX model** | Isolated interface (`ITokenizer`); options: `Microsoft.ML.Tokenizers`, hand-rolled BPE tokenizer over the chosen model's vocabulary. Tied to backlog §8.3 of the brief. |
| Frontmatter YAML | `YamlDotNet` 18.1.1 (decision Q3) | Parsing/writing of the `---` block. Alternative: minimal hand-rolled parser (format is controlled by us, but titles with `:` and quotes are a real trap). |
| MCP | `ModelContextProtocol` 2.4.1 (official C# SDK, stdio transport) | Registration of the `memory_*` tools. |
| CLI | `System.CommandLine` 3.0.1 (decision Q2) | First-party Microsoft; **stable since 3.0.0** (no longer beta): pinned version, isolated in the `Cli/` namespace. |
| Logging | `Microsoft.Extensions.Logging` 11.0.1 (+ `.Console`) | Structured logs on **stderr** (never stdout); default level per surface (CLI `warning`, MCP `info`); the MCP SDK consumes `ILoggerFactory` directly. |
| JSON | `System.Text.Json` | Built-in; MCP payloads and `--json` output. |
| Test | `xunit.v3` 4.0.4 (Microsoft.Testing Platform) | Unit + integration on temporary directories. The test project is an MTP **exe**: opt-in via `global.json` (`test.runner`); no `Microsoft.NET.Test.Sdk`/`xunit.runner.visualstudio` (the VSTest bridge is removed on .NET 10+ SDKs); future coverage will require `Microsoft.Testing.Extensions.CodeCoverage`. |

Dependency principle: managed packages only; the only native libraries (`e_sqlite3`, ONNX Runtime) are the unavoidable ones and are already included in the self-contained publish. Table versions = latest stable at scaffold time (2026-12-14); the source of truth remains the `.csproj`.

---

## 2. Solution layout

```text
KeepInMD/
├── KeepInMD.slnx
├── src/KeepInMD/
│   ├── Program.cs              # entry point: CLI commands or `keepinmd mcp`
│   ├── Domain/                 # records, enums, validation — zero dependencies
│   ├── Storage/                # MarkdownStore, FrontmatterParser, Chunker,
│   │                           #   AtomicFileWriter, IndexFileWriter
│   ├── Embeddings/             # IEmbeddingService, OnnxEmbeddingService,
│   │                           #   ITokenizer (implementation per model)
│   ├── Index/                  # SqliteIndexRepository, SchemaMigrator,
│   │                           #   ConnectionFactory (pragmas), row mapping
│   ├── Search/                 # HybridSearchEngine, channels, RrfFusion, Cosine
│   ├── Application/            # MemoryService, StoreResolver, ConfigLoader,
│   │                           #   ImpactedReferenceFinder
│   ├── Cli/                    # commands, output formatting, exit codes
│   └── Mcp/                    # MCP tool registration ↔ MemoryService
├── tests/KeepInMD.Tests/
├── models/                     # external ONNX artifacts (gitignored)
└── doc/
```

**A single executable project** (decision Q1), with layering enforced by namespaces and the dependency rule rather than separate projects: simpler self-contained publish, no friction between assemblies, and the tool is compact by definition. The layers are still individually testable (interfaces + temporary directories in tests).

**Dependency rule** (never upward):

```text
        Cli ── Mcp            (thin adapters)
          \    /
       Application             (MemoryService + resolver/config)
           │
    ┌──────┼──────────┬─────────────┐
 Storage  Index     Search      Embeddings   (services)
    └──────┴──────────┴─────────────┘
                  │
                Domain              (records/enums/validation)
```

---

## 3. Components and responsibilities

### 3.1 Domain
- `MemoryDocument` — `DocKey`, `Title`, `Kind`, `Status`, `Tags`, `Summary`, `Relations`, `Assets`, `CreatedAt`, `UpdatedAt`, `ContentHash`, `FilePath`, `Content`.
- `DocumentChunk` — `Ordinal`, `HeadingPath`, `Content`, `TokenEstimate`, `Vector`.
- Enums: `DocumentKind` (architecture|troubleshooting|guides|sessions), `DocumentStatus` (active|superseded|archived), `RelationType` (related|supersedes), `UpdateMode` (superseded|overwrite), `DeleteMode` (soft|hard).
- Request/response records per operation (`CreateNoteRequest`, `SearchHit`, `ReindexReport`, …).
- `DocKeyValidator` — slug `^[a-z0-9]+(-[a-z0-9]+)*$`; `PathGuard` — verifies that paths resolve inside the store (no traversal).

### 3.2 Storage
- `IMarkdownStore` — `ReadAsync`, `WriteAtomicAsync`, `MoveToArchiveAsync`, `ScanAsync` (note-file enumeration), `ResolveFilePath` (`<YYYY-MM>_<doc_key>.md`).
- `FrontmatterParser` — parsing of the YAML `---`/`---` block + body; a writer that preserves the template's field order.
- `AtomicFileWriter` — temporary file in the same directory → `File.Replace` (never in-place writes).
- `Chunker` — heading-aware chunking (H2/H3), atomic code fences, target ~300–500 tokens, overlap ~50 (parameters to be tuned, brief §8.3). Provisional heuristic token estimate (words × ~1.3) until the tokenizer is fixed.
- `IndexFileWriter` — deterministic regeneration of `INDEX.md` (order kind → title → doc_key, no volatile timestamps; only on mutations).

### 3.3 Embeddings
- `IEmbeddingService` — `EmbedAsync(text, EmbeddingPurpose)` with `Purpose` = Query|Passage (handles the `query:`/`passage:` prefixes if the model is e5); `ModelFingerprint` (SHA-256 of the model file) for `system_info` and invalidation.
- `OnnxEmbeddingService` — ONNX sessions loaded once per process; pooling/normalization per the chosen model.
- `ITokenizer` — tokenizer abstraction (implementation to be chosen with the model).

### 3.4 Index
- `IIndexRepository` — document upsert/delete, lookup by key, FTS5 queries, batch vector loading, transactions.
- `SchemaMigrator` — applies DDL steps based on `PRAGMA user_version` (v1 = the DDL of `sqlite-schema-design-v1.md`); idempotent.
- `ConnectionFactory` — opens the connection with `journal_mode=WAL`, `busy_timeout=5000`, `foreign_keys=ON` on every open.
- Row ↔ domain mapping (`DocumentMapper`), with no business logic.

### 3.5 Search
- `HybridSearchEngine.SearchAsync(query, filters, topK)` — runs the three channels (summary vector, chunk vector, FTS5) as per `sqlite-schema-design-v1.md` §4, then fuses with RRF.
- `RrfFusion` — `score(d) = Σ w_c / (k + rank_c(d))`, `k=60`, weights from config.
- `Cosine` — similarity over `float[]` (float32 LE BLOBs are read into memory).
- `MultiStoreSearchEngine` — for `store=both`: opens both repositories, runs the channels per store, fuses over the united candidate list; every hit is labeled with its store.

### 3.6 Application
- `MemoryService` — one method per operation (§4); orchestration: validation → embedding → atomic file write → DB transaction → `INDEX.md` → response.
- `StoreResolver` — resolves the relevant stores (global/project/both) and the project root (walk-up from cwd until finding `.memory/` or a git root).
- `ConfigLoader` — global config + project config, deep-merge with project precedence (§7).
- `ImpactedReferenceFinder` — active notes with a relation to the touched doc_key (`document_relations` table).

### 3.7 Cli
Subcommands (`keepinmd <verb>`), human tabular output by default, `--json` for machine-readable output. Exit codes: `0` ok, `2` not found, `3` conflict (create on existing key), `4` validation, `5` store not initialized, `1` generic.

### 3.8 Mcp
`memory_*` tools as thin wrappers over `MemoryService`; structured JSON output (the consumer is an LLM); annotations for read-only tools (`memory_search`, `memory_get`) and destructive ones (`memory_delete`). **Stdio constraint:** stdout is dedicated to the MCP protocol — logs and diagnostics only on stderr.

---

## 4. Operational contracts (CLI ↔ MCP)

Parameters use the name `store` (values `project|global|both|auto`) instead of the brief's `scope`: scope is implicit in every DB, the parameter chooses *which* store to query/touch. `auto`: on **reads** (`search`, `get`) it queries all available stores, results labeled per store; on **writes** it uses the project store if initialized, otherwise the global one, otherwise a `store_not_initialized` error.

| Op | CLI | MCP tool | Main input | Main output | Typical errors |
| :--- | :--- | :--- | :--- | :--- | :--- |
| init | `keepinmd init [--global]` | `memory_init` | store | storeRoot, alreadyInitialized | — |
| create | `keepinmd create --doc-key K --title T --kind K --tags a,b --summary S (--content-file F \| stdin)` | `memory_create` | store, docKey, title, kind, tags[], summary, relations, contentMd | docKey, title, filePath, createdAt | **conflict** (existing key → existing metadata), validation |
| update | `keepinmd update K [--title …] [--summary …] [--content-file F]` | `memory_update` | docKey + fields to change | **previousTitle**, filePath, impactedReferences[] | not found, validation |
| search | `keepinmd search "q" [--kind] [--tag] [--top-k N] [--store S] [--include-status]` | `memory_search` | query, kind/tags/status filters | hits[] {docKey, title, kind, status, store, score, perChannelScores, headingPath/snippet} | — |
| get | `keepinmd get K [--store S]` | `memory_get` | docKey | full document + relations + version chain | not found |
| link | `keepinmd link SRC TGT --type related\|supersedes [--store S]` | `memory_link` | sourceKey, targetKey, type | ok + updated relations | not found ×2, validation |
| delete | `keepinmd delete K [--hard] [--store S]` | `memory_delete` | docKey, hard | impactedReferences[] | not found |
| reindex | `keepinmd reindex [--full] [--store S]` | `memory_reindex` | full | report {created, updated, unchanged, removed, warnings[]} | — |

Notes:
- Long content always via `--content-file` or stdin (never as a CLI argument): no command-line length limits.
- `memory_get` by doc_key returns the **active** version (brief §4); with `--all-versions` the full chain.
- On a `create` conflict, the MCP/CLI response includes `title`, `summary`, `status`, `updated_at` of the existing note: the caller decides between a deliberate update and a new doc_key (brief §2, "Note identity" row).

---

## 5. Main flows

### 5.1 `create`
1. `StoreResolver` → store root + merged config.
2. Validation: `DocKeyValidator`, known kind, non-empty content, `PathGuard`.
3. Existence check: `IIndexRepository` for the active key **+** scan of the file on disk (file present but DB stale → treat as existing and suggest `reindex`).
4. `Chunker.Chunk` → chunks; `IEmbeddingService` → summary vector + chunk vectors.
5. `IMarkdownStore.WriteAtomicAsync` → `<YYYY-MM>_<doc_key>.md` (temp → replace).
6. DB transaction: insert `documents` (+ tags, relations, embeddings, chunks; FTS synced by triggers).
7. `IndexFileWriter.Regenerate` (deterministic).
8. Response. **Order file → DB → INDEX.md:** in case of a crash between steps, the files remain the truth and `reindex` reconciles (never the other way around: ghost rows in the DB are worse than unindexed files).

### 5.2 `update` (updateMode = superseded, default)
1. Load the active version (`GetAsync`); if missing → not found.
2. Write the new file with the **same doc_key** and the current `<YYYY-MM>` prefix (atomic).
3. DB transaction: insert the new `active` row; update the old one (`status=superseded`, `superseded_by=<new file_path>`); inherit the v1's `related` relations; recreate chunks + embeddings for the new version. The old version **keeps** its chunks and embeddings (excluded from searches only via the status filter).
4. `INDEX.md` regenerated. Response: `previousTitle` (anti-mistake for the agent) + `impactedReferences`.

### 5.3 `search`
As per `sqlite-schema-design-v1.md` §4: three channels → filters → RRF → topK, with per-channel scores in the response (transparency for the agent). Cross-store via `MultiStoreSearchEngine`.

### 5.4 `reindex`
As per `sqlite-schema-design-v1.md` §5: model hash comparison (`system_info`) → recursive scan → SHA-256 diff against `documents.content_hash` → re-embedding only of changed/new → orphan row removal → `INDEX.md` → report. `--full` forces the rebuild (cascade).

### 5.5 `delete`
- **Soft (default):** moves the file into `.memory/.archive/` (atomic move), DB `status=archived` + `file_path` updated, `INDEX.md`, response with `impactedReferences`.
- **Hard:** removes the file and the DB row (cascade to chunks/embeddings/tags; FTS triggers clean the indexes).

---

## 6. Concurrency, errors, logging

- **DB:** one transaction per operation; WAL + `busy_timeout=5000` on every connection (schema doc §1.6). Last-writer-wins is acceptable in a single harness (brief §2).
- **Files:** every write is temp → `File.Replace` in the same directory: a crash never leaves a half-written file.
- **Errors:** typed exceptions (`DocKeyAlreadyExistsException`, `DocumentNotFoundException`, `ValidationException`, `StoreNotInitializedException`) mapped to CLI exit codes and MCP errors (`isError` + message). Messages carry no personal paths beyond the store root and never note content.
- **Logging:** structured logs on **stderr** via `Microsoft.Extensions.Logging` (never stdout in the MCP server). Full design in §6.1.

### 6.1 Logging (decision 2026-12-14)

- **Stack:** `Microsoft.Extensions.Logging` with a console provider bound to **stderr**; stdout is never used for logs (the MCP protocol and the CLI's `--json` require a clean stdout). The MCP SDK consumes `ILoggerFactory` directly.
- **Default levels per surface:** CLI `warning` (operation results already go to stdout), MCP `info` (operational trace captured by the harness).
- **Override** (descending priority): `--verbose` (→ `debug`) → env `KEEPINMD_LOG_LEVEL` → config `logging.level` → surface default.
- **Format:** one line, ISO-8601 with offset, level, operation id, message with `key=value` pairs:
  `2026-12-14T18:20:00.123+01:00 [INFO ] op=3fa9c2d1 create docKey=acme-fix-export-timeout store=project duration=231ms`
- **Operation id:** short id (8 hexadecimal characters) per operation, present in every log line of that operation and in the `opId` field of error responses: an error is always referenceable.
- **Content policy (strict):** never note content and never query text in logs, at **any** level — not even `debug` — because they may contain credentials (consistent with the brief §2 secrets policy). Queries are logged only as length + truncated SHA-256. Allowed: `doc_key`, paths relative to the store root, counts, durations, error codes.
- **Deferred (backlog §8.8):** optional rolling log files (`~/.keepinmd/logs/`) and the MCP logging capability (`notifications/message`, `logging/setLevel`); in v1 stderr is enough, because harnesses already capture it.

---

## 7. Configuration and store resolution

- **Global config:** `~/.keepinmd/config.json` (decision Q4 confirmed on 2026-12-14; the brief used `~/.ai-memory`, a generic name at risk of collision with other tools).
- **Project config:** `<project-root>/.memory/config.json`.
- **Merge:** deep-merge per section, the project wins on present keys (brief §5). Missing keys → brief defaults (`updateMode: superseded`, `deleteMode: soft`, dim 384, maxTokens 512, topK 6, RRF k=60 and weights).
- **Model path:** `embedding.modelPath` relative paths are resolved against the executable's directory; override via env `KEEPINMD_MODELS` or flag `--models-dir`. At startup, if the model is missing: clear error with instructions (no automatic download in v1).
- **Project detection:** walk-up from cwd until `.memory/` (or git root as fallback root, store to be created with `init`). MCP: same logic from the server's cwd. Explicit override: `--store` / `--root`.

---

## 8. Packaging and distribution

- `dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true` — **without trimming** by default (brief §2): trimming is risky with SQLitePCLRaw/ONNX (reflection-based loading); to be revisited at publish time (§8.5 backlog).
- Distribution: `keepinmd.exe` + `models/` folder next to it (gitignored in the repo, external in the package).
- Assembly version recorded in `system_info.app_version`; model hash in `system_info.embedding_model_hash` (reindex invalidation).

---

## 9. Test strategy

- **Infrastructure (scaffold state 2026-12-14):** xUnit v3/v4 on Microsoft.Testing Platform; `dotnet test` requires the opt-in in `global.json` (`test.runner: "Microsoft.Testing.Platform"`); the test project is an **exe** (no `Microsoft.NET.Test.Sdk`/`xunit.runner.visualstudio`). MTP-style filters (`--filter-class`, `--filter-method`), not VSTest's `--filter`. `Fts5AvailabilityTests` present from the start (smoke on the SQLitePCLRaw bundle).
- **Unit:** `Chunker` on golden files (including atomic code fences and heading paths), frontmatter roundtrip (titles with `:`, quotes, unicode), `DocKeyValidator`, RRF math, config merge.
- **Integration** (temporary directories, real stores): full lifecycle create → search → update/supersede → delete → reindex; conflict on create; manually edited files detected by reindex; `memory.db` deleted and rebuilt.
- **Retrieval eval:** harness with ~20 real queries from troubleshooting notes (backlog §8.3) → precision@6 per model; also the test bench for the ONNX choice. **First run (2026-12-14, synthetic corpus):** `.opencode/temp/evalharness/` — e5-small MRR 1.000 vs MiniLM 0.938 on 20 queries; re-run with real notes (brief v10).
- **MCP smoke:** `initialize` handshake via the SDK test host + end-to-end `memory_search` call.

---

## 10. Risks and mitigations

1. ~~**FTS5 in `Microsoft.Data.Sqlite`'s SQLitePCLRaw bundle**~~ — **CLOSED (2026-12-14):** verified with `CREATE VIRTUAL TABLE … USING fts5` in the `Fts5AvailabilityTests` test, passing with the `Microsoft.Data.Sqlite` 11.0.1 bundle. No custom bundle needed.
2. ~~**Tokenizers of the candidate models**~~ — **CLOSED (2026-12-14):** both candidates share the same XLM-R Unigram vocabulary (250,002 tokens); faithful C# port implemented (`XlmRobertaTokenizer` + `UnigramModel` + `PrecompiledCharsmap`, from the `tokenizers` 0.22.2 Rust source) and validated 16/16 fixtures per model against the Python oracle. Model choice concluded: `multilingual-e5-small` default (brief v10).
3. **`System.CommandLine`:** no longer beta since 3.0.0 (stable) — risk reduced; version pinning and isolation in `Cli/` remain (fallback: manual argument parsing, ~8 simple commands).
4. **Self-contained publish size** (~150–250 MB with ONNX Runtime): acceptable for local use; trimming only if it becomes a problem, with mandatory smoke tests afterwards.
5. **MCP + CLI concurrency on the same store:** covered by WAL + busy_timeout + atomic writes (nothing extra in v1).

---

## 11. Decisions (confirmed 2026-12-14)

| # | Decision | Outcome |
| :--- | :--- | :--- |
| Q1 | Solution layout | **Single project**: `src/KeepInMD` + `tests/KeepInMD.Tests` |
| Q2 | CLI framework | **System.CommandLine** (first-party, pinned version; isolation in `Cli/`) |
| Q3 | Frontmatter parser | **YamlDotNet** |
| Q4 | Default global store root | **`~/.keepinmd/`** (avoids collisions with other tools; brief §5 updated) |

Status: contracts in `doc/cli-mcp-contracts-v1.md` (done); scaffold created and verified — clean build 0 warnings, FTS5 ok, MTP tests green (done). Next step: incremental implementation Domain → Storage → Index/Search → Application → Cli/Mcp.
