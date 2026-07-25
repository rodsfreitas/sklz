module Sklz.Commands

open System
open Spectre.Console
open Sklz.Config
open Sklz.Domain
open Sklz.Inventory
open Sklz.Table

let init () : int =
    let created = writeDefaultConfig ()

    if created then
        printfn $"Created {configPath ()}"
        printfn ""
        printfn "Edit it to point at your skills folder, then run `sklz list`."
        0
    else
        printfn $"Config already exists at {configPath ()} — leaving it alone."
        0

let private yesNo b = if b then "yes" else "no"

type ListOptions = { Json: bool }

module ListOptions =
    let defaults = { Json = false }

let private duplicateWarnings (inventories: SourceInventory list) =
    match duplicateNames inventories with
    | [] -> []
    | dups ->
        [ for name, sourceNames in dups do
              let joined = String.concat ", " sourceNames
              $"Warning: skill '{name}' exists in multiple sources: {joined}"
          "Use the qualified form <source>/<name> when syncing by name." ]

/// stdout carries the JSON array and nothing else; the warnings the table view
/// prints inline go to stderr instead.
let private listAsJson (inventories: SourceInventory list) : int =
    printfn "%s" (inventories |> ListModel.ofInventories |> ListModel.toJson)

    for warning in duplicateWarnings inventories do
        eprintfn $"{warning}"

    0

let private listAsTable (inventories: SourceInventory list) : int =
    let total = inventories |> List.sumBy (fun inv -> List.length inv.Items)

    if total = 0 then
        printfn "No skills found under any configured source:"

        for inv in inventories do
            printfn $"  {inv.Source.Name}: {inv.Source.Path}"

        printfn "Add a folder containing SKILL.md, then re-run `sklz list`."
        0
    else
        for inv in inventories do
            printfn $"Source: {inv.Source.Name} ({inv.Source.Path})"

            if List.isEmpty inv.Items then
                printfn "  (no skills)"
            else
                let rows = ListModel.ofInventory inv |> List.map ListModel.tableCells
                printfn $"{render ListModel.tableHeaders rows}"

            printfn ""

        for warning in duplicateWarnings inventories do
            printfn $"{warning}"

        0

let list (opts: ListOptions) : int =
    match load (configPath ()) with
    | Error msg ->
        eprintfn $"{msg}"
        1
    | Ok cfg ->
        let inventories = build cfg

        if opts.Json then
            listAsJson inventories
        else
            listAsTable inventories

let private outcomeLabel =
    function
    | Sync.Created -> "created"
    | Sync.Overwritten -> "overwritten"

let private runOneSync (cfg: AppConfig) (skill: Skill) (target: Target) =
    let parent = Sync.targetRoot cfg target
    let outcome = Sync.copySkill skill.SourcePath parent skill.Name
    printfn $"  {skill.Name} → {Target.name target} ({outcomeLabel outcome})"

// A name given to `sync <name>` may be qualified as <source>/<name> to pick
// among sources that both contain the skill.
let private splitQualified (raw: string) =
    match raw.IndexOf '/' with
    | -1 -> None, raw
    | i -> Some(raw.Substring(0, i)), raw.Substring(i + 1)

let syncNamed (rawName: string) (target: Target) : int =
    match load (configPath ()) with
    | Error msg ->
        eprintfn $"{msg}"
        1
    | Ok cfg ->
        let sourceName, skillName = splitQualified rawName

        let syncOne (skill: Skill) =
            printfn $"Syncing 1 skill to {Target.name target}:"
            runOneSync cfg skill target
            0

        match sourceName with
        | Some name ->
            match cfg.Sources |> List.tryFind (fun s -> s.Name = name) with
            | None ->
                let known = cfg.Sources |> List.map (fun s -> s.Name) |> String.concat ", "
                eprintfn $"No source named '{name}' in config. Known sources: {known}"
                1
            | Some source ->
                match Scanner.scan source.Path |> List.tryFind (fun s -> s.Name = skillName) with
                | None ->
                    eprintfn $"No skill named '{skillName}' under {source.Name} ({source.Path})."
                    1
                | Some skill -> syncOne skill
        | None ->
            let candidates =
                cfg.Sources
                |> List.collect (fun source ->
                    Scanner.scan source.Path
                    |> List.filter (fun s -> s.Name = skillName)
                    |> List.map (fun s -> source, s))

            match candidates with
            | [] ->
                eprintfn $"No skill named '{skillName}' in any configured source."
                1
            | [ (_, skill) ] -> syncOne skill
            | many ->
                eprintfn $"Skill name '{skillName}' is ambiguous across sources:"

                for source, _ in many do
                    eprintfn $"  {source.Name}/{skillName}"

                let first, _ = List.head many
                let targetName = Target.name target

                eprintfn $"Re-run with the qualified form, e.g. `sklz sync {first.Name}/{skillName} --to {targetName}`."

                1

let private statusSuffix (item: SkillInventoryItem) =
    $"  [grey](claude: {yesNo item.InstalledInClaude}, codex: {yesNo item.InstalledInCodex})[/]"

let private isInteractiveTerminal () =
    AnsiConsole.Profile.Capabilities.Interactive && not Console.IsInputRedirected

let syncInteractive () : int =
    // Spectre throws if a selection prompt is shown without a TTY, so fail with
    // a usable message instead.
    if not (isInteractiveTerminal ()) then
        eprintfn "sklz sync requires an interactive terminal."
        eprintfn "Use the non-interactive form: sklz sync <name> --to claude|codex"
        1
    else
        match load (configPath ()) with
        | Error msg ->
            eprintfn $"{msg}"
            1
        | Ok cfg ->
            let inventories = build cfg |> List.filter (fun inv -> not (List.isEmpty inv.Items))

            // Prompt values are "<source>/<name>" so duplicate skill names across
            // sources stay distinct; the converter renders them back for display.
            let key (sourceName: string) (item: SkillInventoryItem) = sourceName + "/" + item.Skill.Name

            let byKey =
                inventories
                |> List.collect (fun inv -> inv.Items |> List.map (fun item -> key inv.Source.Name item, item))
                |> Map.ofList

            if List.isEmpty inventories then
                printfn "No skills found in any configured source."
                0
            else
                let skillPrompt = MultiSelectionPrompt<string>()

                skillPrompt.Title <- "Select skills to sync"
                skillPrompt.PageSize <- 15
                skillPrompt.InstructionsText <- "[grey]<space> toggle skill or whole folder, <enter> confirm[/]"

                skillPrompt.Converter <-
                    (fun value ->
                        match Map.tryFind value byKey with
                        | Some item -> item.Skill.Name + statusSuffix item
                        // Not a skill key, so it's a group header: a source name.
                        | None -> $"[bold]{value}[/]")

                match inventories with
                | [ single ] ->
                    // A single source needs no group layer.
                    for item in single.Items do
                        skillPrompt.AddChoice(key single.Source.Name item) |> ignore
                | _ ->
                    for inv in inventories do
                        let keys = inv.Items |> List.map (key inv.Source.Name)
                        skillPrompt.AddChoiceGroup(inv.Source.Name, keys) |> ignore

                let chosenKeys =
                    AnsiConsole.Prompt(skillPrompt)
                    |> Seq.filter (fun v -> Map.containsKey v byKey)
                    |> List.ofSeq

                if List.isEmpty chosenKeys then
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
                            chosenKeys
                            |> List.choose (fun k -> Map.tryFind k byKey |> Option.map (fun item -> item.Skill))

                        printfn ""

                        let skillCount = List.length chosenSkills
                        let targetCount = List.length chosenTargets
                        printfn $"Syncing {skillCount} skill(s) to {targetCount} target(s):"

                        for skill in chosenSkills do
                            for target in chosenTargets do
                                runOneSync cfg skill target

                        0
