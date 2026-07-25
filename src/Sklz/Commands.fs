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

let addSource (name: string) (path: string) : int =
    match Sklz.Config.addSource (configPath ()) name path with
    | Ok addedPath ->
        printfn $"Added source '{name}': {addedPath}"
        0
    | Error msg ->
        eprintfn $"{msg}"
        1

let private yesNo b = if b then "yes" else "no"

/// Options for `list`: a rendering choice plus filters, which apply
/// conjunctively. All-None filters list everything.
type ListOptions =
    { Json: bool
      Pattern: string option
      NotInstalledIn: Target option
      SourceName: string option }

module ListOptions =
    let defaults =
        { Json = false
          Pattern = None
          NotInstalledIn = None
          SourceName = None }

    /// Json is a rendering choice, not a filter, so it doesn't count here.
    let noFilters (o: ListOptions) =
        o.Pattern.IsNone && o.NotInstalledIn.IsNone && o.SourceName.IsNone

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

let private matchesPattern (pattern: string) (item: SkillInventoryItem) =
    let contains (s: string) =
        s.Contains(pattern, StringComparison.OrdinalIgnoreCase)

    contains item.Skill.Name
    || contains (item.Skill.Description |> Option.defaultValue "")

let private applyFilters (filters: ListOptions) (inventories: SourceInventory list) =
    let keepSource (inv: SourceInventory) =
        match filters.SourceName with
        | Some name -> inv.Source.Name = name
        | None -> true

    let keepItem (item: SkillInventoryItem) =
        (match filters.Pattern with
         | Some p -> matchesPattern p item
         | None -> true)
        && (match filters.NotInstalledIn with
            | Some Claude -> not item.InstalledInClaude
            | Some Codex -> not item.InstalledInCodex
            | Some Pi -> not item.InstalledInPi
            | None -> true)

    let filtered =
        inventories
        |> List.filter keepSource
        |> List.map (fun inv -> { inv with Items = inv.Items |> List.filter keepItem })

    // Unfiltered, an empty source still gets a "(no skills)" line so the user
    // sees it is configured. Under a filter that line is just noise.
    if ListOptions.noFilters filters then
        filtered
    else
        filtered |> List.filter (fun inv -> not (List.isEmpty inv.Items))

/// `--source` naming something that isn't configured is a typo, not an empty
/// result: say so rather than printing "nothing matched".
let private checkSourceName (cfg: AppConfig) (filters: ListOptions) =
    match filters.SourceName with
    | Some name when cfg.Sources |> List.forall (fun s -> s.Name <> name) ->
        let known = cfg.Sources |> List.map (fun s -> s.Name) |> String.concat ", "
        Error $"No source named '{name}' in config. Known sources: {known}"
    | _ -> Ok()

let list (opts: ListOptions) : int =
    match load (configPath ()) with
    | Error msg ->
        eprintfn $"{msg}"
        1
    | Ok cfg ->
        match checkSourceName cfg opts with
        | Error msg ->
            eprintfn $"{msg}"
            1
        | Ok() ->

        let inventories = build cfg |> applyFilters opts
        let total = inventories |> List.sumBy (fun inv -> List.length inv.Items)

        // Filters narrow the JSON array too, so --json stays the machine-readable
        // mirror of what the table would show.
        if opts.Json then
            listAsJson inventories
        elif total = 0 && not (ListOptions.noFilters opts) then
            printfn "No skills matched the given filters."
            0
        else
            listAsTable inventories

let private outcomeLabel =
    function
    | Sync.Created -> "created"
    | Sync.Overwritten -> "overwritten"

let private plannedLabel =
    function
    | Sync.Created -> "would create"
    | Sync.Overwritten -> "would overwrite"

/// Sync one skill into one target, reporting the result line. Returns the
/// outcome, or None if the write blew up (bad permissions, disk full, …).
/// Under [dryRun] nothing is written: the outcome is predicted instead.
let private runOneSync (cfg: AppConfig) (dryRun: bool) (skill: Skill) (target: Target) : Sync.SyncOutcome option =
    let parent = Sync.targetRoot cfg target

    try
        let outcome, label =
            if dryRun then
                let outcome = Sync.previewSkill parent skill.Name
                outcome, plannedLabel outcome
            else
                let outcome = Sync.syncSkill cfg.SyncStrategy skill.SourcePath parent skill.Name
                outcome, outcomeLabel outcome

        printfn $"  {skill.Name} → {Target.name target} ({label})"
        Some outcome
    with ex ->
        eprintfn $"  {skill.Name} → {Target.name target} (failed: {ex.Message})"
        None

// A name given to `sync <name>` may be qualified as <source>/<name> to pick
// among sources that both contain the skill.
let private splitQualified (raw: string) =
    match raw.IndexOf '/' with
    | -1 -> None, raw
    | i -> Some(raw.Substring(0, i)), raw.Substring(i + 1)

/// Turn one raw (possibly qualified) name into a skill, or into the lines
/// explaining why it can't be resolved. [scanned] is every source paired with
/// its skills, scanned once for the whole batch. [targetsLabel] is the `--to`
/// value to echo back in the qualified-form hint.
let private resolveName
    (scanned: (SkillSource * Skill list) list)
    (targetsLabel: string)
    (raw: string)
    : Result<Skill, string list> =
    let sourceName, skillName = splitQualified raw

    match sourceName with
    | Some name ->
        match scanned |> List.tryFind (fun (s, _) -> s.Name = name) with
        | None ->
            let known = scanned |> List.map (fun (s, _) -> s.Name) |> String.concat ", "
            Error [ $"No source named '{name}' in config. Known sources: {known}" ]
        | Some(source, skills) ->
            match skills |> List.tryFind (fun s -> s.Name = skillName) with
            | None -> Error [ $"No skill named '{skillName}' under {source.Name} ({source.Path})." ]
            | Some skill -> Ok skill
    | None ->
        let candidates =
            scanned
            |> List.collect (fun (source, skills) ->
                skills |> List.filter (fun s -> s.Name = skillName) |> List.map (fun s -> source, s))

        match candidates with
        | [] -> Error [ $"No skill named '{skillName}' in any configured source." ]
        | [ (_, skill) ] -> Ok skill
        | many ->
            let first, _ = List.head many

            Error
                [ $"Skill name '{skillName}' is ambiguous across sources:"
                  for source, _ in many do
                      $"  {source.Name}/{skillName}"
                  $"Re-run with the qualified form, e.g. `sklz sync {first.Name}/{skillName} --to {targetsLabel}`." ]

/// Non-interactive sync of a batch of skills into a batch of targets. Every
/// name is resolved first; if any one of them fails the whole batch aborts
/// with nothing written, so a typo can never leave a half-applied sync.
let syncBatch (rawNames: string list) (useAll: bool) (targets: Target list) (dryRun: bool) : int =
    match load (configPath ()) with
    | Error msg ->
        eprintfn $"{msg}"
        1
    | Ok cfg ->
        let targetsLabel = targets |> List.map Target.name |> String.concat ","
        let scanned = cfg.Sources |> List.map (fun s -> s, Scanner.scan s.Path)

        let resolved =
            if useAll then
                scanned |> List.collect (fun (_, skills) -> skills) |> List.map Ok
            else
                rawNames |> List.map (resolveName scanned targetsLabel)

        match resolved |> List.collect (function Error lines -> lines | Ok _ -> []) with
        | _ :: _ as errors ->
            for line in errors do
                eprintfn $"{line}"

            1
        | [] ->
            let skills =
                resolved
                |> List.choose (function Ok s -> Some s | Error _ -> None)
                |> List.distinctBy (fun s -> s.SourcePath)

            if List.isEmpty skills then
                printfn "No skills found in any configured source."
                0
            else
                // `--all` can pull the same name out of two sources; both get
                // copied, so the later source wins at the destination.
                if useAll then
                    skills
                    |> List.countBy (fun s -> s.Name)
                    |> List.iter (fun (name, n) ->
                        if n > 1 then
                            eprintfn $"Warning: skill '{name}' exists in multiple sources — the last one copied wins.")

                let skillCount = List.length skills
                let targetCount = List.length targets

                let verb = if dryRun then "Would sync" else "Syncing"

                if skillCount = 1 && targetCount = 1 then
                    printfn $"{verb} 1 skill to {Target.name (List.head targets)}:"
                else
                    printfn $"{verb} {skillCount} skill(s) to {targetCount} target(s):"

                let results =
                    [ for skill in skills do
                          for target in targets do
                              runOneSync cfg dryRun skill target ]

                let created = results |> List.filter ((=) (Some Sync.Created)) |> List.length
                let overwritten = results |> List.filter ((=) (Some Sync.Overwritten)) |> List.length
                let failed = results |> List.filter Option.isNone |> List.length

                printfn ""

                if failed = 0 && dryRun then
                    printfn $"Would sync {created + overwritten} ({created} to create, {overwritten} to overwrite). Nothing written."
                    0
                elif failed = 0 then
                    printfn $"Done: {created + overwritten} synced ({created} created, {overwritten} overwritten)."
                    0
                else
                    printfn $"Done: {created + overwritten} synced, {failed} failed."
                    1

let private statusSuffix (item: SkillInventoryItem) =
    $"  [grey](claude: {yesNo item.InstalledInClaude}, codex: {yesNo item.InstalledInCodex}, pi: {yesNo item.InstalledInPi})[/]"

let private isInteractiveTerminal () =
    AnsiConsole.Profile.Capabilities.Interactive && not Console.IsInputRedirected

let syncInteractive (dryRun: bool) : int =
    // Spectre throws if a selection prompt is shown without a TTY, so fail with
    // a usable message instead.
    if not (isInteractiveTerminal ()) then
        eprintfn "sklz sync requires an interactive terminal."
        eprintfn "Use the non-interactive form: sklz sync <name>... --to claude,codex,pi"
        eprintfn "Or sync everything: sklz sync --all --to claude"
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
                let backToSkills = "__sklz_back_to_skills__"

                let rec chooseSkills selectedKeys =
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

                    for selectedKey in selectedKeys do
                        skillPrompt.Select(selectedKey) |> ignore

                    let chosenKeys =
                        AnsiConsole.Prompt(skillPrompt)
                        |> Seq.filter (fun v -> Map.containsKey v byKey)
                        |> List.ofSeq

                    if List.isEmpty chosenKeys then
                        printfn "No skills selected. Nothing to do."
                        0
                    else
                        chooseTargets chosenKeys

                and chooseTargets chosenKeys =
                    let targetPrompt = MultiSelectionPrompt<string>()
                    targetPrompt.Title <- "Sync to which targets?"
                    targetPrompt.PageSize <- 5
                    targetPrompt.InstructionsText <- "[grey]<space> toggle, <enter> confirm, <esc> back[/]"
                    targetPrompt.AddChoices([| "claude"; "codex"; "pi" |]) |> ignore
                    targetPrompt.AddCancelResult(backToSkills) |> ignore

                    let chosenTargetNames = AnsiConsole.Prompt(targetPrompt) |> List.ofSeq

                    if chosenTargetNames = [ backToSkills ] then
                        chooseSkills chosenKeys
                    else
                        let chosenTargets = chosenTargetNames |> List.choose Target.tryParse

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
                            let verb = if dryRun then "Would sync" else "Syncing"
                            printfn $"{verb} {skillCount} skill(s) to {targetCount} target(s):"

                            for skill in chosenSkills do
                                for target in chosenTargets do
                                    runOneSync cfg dryRun skill target |> ignore

                            0

                chooseSkills []
