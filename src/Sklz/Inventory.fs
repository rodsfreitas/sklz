module Sklz.Inventory

open Sklz.Config
open Sklz.Domain
open Sklz.Scanner

type SourceInventory =
    { Source: SkillSource
      Items: SkillInventoryItem list }

let build (cfg: AppConfig) : SourceInventory list =
    cfg.Sources
    |> List.map (fun source ->
        { Source = source
          Items =
            scan source.Path
            |> List.map (fun skill ->
                { Skill = skill
                  InstalledInClaude = isInstalled cfg.ClaudePath skill.Name
                  InstalledInCodex = isInstalled cfg.CodexPath skill.Name
                  InstalledInPi = isInstalled cfg.PiPath skill.Name
                  InstalledInAgy = isInstalled cfg.AgyPath skill.Name }) })

/// Skill names that appear in more than one source, with the source names
/// they appear in.
let duplicateNames (inventories: SourceInventory list) : (string * string list) list =
    inventories
    |> List.collect (fun inv -> inv.Items |> List.map (fun item -> item.Skill.Name, inv.Source.Name))
    |> List.groupBy fst
    |> List.choose (fun (name, occurrences) ->
        if List.length occurrences > 1 then
            Some(name, occurrences |> List.map snd)
        else
            None)
