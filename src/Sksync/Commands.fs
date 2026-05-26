module Sksync.Commands

open System
open Sksync.Config
open Sksync.Domain
open Sksync.Inventory
open Sksync.Table

let init () : int =
    let created = writeDefaultConfig ()

    if created then
        printfn "Created %s" defaultConfigPath
        printfn ""
        printfn "Edit it to point at your skills folder, then run `sksync list`."
        0
    else
        printfn "Config already exists at %s — leaving it alone." defaultConfigPath
        0

let private yesNo b = if b then "yes" else "no"

let private describe (item: SkillInventoryItem) =
    item.Skill.Description |> Option.defaultValue ""

let private dateText (item: SkillInventoryItem) =
    item.Skill.DateAdded
    |> Option.map (fun d -> d.ToString("yyyy-MM-dd"))
    |> Option.defaultValue "—"

let list () : int =
    match load defaultConfigPath with
    | Error msg ->
        eprintfn "%s" msg
        1
    | Ok cfg ->
        let inventory = build cfg

        if List.isEmpty inventory then
            printfn "No skills found under %s." cfg.SourcePath
            printfn "Add a folder containing SKILL.md, then re-run `sksync list`."
            0
        else
            let rows =
                inventory
                |> List.map (fun item ->
                    [ item.Skill.Name
                      describe item
                      dateText item
                      yesNo item.InstalledInClaude
                      yesNo item.InstalledInCodex ])

            let table =
                render [ "Skill"; "Description"; "Date Added"; "Claude"; "Codex" ] rows

            printfn "%s" table
            printfn ""
            printfn "Source: %s" cfg.SourcePath
            0
