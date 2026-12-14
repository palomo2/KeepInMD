---
title: "KeepInMD — SQLite Derived Index Schema Design"
project_name: "KeepInMD"
status: "design-v1 (for review)"
date: "2026-12-14"
parent_doc: "memory-tool-architecture-brief-v2.md"
---

# SQLite Schema v1 — Derived Index

> Design document. The source of truth remains the `.md` files: this database is **disposable** — deletable and fully rebuildable via `keepinmd reindex`. The DDL and comments are in English (principle 6 of the brief); so is the prose.

---

## 1. Design principles

1. **One database per store.** The global store (`~/.keepinmd/`) and each project store (`<project>/.memory/`) have their own `memory.db`. *Scope* is therefore implicit: there is no `scope` column in any table. A note's identity is `doc_key` **within a store**; the same `doc_key` in different stores does not collide (requirement 9.3 of the brief, closed this way).
2. **One row per file, not per topic.** `documents` represents a *version* of a note (one `.md` file). Successive versions share the same `doc_key`; at most one `active` row per `doc_key` (partial unique index). Consistent with "topic = identity, file = version" (brief §4).
3. **No `file_cache` table.** Incremental invalidation uses `documents.file_path` + `documents.content_hash` (SHA-256): one less table to keep in sync. Removed files are detected by scanning the directory and comparing against existing rows.
4. **Note body never fully duplicated.** The DB keeps the *chunks* (for FTS5 and snippets) and pointers to the files; `memory_get` reads the `.md` from disk — file-first consistency.
5. **Vectors as little-endian float32 BLOBs**, cosine similarity computed in-process in C#. No SQLite extension (no sqlite-vec): zero dependencies, per principle 3 of the brief.
6. **Concurrency from day one** (brief §2): `journal_mode=WAL`, `busy_timeout=5000`, `foreign_keys=ON`.

---

## 2. Conceptual map

| Concept (`.md` files) | Table |
| :--- | :--- |
| A note file (one version) | `documents` (+ rows in `document_embeddings`, `chunks`, `chunks_fts`, `documents_fts`) |
| `tags:` from the frontmatter | `document_tags` |
| Cross-topic `relations.related` / `relations.supersedes` | `document_relations` |
| Summary vector (title+summary+tags) | `document_embeddings` |
| Indexed section (chunk) | `chunks` (+ `chunk_embeddings`, `chunks_fts`) |
| File hash / churn protection | `documents.content_hash` (a column, not a table) |
| App/model metadata (ONNX hash, versions) | `system_info` |
| DDL version for migrations | `PRAGMA user_version` |

**Same-topic** `supersedes` relations (the version chain) are NOT in `document_relations`: they are derived from the `documents` rows sharing the same `doc_key`, ordered by `created_at`. The table only holds the explicit frontmatter arcs (including cross-topic `supersedes`, the merge case).

---

## 3. Full DDL

```sql
-- ============================================================
-- KeepInMD derived index — schema v1
-- The source of truth is the .md files; this database is
-- disposable and fully rebuildable via `keepinmd reindex`.
-- One database per store (global or project): scope is implicit.
-- ============================================================

PRAGMA journal_mode = WAL;
PRAGMA busy_timeout = 5000;
PRAGMA foreign_keys = ON;
PRAGMA user_version = 1;

-- Key/value metadata for app- and model-level information.
-- Expected keys: schema_version, app_version, embedding_model_path,
-- embedding_model_hash, embedding_dim, created_at, last_reindex_at.
CREATE TABLE system_info (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

-- One row per note FILE (i.e. per version), not per topic.
-- Versions of the same topic share doc_key; at most one row with
-- status='active' per doc_key (partial unique index below).
CREATE TABLE documents (
    doc_id        INTEGER PRIMARY KEY AUTOINCREMENT,
    doc_key       TEXT    NOT NULL,               -- stable topic identity, slug
    kind          TEXT    NOT NULL CHECK (kind IN ('architecture', 'troubleshooting', 'guides', 'sessions')),
    title         TEXT    NOT NULL,
    summary       TEXT    NOT NULL DEFAULT '',
    status        TEXT    NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'superseded', 'archived')),
    file_path     TEXT    NOT NULL,               -- path relative to the store root
    content_hash  TEXT    NOT NULL,               -- SHA-256 of the file bytes
    assets_json   TEXT    NOT NULL DEFAULT '[]',  -- JSON array of asset paths (frontmatter)
    created_at    TEXT    NOT NULL,               -- ISO-8601 (frontmatter)
    updated_at    TEXT    NOT NULL,               -- ISO-8601 (frontmatter)
    superseded_by TEXT,                           -- file_path of the successor version, if any
    UNIQUE (file_path)
);

-- At most one active version per topic.
CREATE UNIQUE INDEX ux_documents_active
    ON documents (doc_key) WHERE status = 'active';
CREATE INDEX idx_documents_status ON documents (status);
CREATE INDEX idx_documents_kind   ON documents (kind);

CREATE TABLE document_tags (
    doc_id INTEGER NOT NULL REFERENCES documents (doc_id) ON DELETE CASCADE,
    tag    TEXT    NOT NULL COLLATE NOCASE,
    PRIMARY KEY (doc_id, tag)
);
CREATE INDEX idx_document_tags_tag ON document_tags (tag);

-- Explicit relations from frontmatter (intra-store only).
-- Same-topic version chains are derivable from documents rows
-- sharing doc_key and are NOT stored here.
CREATE TABLE document_relations (
    source_key    TEXT NOT NULL,
    target_key    TEXT NOT NULL,
    relation_type TEXT NOT NULL CHECK (relation_type IN ('related', 'supersedes')),
    created_at    TEXT NOT NULL,
    PRIMARY KEY (source_key, target_key, relation_type)
);
CREATE INDEX idx_relations_target ON document_relations (target_key, relation_type);

-- Summary-level embedding over "title + summary + tags" text.
-- Vector format: float32 little-endian, dim * 4 bytes.
CREATE TABLE document_embeddings (
    doc_id INTEGER PRIMARY KEY REFERENCES documents (doc_id) ON DELETE CASCADE,
    dim    INTEGER NOT NULL,
    vector BLOB    NOT NULL
);

-- Section-level chunks produced by heading-aware chunking.
-- Code blocks (LINQPad scripts, SQL queries) are atomic chunks:
-- they may be truncated for embedding, never split.
CREATE TABLE chunks (
    chunk_id       INTEGER PRIMARY KEY AUTOINCREMENT,
    doc_id         INTEGER NOT NULL REFERENCES documents (doc_id) ON DELETE CASCADE,
    ordinal        INTEGER NOT NULL,             -- position within the document
    heading_path   TEXT    NOT NULL DEFAULT '',  -- e.g. "Solution > SQL Query"
    content        TEXT    NOT NULL,             -- raw markdown of the chunk
    content_hash   TEXT    NOT NULL,             -- SHA-256 of chunk content
    token_estimate INTEGER NOT NULL DEFAULT 0,
    UNIQUE (doc_id, ordinal)
);

CREATE TABLE chunk_embeddings (
    chunk_id INTEGER PRIMARY KEY REFERENCES chunks (chunk_id) ON DELETE CASCADE,
    dim      INTEGER NOT NULL,
    vector   BLOB    NOT NULL                    -- float32 little-endian
);

-- Full-text search. unicode61 with diacritic folding and NO stemming:
-- the corpus is mixed Italian/English/code, where stemmers do more harm
-- than good; morphology is handled by the embedding channels.
CREATE VIRTUAL TABLE documents_fts USING fts5 (
    title,
    summary,
    content       = 'documents',
    content_rowid = 'doc_id',
    tokenize      = 'unicode61 remove_diacritics 2'
);

CREATE VIRTUAL TABLE chunks_fts USING fts5 (
    heading_path,
    content,
    content       = 'chunks',
    content_rowid = 'chunk_id',
    tokenize      = 'unicode61 remove_diacritics 2'
);

-- FTS5 sync triggers (external-content pattern).
CREATE TRIGGER documents_fts_ai AFTER INSERT ON documents BEGIN
    INSERT INTO documents_fts (rowid, title, summary)
    VALUES (new.doc_id, new.title, new.summary);
END;

CREATE TRIGGER documents_fts_ad AFTER DELETE ON documents BEGIN
    INSERT INTO documents_fts (documents_fts, rowid, title, summary)
    VALUES ('delete', old.doc_id, old.title, old.summary);
END;

-- Only title/summary feed this FTS table; status/metadata changes
-- do not require a re-sync.
CREATE TRIGGER documents_fts_au AFTER UPDATE OF title, summary ON documents BEGIN
    INSERT INTO documents_fts (documents_fts, rowid, title, summary)
    VALUES ('delete', old.doc_id, old.title, old.summary);
    INSERT INTO documents_fts (rowid, title, summary)
    VALUES (new.doc_id, new.title, new.summary);
END;

CREATE TRIGGER chunks_fts_ai AFTER INSERT ON chunks BEGIN
    INSERT INTO chunks_fts (rowid, heading_path, content)
    VALUES (new.chunk_id, new.heading_path, new.content);
END;

CREATE TRIGGER chunks_fts_ad AFTER DELETE ON chunks BEGIN
    INSERT INTO chunks_fts (chunks_fts, rowid, heading_path, content)
    VALUES ('delete', old.chunk_id, old.heading_path, old.content);
END;

CREATE TRIGGER chunks_fts_au AFTER UPDATE OF heading_path, content ON chunks BEGIN
    INSERT INTO chunks_fts (chunks_fts, rowid, heading_path, content)
    VALUES ('delete', old.chunk_id, old.heading_path, old.content);
    INSERT INTO chunks_fts (rowid, heading_path, content)
    VALUES (new.chunk_id, new.heading_path, new.content);
END;
```

Implementation notes:
- Deleting a `documents` row cascades to chunks/embeddings/tags; the FTS triggers (`*_ad`) clean the text indexes. The reindex full rebuild is therefore just `DELETE FROM documents` + re-insertion.
- `documents_fts_au` / `chunks_fts_au` are scoped to `UPDATE OF <FTS columns>`: `status` or `content_hash` changes do not regenerate the FTS index.
- `PRAGMA user_version = 1` is the source of truth for C# migrations (incremental steps v1→v2…); `system_info.schema_version` reflects it in readable form.

---

## 4. Hybrid search flow (RRF)

```text
memory_search(query, filters):
  1. q_vec   = embed("query: " + query)          # prefix convention for e5 models
  2. SUMMARY channel: cosine(q_vec, document_embeddings) over active rows → rank documents
  3. CHUNK channel:   cosine(q_vec, chunk_embeddings) over active chunks  → rank chunks,
                      aggregated to document via its chunks' best rank
  4. FTS channel:     documents_fts MATCH query + chunks_fts MATCH query (bm25())
                      → rank aggregated to document
  5. Filters (kind, tags, status) applied to the candidate sets BEFORE ranking;
     default status: 'active' only
  6. RRF: score(d) = Σ w_c / (k + rank_c(d)),  k = 60, weights from config.json
  7. Output topK: doc_key, title, kind, status, store, heading_path/snippet,
     per-channel score (transparency for the agent)
```

- Cosine similarity is computed in C# over `float[]` (BLOBs are read into memory: 384 dim × 4 bytes = 1.5 KB/vector).
- **Estimates and thresholds:** 10k chunks ≈ 15 MB of vectors → brute-force scan is more than sufficient. Below ~50–100k chunks (75–150 MB RAM) nothing special is needed; beyond that, evaluate sqlite-vec/HNSW (out of scope for v1).
- **Cross-store search** (`--scope both`): open both DBs, run the channels per store, merge results with RRF over the united candidate list; every result is labeled with its store of origin.

---

## 5. Incremental reindex flow

```text
keepinmd reindex [--full]:
  1. Compare system_info.embedding_model_hash against the current model:
     mismatch (or --full) → DELETE FROM documents (cascade) and full rebuild
  2. Recursive scan of .md files under the store root
     (assets/ excluded; .archive/ included → rows with status='archived')
  3. For each file: SHA-256 of the bytes → compare against documents.content_hash on file_path
       unchanged            → skip (count "unchanged")
       changed/new          → parse frontmatter + body, upsert documents row,
                              recreate chunks (delete+insert), recompute embedding
       invalid frontmatter  → warning in the report, file skipped
  4. DB rows whose file no longer exists on disk → DELETE (cascade to everything)
  5. INDEX.md regeneration (deterministic order: kind → title → doc_key)
  6. Update system_info.last_reindex_at
  7. Report: created / updated / unchanged / removed / warnings
```

`.md` writes are always atomic (temporary file in the same directory → `File.Replace`/move), so a crash never leaves a half-written file: this is the corruption protection that complements SQLite's WAL.

---

## 6. Deliberate choices (and why)

| Choice | Rejected alternative | Rationale |
| :--- | :--- | :--- |
| One DB per store | Single central DB | Portable with the customer repo; deleting a project = deleting its index; no orphan rows from removed stores |
| `documents` per version | One row per topic with versions as JSON inside | Faithful to the files (one status/hash per file); the version chain is derivable; no frontmatter duplication in the DB |
| Partial unique index on `active` | Application-level constraint in C# | The "single active version per doc_key" invariant is guaranteed by the DB, not by code discipline |
| SHA-256 content hash | mtime | git checkout, copies and sync change timestamps without changing content |
| Separate `file_cache` table | — | Not needed: `documents.file_path`+`content_hash` cover invalidation; one less table to keep in sync |
| float32 BLOB + cosine in C# | sqlite-vec / ANN extensions | Zero native dependencies; the scale thresholds (≈100k chunks) do not justify the complexity in v1 |
| `unicode61 remove_diacritics 2` without stemming | `porter` | Mixed IT/EN/code corpus: English stemming hurts Italian and splits identifiers; morphology is covered by the vector channels |
| Embeddings in separate tables | BLOB column in `documents`/`chunks` | Text queries (title, status, FTS) do not transport kilobytes of vectors; mass re-embedding does not touch the text rows |

---

## 7. Open (to validate during implementation)

1. **Actual chunk size** (target 300–500 tokens, overlap ~50): to be tuned empirically with the chosen ONNX model (brief §8.3).
2. **e5 prefixes** (`query:` / `passage:`): if `multilingual-e5-small` is chosen, the convention must be handled in `OnnxEmbeddingService` symmetrically for queries and documents.
3. **`INDEX.md`**: exact per-note line format (proposal: `- kind | doc_key | title | tags | status` in deterministic order) — to be settled when the writer is implemented.
4. **Migrations**: C# convention for `PRAGMA user_version` (a `SchemaMigrator` class with idempotent steps) — detail to be placed in the .NET architecture (brief §8.2).
