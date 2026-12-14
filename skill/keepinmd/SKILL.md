---
name: keepinmd
version: 0.1.0
description: Use when the user asks to remember, save, recall, or look up project knowledge, decisions, troubleshooting fixes, client histories, or architectural context — or when starting work (troubleshooting, a client question, a design decision) that past sessions may have already solved. Drives the KeepInMD memory tools (search before writing, structured notes, no secrets).
---

# KeepInMD — agent memory skill

KeepInMD is a local-first, fully offline memory for coding agents. Markdown files
are the source of truth; the SQLite index is disposable — **deleting `memory.db`
anytime is safe: your memory is the files, not the index** (`memory_reindex`
rebuilds it). Notes live in `.memory/` (project) or `~/.keepinmd/` (global).
Each store also carries a deterministic `INDEX.md` catalog (regenerated on
writes and by `memory_reindex`) — read it directly for a quick overview when
a full search is not needed.

## Tools

Exact wire parameter names (all optional at the protocol level; "required"
means the tool rejects the call without it):

| Tool | Parameters |
| :--- | :--- |
| `memory_search` | `query` (required), `kind?`, `tags?`, `status?` (default `active`; also `superseded`/`archived`/`all`), `topK?` (1–50), `store?` |
| `memory_get` | `docKey` (required), `store?`, `allVersions?` (whole version chain) |
| `memory_create` | `docKey`, `title`, `kind`, `contentMd` (required); `summary?`, `tags?`, `relations?`, `store?` |
| `memory_update` | `docKey` (required) + at least one of `title?`, `summary?`, `tags?`, `contentMd?` (null = unchanged); `mode?` = `superseded` (default) or `overwrite`; returns `previousTitle` and `impactedReferences` |
| `memory_link` | `sourceKey`, `targetKey`, `type` (required; `related` or `supersedes`), `store?` |
| `memory_delete` | `docKey` (required), `hard?` (default: soft-delete to `.archive/`), `store?`; returns `impactedReferences` |
| `memory_reindex` | `full?` (full rebuild), `store?` |
| `memory_init` | `store?`; idempotent |

`kind` is one of `architecture` | `troubleshooting` | `guides` | `sessions`.
`store` is one of `project` | `global` | `both` | `auto` (default behaves as
`auto`).
`docKey` is an immutable slug `^[a-z0-9]+(-[a-z0-9]+)*$` — one key per topic,
forever.

## Workflow 1 — search BEFORE you write

Never create a note without checking whether the topic already exists:

1. `memory_search` with the concrete problem words (error messages, tool names,
   client names) — not abstract topics.
2. If a hit looks relevant, `memory_get` it before acting on it.
3. Only then choose:
   - topic exists → `memory_update` (same `docKey`, new version);
   - topic is new → `memory_create`.
4. If `memory_create` fails with `conflict`, read the returned `existing`
   metadata (title, summary, status) and decide: update that note, or pick a
   genuinely different `docKey`. Never force a duplicate.

## Workflow 2 — choose the right scope

- `store: "project"` (default): everything specific to this repository — its
  architecture decisions, its bugs, its clients, its session history.
- `store: "global"`: knowledge that outlives repositories — user preferences,
  cross-project tooling know-how, general troubleshooting patterns.
- When in doubt, write to the project store; promote to global only when the
  note is clearly repo-independent.

## Workflow 3 — structure every note

Note content is written in the user's working language (Italian for this
user). `summary` must be dense with keywords (error codes, tool names, file
paths, client names) — it is the primary search surface. For troubleshooting
notes use this body structure:

```markdown
# <Title>

## Problema
<Symptoms, exact error messages, when it happens.>

## Causa
<Root cause, confirmed — not guessed.>

## Soluzione
<The fix, step by step, with commands.>

## Script LINQPad / Query SQL
<Reusable code, if any.>
```

Other kinds follow the same spirit: `architecture` notes record the decision
and its rationale; `guides` record reproducible procedures; `sessions` record
a dated work summary with outcome and open items.

Add precise `tags` (2–5, lowercase, kebab-case) and link related notes with
`relations` (shape: `{"related": ["other-note-key", ...], "supersedes": []}`)
or `memory_link` so the graph stays navigable.

## Workflow 4 — images and diagrams

When a diagram, screenshot, or image is saved under `assets/`, do not store the
image alone: use your vision capability to write a descriptive `.md` note
(what the image shows, the decisions it encodes) and keep the image path in
the note. The text is what future searches will find.

## Workflow 5 — review impacted references

`memory_update` and `memory_delete` return `impactedReferences`: active notes
that link toward the changed note. When the list is non-empty:

1. `memory_get` each impacted note.
2. If the change makes them inconsistent (wrong facts, dead steps), update them
   too — same rules as Workflow 3.
3. If they are merely related context, leave them alone.

## Privacy — no secrets, ever

`.memory/` lives inside the client's repository. Committing it is a
**per-project decision** (check the repo's `.gitignore` — some projects keep
it unversioned because notes may carry sensitive content). You are the only
line of defense (the tool does no redaction). Never write into any memory note:

- credentials, passwords, API keys, tokens, connection strings;
- personal data about real people (documents, health, addresses);
- anything the user would not want in a public repo.

Reference secrets by location instead ("the PAT is in the client's Vault,
key `acme-prod`"), never by value. If the user pastes a secret into a note
request, sanitize it and say so.

## Maintenance

- After editing/moving note files by hand (outside the tools), run
  `memory_reindex` so the index matches the files.
- `memory_delete` defaults to soft-delete (`.archive/`, excluded from default
  search); use `hard: true` only when the user explicitly asks for removal.
- Search defaults to `status: "active"`; pass `status: "superseded"`,
  `"archived"`, or `"all"` only when the user explicitly wants history.

## Versioning

Skill version: **0.1.0** (mirrored in the frontmatter `version`). Bump it on
every change to this file. Installed copies are static files — to check yours
is current, compare this version with `skill/keepinmd/SKILL.md` in the
KeepInMD repository and re-copy when they differ.