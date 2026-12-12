module Sklz.Domain

open System

type Target =
    | Claude
    | Codex
    | Pi
    | Agy

module Target =
    let all = [ Claude; Codex; Pi; Agy ]

    let name =
        function
        | Claude -> "claude"
        | Codex -> "codex"
        | Pi -> "pi"
        | Agy -> "agy"

    let tryParse (s: string) =
        match s.ToLowerInvariant() with
        | "claude" -> Some Claude
        | "codex" -> Some Codex
        | "pi" -> Some Pi
        | "agy" -> Some Agy
        | _ -> None

type SyncStrategy =
    | Copy
    | Symlink

module SyncStrategy =
    let name =
        function
        | Copy -> "copy"
        | Symlink -> "symlink"

    let tryParse (s: string) =
        match s.ToLowerInvariant() with
        | "copy" -> Some Copy
        | "symlink" -> Some Symlink
        | _ -> None

type Skill =
    { Name: string
      SourcePath: string
      SkillFilePath: string
      Description: string option
      DateAdded: DateOnly option }

type SkillInventoryItem =
    { Skill: Skill
      InstalledInClaude: bool
      InstalledInCodex: bool
      InstalledInPi: bool
      InstalledInAgy: bool }
