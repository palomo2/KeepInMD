<div align="center">

# 🧠 KeepInMD

**Agent memory that lives in Markdown.**

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE) ![.NET 10](https://img.shields.io/badge/.net-10-red) ![MCP Server](https://img.shields.io/badge/mcp-server-green)

Local-first · fully offline · full .NET stack — no cloud, no API keys, no Python sidecars, no telemetry.

`keepinmd` gives coding agents a persistent memory: **hybrid semantic + full-text search** over plain Markdown notes, with embeddings computed **in-process via ONNX Runtime** — delivered as a CLI and an MCP stdio server.

</div>

> **Your memory is the files, not the index.** The SQLite index is disposable: delete `memory.db` at any time and `keepinmd reindex` rebuilds it from the Markdown. If this tool disappeared tomorrow, your memory would survive — open it in any editor.

---

## Why another agent-memory tool?

The agent-memory space is crowded — and most projects are **DB-first**: the truth lives in opaque database rows, embeddings go through cloud APIs, and notes are append-only records only the tool can read. KeepInMD takes the opposite stance on every axis:

| | Typical agent-memory projects | **KeepInMD** |
| :-- | :-- | :-- |
| **Source of truth** | Opaque DB rows / machine JSON | **Markdown + YAML frontmatter** — open, grep, diff, review in PRs |
| **Index** | The DB *is* the store | **Disposable** — delete it, rebuild with `memory_reindex` |
| **Embeddings** | Cloud APIs (keys) or Python sidecars | **ONNX Runtime in-process** — one .NET binary, zero network calls |
| **Search** | Keyword-only or pure vector | **Hybrid** — semantic + FTS5 full-text, fused with weighted RRF |
| **Lifecycle** | Append or overwrite | **Versioned** — supersede chains on disk, one active version per `doc_key` |
| **Relations** | Rare or nonexistent | Typed arcs + `impactedReferences` feedback on update/delete |
| **Scope** | Single store under `$HOME` | Project `.memory/` + global `~/.keepinmd/`, config deep-merge |
| **Language** | English-first | **Multilingual by default** — Italian, English, code |
| **Distribution** | Node.js runtime via npm/npx | Self-contained .NET executable |

Markdown-as-truth is an emerging pattern in this space; what sets KeepInMD apart is the execution: **100% offline inference in a single .NET binary**, versioned notes with impact feedback, dual scope with config inheritance, and a policy-driven agent skill.

## 📄 Human-readable by design

A note is an ordinary Markdown file with a small YAML frontmatter — the same shape an engineer would write by hand:

```markdown
---
doc_key: jwt-grace-fix
title: "Fix JWT expiry false negatives"
kind: troubleshooting
status: active
tags: [auth, jwt]
supersedes: jwt-expiry-investigation
---

# Fix JWT expiry false negatives

## Problem
JWTs were rejected even though the NotBefore grace period was active.

## Cause
A 90-second clock skew between client and server: NotBefore was computed in UTC...

## Solution
Raised the grace period to 120 s; documented the NTP check in the verification script.
```

What that buys you:

- **Readable everywhere** — any editor, `ripgrep`, `git diff`, `git log -p`. No dump tooling, no viewer app.
- **Team memory inside the repo** — commit `.memory/` next to the code: curated, versioned, pull-request-reviewable knowledge that travels with the project. Versioning is a **per-project decision**: notes may carry sensitive content, so audit before committing — especially in public repos (this repo keeps `.memory/` unversioned).
- **History you can walk** — updates *supersede*: the old version stays on disk, marked and linked in a `supersedes` chain.
- **Nothing disappears silently** — deletes default to soft-delete into `.archive/`; hard deletes are opt-in.
- **A catalog you can skim** — every store carries a deterministic `INDEX.md`, regenerated on every write.
- **Images get a voice** — the agent skill pairs diagrams/screenshots stored in `assets/` with descriptive notes, so visual context stays searchable as text.

## ⚙️ Full .NET stack, zero external services

- **One solution, one production project** (`net10.0`): Domain → Storage → Index → Embeddings → Search → Application → CLI/MCP. **Six NuGet dependencies, total.**
- **The tokenizer is ours**: the XLM-RoBERTa **Unigram** stack is a hand-rolled C# port, validated **16/16 against the Python `tokenizers` oracle** on both supported models.
- **Default model: `multilingual-e5-small`** (384 dimensions, asymmetric `query:`/`passage:` prefixes), selected by a retrieval-eval harness (MRR **1.000** vs 0.938 for the MiniLM fallback).
- **Hybrid search built for debugging notes**: semantic vectors catch paraphrases, FTS5 catches exact error codes, tool names and client names; weighted Reciprocal Rank Fusion (k = 60) merges summary, chunk and keyword channels.
- **Concurrency-safe by construction**: SQLite WAL + busy timeout + atomic Markdown writes; the index is always rebuildable.
- **271 tests, zero build warnings.** Operational logs carry a per-operation id on stderr; **query text is never logged** — length + truncated SHA-256 only.

## 🛠️ Quickstart (CLI)

```bash
keepinmd init                                  # create ./.memory in the current project

keepinmd create --doc-key jwt-grace-fix \
  --title "Fix JWT expiry false negatives" \
  --kind troubleshooting \
  --summary "JWT rejected despite NotBefore grace; clock skew confirmed" \
  --tags auth,jwt \
  --content-file fix.md                        # or '-' to read the body from stdin

keepinmd search "jwt expired clock skew" --top-k 5
keepinmd get jwt-grace-fix                     # --all-versions for the version chain
keepinmd update jwt-grace-fix --summary "..."  # supersedes by default; --mode overwrite replaces in place
keepinmd reindex                               # reconcile the disposable index with the files

keepinmd mcp                                   # stdio MCP server
```

Useful global options: `--store project|global|both|auto`, `--models-dir <dir>`, `--json` (machine-readable output), `--verbose`.

Exit codes: `0` ok · `1` internal · `2` not_found · `3` conflict · `4` validation · `5` store_not_initialized.

## 🔌 MCP server

`keepinmd mcp` speaks MCP over stdio (newline-delimited JSON-RPC): logs go to stderr, stdout carries the protocol only. Tools: `memory_init`, `memory_create`, `memory_update`, `memory_search`, `memory_get`, `memory_link`, `memory_delete`, `memory_reindex` — with exact contract schemas, per-call operation ids, and graceful shutdown on stdin EOF. Works with any MCP-capable client: OpenCode, Claude Code, Unsloth Desktop, and friends.

Ready-to-paste client configuration snippets (OpenCode, Claude Code, other MCP clients) live in the [install & configuration guide](doc/install.md).

## 🤖 Agent skill

Copy `skill/keepinmd/SKILL.md` into your harness's skill directory — OpenCode: `~/.config/opencode/skills/keepinmd/` (global) or `.opencode/skills/keepinmd/` (project); Claude Code: `~/.claude/skills/keepinmd/` or `.claude/skills/keepinmd/`. The skill carries a version number: compare it with the repository copy to check your installed copy is current (details in the [install guide](doc/install.md#5-install-the-agent-skill)).

The skill encodes the operating policy: search before writing, scope choice (project vs. global), structured note format, impacted-reference review, and a strict **no-secrets/no-PII** rule. The tools perform **no** redaction — the agent is the line of defense.

## 📦 Requirements & build

- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build from source (the app targets `net10.0`).
- An ONNX embedding model — **not bundled** (too large for git). Default: `multilingual-e5-small` (~448 MB FP32); expected file names and the full resolution order are in the [install guide](doc/install.md#2-install-location-models-path).

```bash
dotnet build KeepInMD.slnx
dotnet test  KeepInMD.slnx
```

KeepInMD is pre-release: build from source, or publish the single-file artifact yourself (win-x64, ~96 MB, self-contained, **no trimming**, with the mandatory `IncludeNativeLibrariesForSelfExtract` rule). The full recipe and the install steps — location, models, PATH, MCP client wiring, skill installation — are in the [install & configuration guide](doc/install.md).

## 🚧 Status & roadmap

**Pre-release.** The implementation is complete and green — 271 tests, 0 build warnings — and end-to-end smoke tests pass with the real binary and the real model on both surfaces (CLI verbs and MCP stdio). The single-file self-contained publish recipe is validated (win-x64, ~96 MB, smoke-tested with the real model), and the `KeepInMD`/`keepinmd` name is verified available on GitHub, npm, PyPI, crates.io, NuGet, and the obvious domains. Planned: retention/purge commands for archived and superseded notes.

## 📚 Documentation

Guides and design documents live in `doc/`:

- `install.md` — **user guide**: install the binary, models, and PATH; configure OpenCode, Claude Code, and other MCP clients; install the agent skill
- `memory-tool-architecture-brief-v2.md` — master brief, with the versioned decision changelog
- `cli-mcp-contracts-v1.md` — CLI/MCP wire contracts
- `sqlite-schema-design-v1.md` — schema DDL, search/reindex flows, concurrency pragmas
- `dotnet-architecture-design-v1.md` — layering, stack, operational flows

---

## 📄 License

MIT — see [LICENSE](LICENSE).

---

*KeepInMD — keep it in Markdown.*
