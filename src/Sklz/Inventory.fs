module Sklz.Inventory

open Sklz.Config
open Sklz.Domain
open Sklz.Scanner

let build (cfg: AppConfig) : SkillInventoryItem list =
    scan cfg.SourcePath
    |> List.map (fun skill ->
        { Skill = skill
          InstalledInClaude = isInstalled cfg.ClaudePath skill.Name
          InstalledInCodex = isInstalled cfg.CodexPath skill.Name })
