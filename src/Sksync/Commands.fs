module Sksync.Commands

open System
open Spectre.Console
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

let private outcomeLabel =
    function
    | Sync.Created -> "created"
    | Sync.Overwritten -> "overwritten"

let private runOneSync (cfg: AppConfig) (skill: Skill) (target: Target) =
    let parent = Sync.targetRoot cfg target
    let outcome = Sync.copySkill skill.SourcePath parent skill.Name
    printfn "  %s → %s (%s)" skill.Name (Target.name target) (outcomeLabel outcome)

let syncNamed (skillName: string) (target: Target) : int =
    match load defaultConfigPath with
    | Error msg ->
        eprintfn "%s" msg
        1
    | Ok cfg ->
        let skills = Scanner.scan cfg.SourcePath

        match skills |> List.tryFind (fun s -> s.Name = skillName) with
        | None ->
            eprintfn "No skill named '%s' under %s." skillName cfg.SourcePath
            1
        | Some skill ->
            printfn "Syncing 1 skill to %s:" (Target.name target)
            runOneSync cfg skill target
            0

let private statusSuffix (item: SkillInventoryItem) =
    sprintf "  [grey](claude: %s, codex: %s)[/]" (yesNo item.InstalledInClaude) (yesNo item.InstalledInCodex)

let syncInteractive () : int =
    match load defaultConfigPath with
    | Error msg ->
        eprintfn "%s" msg
        1
    | Ok cfg ->
        let inventory = build cfg

        if List.isEmpty inventory then
            printfn "No skills found under %s." cfg.SourcePath
            0
        else
            let skillPrompt = MultiSelectionPrompt<string>()

            skillPrompt.Title <- "Select skills to sync"
            skillPrompt.PageSize <- 15
            skillPrompt.InstructionsText <- "[grey]<space> toggle, <enter> confirm[/]"

            skillPrompt.Converter <-
                Func<string, string>(fun name ->
                    let item = inventory |> List.find (fun it -> it.Skill.Name = name)
                    name + statusSuffix item)

            for item in inventory do
                skillPrompt.AddChoice(item.Skill.Name) |> ignore

            let chosenNames = AnsiConsole.Prompt(skillPrompt) |> List.ofSeq

            if List.isEmpty chosenNames then
                printfn "No skills selected. Nothing to do."
                0
            else
                let targetPrompt = MultiSelectionPrompt<string>()
                targetPrompt.Title <- "Sync to which targets?"
                targetPrompt.PageSize <- 5
                targetPrompt.InstructionsText <- "[grey]<space> toggle, <enter> confirm[/]"
                targetPrompt.AddChoices([| "claude"; "codex" |]) |> ignore

                let chosenTargets =
                    AnsiConsole.Prompt(targetPrompt)
                    |> Seq.choose Target.tryParse
                    |> List.ofSeq

                if List.isEmpty chosenTargets then
                    printfn "No targets selected. Nothing to do."
                    0
                else
                    let chosenSkills =
                        chosenNames
                        |> List.choose (fun n ->
                            inventory
                            |> List.tryFind (fun it -> it.Skill.Name = n)
                            |> Option.map (fun it -> it.Skill))

                    printfn ""

                    printfn
                        "Syncing %d skill(s) to %d target(s):"
                        (List.length chosenSkills)
                        (List.length chosenTargets)

                    for skill in chosenSkills do
                        for target in chosenTargets do
                            runOneSync cfg skill target

                    0
