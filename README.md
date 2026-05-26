# sksync

A small terminal app that syncs locally-authored AI skills across CLI tools
(Claude, Codex). Written in F# on .NET.

> Status: **iteration 1** — scaffold + `init` + `list`. See `iterations.md` in
> the design folder for the roadmap and tracking issue
> [#1](https://github.com/rodsfreitas/sksync/issues/1).

## Quickstart

Requires .NET 10 SDK.

```bash
dotnet build src/Sksync/Sksync.fsproj

# create ~/.skill-sync/config.toml with sensible defaults
dotnet run --project src/Sksync/Sksync.fsproj -- init

# list source skills + per-target install state
dotnet run --project src/Sksync/Sksync.fsproj -- list
```

## What it does (iteration 1)

- `init` — writes `~/.skill-sync/config.toml` with default paths if it doesn't
  already exist.
- `list` — scans the configured `[skills].source` folder for `{skill}/SKILL.md`,
  parses optional YAML frontmatter (`name`, `description`, `dateAdded`), and
  renders a table showing whether each skill is also present under the
  configured Claude and Codex skill folders.

Sync, doctor, interactive mode, etc. come in later iterations.

## Layout

```
src/Sksync/
  Domain.fs        types (Skill, Target, …)
  Frontmatter.fs   tiny YAML frontmatter reader
  Config.fs        load/write ~/.skill-sync/config.toml
  Scanner.fs       discover {skill}/SKILL.md under the source folder
  Inventory.fs     join source skills with per-target install state
  Table.fs         ASCII table renderer
  Commands.fs      init + list
  Program.fs       arg dispatch
```
