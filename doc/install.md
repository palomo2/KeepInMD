# Installing and configuring KeepInMD

User guide: get the `keepinmd` binary onto a machine, wire it into MCP-capable
clients, and install the agent skill. Design documents live beside this file
(see the Documentation section of the [README](../README.md)).

## 1. Get the binary

KeepInMD is pre-release: there are no downloadable binaries yet — build from
source (requires the [.NET 10 SDK](https://dotnet.microsoft.com/download), the
app targets `net10.0`).

### Single-file artifact (recommended for installation)

From the repository root:

```powershell
dotnet publish src/KeepInMD -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

→ `keepinmd.exe` (~96 MB). For other platforms swap `-r` (`linux-x64`,
`linux-arm64`, `osx-x64`, `osx-arm64`); on Unix the artifact is `keepinmd`
(no extension). The assembly is named `keepinmd` (lowercase) by design,
matching the CLI name.

Three hard-won rules (brief v18/v19):

- **`IncludeNativeLibrariesForSelfExtract=true` is mandatory**: without it the
  single-file bundle silently omits `onnxruntime.dll` (NETSDK1236 names it; the
  file ends up neither bundled nor copied next to the exe) and inference dies
  at runtime. The native libraries self-extract to `%TEMP%` on first run
  (< 1 s, cached afterwards).
- **Never enable trimming**: IL trimming disables the reflection-based
  `System.Text.Json` the wire layer relies on — verified empirically: `create`
  fails at runtime with "Reflection-based serialization has been disabled".
- The residual `NETSDK1236` warning about `.lib` import libraries is benign.

Verify with `keepinmd --version` (prints `0.1.0+<commit>` — the SDK embeds the
source revision automatically). Republishing note: clean the output folder
first — on Windows the filesystem is case-insensitive, so stale `KeepInMD.exe`
artifacts from before the rename collide with the new `keepinmd.exe`.

### Build from source (development)

```bash
dotnet build KeepInMD.slnx
dotnet test  KeepInMD.slnx
```

## 2. Install location, models, PATH

1. Copy the executable into a **stable per-user directory** — not the repo, not
   a temp folder — and add it to your `PATH`. A sensible Windows location is
   `%LOCALAPPDATA%\Programs\keepinmd`; on Unix, any directory on your `PATH`
   (e.g. `~/.local/bin`).
2. Place the ONNX embedding model **in a `models/` folder next to the
   executable**. The model is not bundled (too large for git). Default:
   `multilingual-e5-small` (~448 MB FP32). Expected file names:
   - `multilingual-e5-small.onnx`
   - `multilingual-e5-small.tokenizer.json`
   - `multilingual-e5-small.tokenizer_config.json` (optional)

   Export/download the ONNX model from its publisher (e.g. Hugging Face).
   Resolution order: `--models-dir` > `KEEPINMD_MODELS` environment variable >
   `models/` next to the executable > next to the executable. With the files in
   `models/` next to the exe, no environment variable is needed and the
   installation is not coupled to any repository path. (v1 never downloads
   models automatically; file names can be overridden via
   `embedding.modelPath` / `embedding.tokenizerPath` in the store `config.json`.)
3. Verify: `keepinmd --version`, then a smoke round in a scratch directory:
   `keepinmd init`, `keepinmd create`, `keepinmd search`.

The embedding-capable verbs fail fast (exit 4) before touching the store if the
model files are missing; `init` never requires models.

## 3. Store layout

- **Project store**: `<project>/.memory/` — everything repo-specific.
- **Global store**: `~/.keepinmd/` — knowledge that outlives repositories.
- Store detection walks up from the working directory looking for `.memory/` or
  a git root; `--store project|global|both|auto` selects per command (default
  behaves as `auto`).
- Committing `.memory/` is a **per-project decision**: notes may carry local
  paths, pasted credentials, or client data, and the tool performs no
  redaction. This repo keeps `.memory/` unversioned.

## 4. Configure your MCP client

`keepinmd mcp` speaks MCP over stdio (newline-delimited JSON-RPC): stdout
carries the protocol only, logs go to stderr. Any MCP-capable client can drive
it; tools are `memory_init`, `memory_create`, `memory_update`, `memory_search`,
`memory_get`, `memory_link`, `memory_delete`, `memory_reindex`.

### OpenCode

Register the server in the global config `~/.config/opencode/opencode.jsonc`
(or a project's `.opencode/opencode.jsonc`):

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "servers": {
      "keepinmd": {
        "type": "local",
        "command": ["keepinmd", "mcp"],
        "protocol": "legacy"
      }
    }
  }
}
```

- **`protocol: "legacy"` matters**: keepinmd is built on MCP SDK 2.4.1
  (handshake revision 2025-11-25). OpenCode probes newer revisions by default
  and can wait up to the startup timeout against older servers; `legacy` skips
  the probe.
- Tools appear **prefixed** in the client (`keepinmd_memory_search`, ...); the
  agent skill uses the bare names and maps without issues.
- Leave `pool` at its default (one server process per directory, cwd =
  workspace) — store detection then roots the project store at the right repo.
- The config applies live on save; a new `PATH` entry requires restarting
  OpenCode (or put the absolute path of the exe in `command`).

### Claude Code

```bash
claude mcp add keepinmd --scope user -- keepinmd mcp
```

`--scope user` makes it available in all your projects; `--scope project`
writes a committable `.mcp.json` at the project root; the default `local`
scope stays private to the current project. Equivalent `.mcp.json` entry:

```json
{
  "mcpServers": {
    "keepinmd": {
      "type": "stdio",
      "command": "keepinmd",
      "args": ["mcp"]
    }
  }
}
```

Check with `claude mcp list` (status `✔ Connected`) or `/mcp` inside a session.
Tools appear as `mcp__keepinmd__memory_search` etc. Claude Code asks stdio
servers whether they support newer protocol revisions and keeps older ones on
the earlier handshake automatically — no extra flag needed (pin it with
`MCP_PROTOCOL_NEGOTIATION=legacy` only if you ever have to).

### Other clients

Point any MCP client at the command `keepinmd` with argument `mcp` (stdio
transport). Tool names and schemas are exactly the ones in
`doc/cli-mcp-contracts-v1.md` §3.

## 5. Install the agent skill

Copy `skill/keepinmd/SKILL.md` into the client's skill directory:

| Client      | Personal (all projects)               | Project                              |
| ----------- | ------------------------------------- | ------------------------------------ |
| OpenCode    | `~/.config/opencode/skills/keepinmd/` | `.opencode/skills/keepinmd/`         |
| Claude Code | `~/.claude/skills/keepinmd/`          | `.claude/skills/keepinmd/`           |

OpenCode also discovers `.claude/skills` and `~/.claude/skills` (compatibility
locations), so a single copy there serves both clients.

The skill carries a version (frontmatter `version` + a Versioning section at
the bottom): compare it with the repository copy to check your installed copy
is current, and re-copy when they differ. Installed copies are static files —
nothing updates them automatically.

The skill encodes the operating policy: search before writing, scope choice,
structured note format, impacted-reference review, and a strict no-secrets/no-PII
rule. The tools perform **no** redaction — the agent is the line of defense.

## 6. Verify the whole setup

1. `keepinmd --version` → `0.1.0+<commit>`.
2. In the client: ask the agent to "remember that ..." (or call
   `memory_search` / `memory_create` directly). A first `memory_init` may be
   needed for the store.
3. After hand-editing note files outside the tools, run
   `keepinmd reindex` (or `memory_reindex`) so the index matches the files.
