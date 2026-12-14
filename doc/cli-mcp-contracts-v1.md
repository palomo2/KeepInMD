---
title: "KeepInMD — CLI & MCP Contracts"
project_name: "KeepInMD"
status: "contracts-v1 (for review)"
date: "2026-12-14"
parent_doc: "dotnet-architecture-design-v1.md"
---

# CLI + MCP Contracts v1

> Public surface of the tool: CLI subcommands, MCP tools with JSON input/output schemas, error codes, and exit codes. All prose, identifiers, messages, and schemas are in English (principle 6 of the brief).
> The architectural decisions behind this document live in `dotnet-architecture-design-v1.md` (Q1–Q4 confirmed on 2026-12-14).

---

## 1. Shared conventions

### 1.1 The `store` parameter

Values: `project | global | both | auto` (default `auto`).

| Context | Semantics of `auto` |
| :--- | :--- |
| Reads (`search`, `get`) | Queries **all available stores** (project + global); every result is labeled with `store`. |
| Writes (`create`, `update`, `link`, `delete`) | Uses the **project** store if initialized, otherwise the **global** one; if neither exists → `store_not_initialized` error. |
| `reindex` | One store per invocation: project if resolvable, otherwise global. |

`both` is valid for reads only. An explicit override is always possible with `--store` (CLI) / `store` (MCP).

### 1.2 Output

- **CLI:** human output (text/table) by default; `--json` emits the **same payload** as the corresponding MCP tool (single serialization path: DTO → `System.Text.Json`, camelCase).
- **MCP:** structured JSON content on success; on error `isError: true` with `{ "code", "message", "opId" }` (see §1.4).

### 1.3 Error codes and exit codes

| Code | CLI exit | Meaning |
| :--- | :--- | :--- |
| *(success)* | `0` | Operation completed. |
| `not_found` | `2` | `doc_key` does not exist (or no store found for the operation). |
| `conflict` | `3` | `create` on an existing key; the response includes the existing note's metadata. |
| `validation` | `4` | Invalid input: `doc_key` slug, unknown `kind`, empty content, no change in `update`, self-link. |
| `store_not_initialized` | `5` | Missing store; run `keepinmd init` / `memory_init`. |
| `internal` | `1` | Unexpected error (message carries no note content and no personal paths beyond the store root). |

### 1.4 Logging and stdio discipline

`stdout` is dedicated **solely** to the MCP protocol (and to CLI results / `--json`): every log line goes to **stderr** via `Microsoft.Extensions.Logging`.

| Item | Decision |
| :--- | :--- |
| Default level | CLI `warning` (results already go to stdout); MCP `info` (operational trace for the harness) |
| Override | `--verbose` → `debug`; env `KEEPINMD_LOG_LEVEL`; config `logging.level`. Priority: flag > env > config > default |
| Format | One line: `2026-12-14T18:20:00.123+01:00 [INFO ] op=3fa9c2d1 create docKey=... store=project duration=231ms` |
| Operation id | 8 hexadecimal characters per Operation, in the logs and in the `opId` field of error responses |
| Never in logs | Note content and query text, at any level (not even `debug`): queries are logged only as length + truncated SHA-256 |
| Always allowed | `doc_key`, paths relative to the store root, counts, durations, error codes |
| Not in v1 | Rolling log files and the MCP logging capability (`notifications/message`): backlog |

---

## 2. CLI Reference

Global options (all commands): `--verbose`, `--models-dir PATH`, `--version`.

### 2.1 `keepinmd init`

```text
keepinmd init [--global] [--root PATH]
```

Creates the store: folders, `config.json` with defaults, `.archive/`, `memory.db` (schema v1), `INDEX.md`. **Idempotent**: if already initialized it reports `already initialized` and exits `0`.

| Option | Effect |
| :--- | :--- |
| `--global` | Initializes the global store (`~/.keepinmd/`). |
| `--root PATH` | Explicit root (overrides project detection). |

### 2.2 `keepinmd create`

```text
keepinmd create --doc-key KEY --title TITLE --kind KIND
                [--summary TEXT] [--tags t1,t2]
                [--content-file PATH | -]        # '-' = stdin
                [--store S] [--json]
```

`KIND` ∈ `architecture | troubleshooting | guides | sessions`. Long content goes **only** through `--content-file` or stdin (never as an argument). Existing key → exit `3` + existing metadata (title, summary, status, updated_at): the caller decides whether to run a deliberate `update` or use a different `doc_key`.

```text
keepinmd create --doc-key acme-fix-export-timeout \
  --title "Acme: fix export timeout" --kind troubleshooting \
  --summary "Lock on the Movements table during export" \
  --content-file note.md
```

### 2.3 `keepinmd update`

```text
keepinmd update KEY [--title T] [--summary S] [--tags t1,t2]
                [--content-file PATH | -]
                [--mode superseded | overwrite] [--store S] [--json]
```

At least one field must change, otherwise exit `4`. `--mode` defaults from config (`superseded`). Missing key → exit `2`. The response includes `previousTitle` (an anti-mistake reminder for the agent) and `impactedReferences`.

### 2.4 `keepinmd search`

```text
keepinmd search QUERY [--kind K] [--tag T]... [--top-k N]
                      [--store S] [--status active|superseded|archived|all]
                      [--json]
```

Defaults: `status=active` only, `topK` from config (6). Output: rank, RRF score, per-channel scores, store, kind/status, title, `doc_key`, heading/snippet.

### 2.5 `keepinmd get`

```text
keepinmd get KEY [--store S] [--all-versions] [--json]
```

Returns the **active** version by default; `--all-versions` adds the version chain (status, file, date for every version of the same `doc_key`).

### 2.6 `keepinmd link`

```text
keepinmd link SOURCE_KEY TARGET_KEY --type related|supersedes [--store S] [--json]
```

Upserts the relation; syncs the YAML frontmatter and the `document_relations` table. Both keys must exist (any version); self-link → exit `4`.

### 2.7 `keepinmd delete`

```text
keepinmd delete KEY [--hard] [--store S] [--json]
```

Default: soft-delete (move to `.archive/`, `status=archived`) per the `deleteMode` config. `--hard` removes the file and the DB rows (cascade). Response carries `impactedReferences`.

### 2.8 `keepinmd reindex`

```text
keepinmd reindex [--full] [--store S] [--json]
```

SHA-256 diff against `documents.content_hash`; re-embedding only for changed/new files; removal of orphan rows; `INDEX.md` regeneration. `--full` forces a complete rebuild (cascade). Report: created/updated/unchanged/removed/warnings.

### 2.9 `keepinmd mcp`

```text
keepinmd mcp
```

Starts the MCP server on stdio. No options of its own (the global `--models-dir`/`--verbose` apply).

---

## 3. MCP tools

Each tool is a thin wrapper over `MemoryService`; the JSON output is identical to the corresponding CLI command's `--json`. Annotations: `readOnlyHint` on `memory_search`/`memory_get`; `destructiveHint` on `memory_delete`.

### 3.1 `memory_init`

> Initialize a memory store (global or project): creates the folder structure, default config, empty database and INDEX.md. Idempotent.

```json
{
  "type": "object",
  "properties": {
    "store": { "type": "string", "enum": ["project", "global"], "default": "project" }
  }
}
```

Output: `{ "storeRoot": "...", "configPath": "...", "alreadyInitialized": true|false }`

### 3.2 `memory_create`

> Create a NEW memory note. Refuses if docKey already exists (returns existing metadata so the caller decides between updating or choosing a new docKey).

```json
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
```

Output: `{ "docKey": "...", "title": "...", "filePath": "...", "store": "...", "createdAt": "..." }`
Errors: `conflict` (with `"existing": { "docKey", "title", "summary", "status", "updatedAt" }`), `validation`, `store_not_initialized`.

### 3.3 `memory_update`

> Update an existing note. Applies updateMode (default "superseded": the old version stays on disk marked superseded, a new file with the same docKey becomes active). Returns previousTitle and impactedReferences.

```json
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
```

Output: `{ "docKey", "previousTitle", "filePath", "status", "updatedAt", "impactedReferences": ["..."] }`
Errors: `not_found`, `validation` (no field to change).

### 3.4 `memory_search`

> Hybrid search (semantic + full-text, RRF fusion) over memory notes. Use BEFORE writing new notes, to check whether a topic already exists.

```json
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
```

Output:

```json
{
  "count": 2,
  "hits": [
    {
      "rank": 1, "docKey": "...", "title": "...", "kind": "...", "status": "active",
      "store": "project", "score": 0.032,
      "channelScores": { "summary": 0.01, "chunk": 0.015, "fts": 0.007 },
      "headingPath": "...", "snippet": "..."
    }
  ]
}
```

### 3.5 `memory_get`

> Get the full content of a note by docKey (active version by default).

```json
{
  "type": "object",
  "properties": {
    "docKey":      { "type": "string" },
    "store":       { "type": "string", "enum": ["project", "global"] },
    "allVersions": { "type": "boolean", "default": false }
  },
  "required": ["docKey"]
}
```

Output: `{ "docKey", "title", "kind", "status", "tags", "summary", "relations", "createdAt", "updatedAt", "filePath", "content", "versions": [ { "status", "filePath", "createdAt" } ] }` (`versions` only with `allVersions: true`).
Errors: `not_found`.

### 3.6 `memory_link`

> Add or update a relation between two existing notes.

```json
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
```

Output: `{ "ok": true, "sourceKey", "targetKey", "type", "relationsUpdated": 1 }`
Errors: `not_found`, `validation` (self-link).

### 3.7 `memory_delete`

> Soft-delete a note (move to .archive, status=archived, excluded from default search) or hard-delete with "hard": true. Returns impactedReferences: active notes that linked to it.

```json
{
  "type": "object",
  "properties": {
    "docKey": { "type": "string" },
    "hard":   { "type": "boolean", "default": false },
    "store":  { "type": "string", "enum": ["project", "global"] }
  },
  "required": ["docKey"]
}
```

Output: `{ "docKey", "mode": "soft|hard", "impactedReferences": ["..."] }`
Errors: `not_found`.

### 3.8 `memory_reindex`

> Re-scan the store folder and reconcile the disposable index with the .md files (SHA-256 diff). Use after manual edits/moves outside the tool, or after deleting memory.db.

```json
{
  "type": "object",
  "properties": {
    "full":  { "type": "boolean", "default": false },
    "store": { "type": "string", "enum": ["project", "global"] }
  }
}
```

Output: `{ "created": 0, "updated": 0, "unchanged": 12, "removed": 0, "modelRebuild": false, "warnings": [] }`

### 3.9 Future (not in v1)

`memory_purge` — explicit removal of `archived`/`superseded` notes beyond a threshold (e.g. `olderThanDays`); brief §8.4 backlog. No automatic deletion, ever.

---

## 4. Implementation notes

- **Single serialization path:** `MemoryService` returns DTOs; CLI (`--json`) and MCP serialize the same DTOs (`System.Text.Json`, camelCase, `JsonSerializerDefaults.Web`). No second format.
- **MCP registration:** names, descriptions, and input schemas from §3 via the official SDK; the descriptions are in English (the consumer is any LLM) and carry the usage guidance ("use before writing", "refuses if exists", etc.).
- **Versioning:** the tool schemas evolve with the app version (semver); no breaking changes in 1.x. `system_info.app_version` is tracked at every start.
- **Idempotency/restart:** every operation is transactional on the DB and atomic on files; a crash mid-operation leaves the store in a state that `reindex` reconciles (the files are the truth).
