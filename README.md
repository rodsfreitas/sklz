# sklz

A small terminal app that syncs locally-authored AI skills across CLI tools
(Claude, Codex, Pi). Written in F# on .NET.

> Status: **iteration 3** — multiple source folders + folder-aware list/sync.
> See `iterations.md` in the design folder for the roadmap and tracking issue
> [#1](https://github.com/rodsfreitas/sklz/issues/1).

## Install

The repo is currently **private**, so releases are only reachable through an
authenticated `gh`. Once it goes public this collapses to a plain
`curl -fsSL ... | sh` one-liner; until then:

```bash
gh api repos/rodsfreitas/sklz/contents/install.sh --jq '.content' | base64 -d | sh
```

This detects your OS/arch, downloads the matching self-contained binary from
the latest GitHub release via `gh release download`, and installs it to
`~/.local/bin` (falling back to `/usr/local/bin`). Pin a specific version with
`SKLZ_VERSION=v0.2.0`. Requires `gh auth login` once beforehand.

Every push to `main` bumps the version and tags a release automatically based
on Conventional Commits (`feat` → minor, `fix` → patch, `BREAKING CHANGE` →
major); a GitHub Actions workflow then builds and attaches binaries for
macOS (arm64/x64), Linux (x64/arm64), and Windows (x64).

## Build from source

Requires .NET 10 SDK. This is also the path for contributors, or for running
straight from a checkout without waiting on a release.

```bash
dotnet build src/Sklz/Sklz.fsproj

# create ~/.skill-sync/config.toml with sensible defaults
dotnet run --project src/Sklz/Sklz.fsproj -- init

# list source skills + per-target install state
dotnet run --project src/Sklz/Sklz.fsproj -- list

# add Pi's global skills folder as a named source
dotnet run --project src/Sklz/Sklz.fsproj -- source add pi ~/.pi/agent/skills

# interactively pick skills (grouped by source folder) + targets to sync
dotnet run --project src/Sklz/Sklz.fsproj -- sync

# sync one skill by name; qualify as <source>/<name> if the name is ambiguous
dotnet run --project src/Sklz/Sklz.fsproj -- sync my-skill --to claude

# batch: several skills, several targets, or everything
dotnet run --project src/Sklz/Sklz.fsproj -- sync pp iterate commit --to claude
dotnet run --project src/Sklz/Sklz.fsproj -- sync my-skill --to claude,codex,pi
dotnet run --project src/Sklz/Sklz.fsproj -- sync --all --to claude
```

## Configuration

`~/.skill-sync/config.toml` (override the location with the `SKLZ_CONFIG`
environment variable). Skills can live in more than one folder, declared as
named `[sources.<name>]` sections:

```toml
[sources.personal]
path = "~/Documents/obsidian/main/work/ai-stuff/skills"

[sources.work]
path = "~/Developer/work-skills"

[targets.claude]
path = "~/.claude/skills"

[targets.codex]
path = "~/.codex/skills"

[targets.pi]
path = "~/.pi/agent/skills"

[sync]
# "copy" (default) or "symlink"
strategy = "copy"
```

Add a named source without editing TOML with `sklz source add <name> <path>`.
The folder must already exist; for Pi global skills, use
`sklz source add pi ~/.pi/agent/skills`.

The legacy single-source form still works and is treated as one source named
`default`:

```toml
[skills]
source = "~/ai-skills"
```

## What it does

- `init` — writes `~/.skill-sync/config.toml` with default paths if it doesn't
  already exist.
- `source add <name> <path>` — adds an existing folder as a named source while
  preserving the rest of the config file.
- `list` — scans each configured source folder for `{skill}/SKILL.md`, parses
  optional YAML frontmatter (`name`, `description`, `dateAdded`), and renders
  one table per source showing whether each skill is also present under the
  configured Claude, Codex, and Pi skill folders. Skill names that appear in more
  than one source are flagged.
- `sync` — interactive picker grouped by source folder: `<space>` on a folder
  header toggles the whole folder, `<space>` on a skill toggles just that
  skill, then choose targets.
- `sync <name>... --to <targets>` — installs the named skills into the named
  targets, searching every source. `<targets>` is `claude`, `codex`, `pi`, or a
  comma-separated list (`claude,codex,pi`). Pi defaults to `~/.pi/agent/skills`.
  If a name exists in more than one
  source the command lists the candidates; disambiguate with
  `sync <source>/<name> --to …`. The `[sync] strategy` controls whether skills
  are copied (the default) or directory-symlinked.
- `sync --all --to <targets>` — installs every skill from every source.

The whole batch is validated before anything is copied: an ambiguous name, an
unknown skill, or an invalid target aborts with nothing written, and every
offending name is reported rather than just the first. Each copy prints
`name → target (created|overwritten)`, followed by a summary count. The command
exits non-zero if any copy failed.

Drift detection, doctor, symlink strategy, etc. come in later iterations.

## Preview and filter

**Two questions the CLI can now answer without side effects: "what would this
sync change?" and "which skills match X?"**

- **Preview any sync** — `--dry-run` works on every sync form (one name,
  several, `--to claude,codex`, `--all`). It prints the same lines a real run
  would, marked `(would create)` or `(would overwrite)`, writes nothing, and
  exits 0.
- **Filter the list** — `list <pattern>` matches skill name and description
  case-insensitively, `list --source <name>` restricts to one configured
  source, and `list --not-installed claude` shows only what that target is
  missing.

```bash
sklz sync --all --to claude --dry-run   # what would a full sync touch?
sklz list --not-installed codex         # what is codex missing?
sklz list pyramid --source obsidian     # narrow by both at once
```

Filters are conjunctive, narrow `list --json` as well as the table, and drop a
source whose rows all filtered out rather than printing it empty.

## Layout

```
src/Sklz/
  Domain.fs        types (Skill, Target, …)
  Frontmatter.fs   tiny YAML frontmatter reader
  Config.fs        load/write ~/.skill-sync/config.toml (multi-source aware)
  Scanner.fs       discover {skill}/SKILL.md under a source folder
  Inventory.fs     join source skills with per-target install state, per source
  Sync.fs          copy a skill folder into a target
  Table.fs         ASCII table renderer
  Commands.fs      init + list + sync
  Program.fs       arg dispatch
```
