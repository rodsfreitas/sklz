module Sksync.Domain

open System

type Target =
    | Claude
    | Codex

module Target =
    let all = [ Claude; Codex ]

    let name =
        function
        | Claude -> "claude"
        | Codex -> "codex"

    let tryParse (s: string) =
        match s.ToLowerInvariant() with
        | "claude" -> Some Claude
        | "codex" -> Some Codex
        | _ -> None

type SyncStrategy =
    | Copy
    | Symlink

type Skill =
    { Name: string
      SourcePath: string
      SkillFilePath: string
      Description: string option
      DateAdded: DateOnly option }

type SkillInventoryItem =
    { Skill: Skill
      InstalledInClaude: bool
      InstalledInCodex: bool }
