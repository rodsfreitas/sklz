module Sklz.Commands

open System
open Spectre.Console
open Spectre.Console.Rendering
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
            renderSource AnsiConsole.Console inv.Source.Name inv.Source.Path

            if List.isEmpty inv.Items then
                printfn "  (no skills)"
            else
                let rows = ListModel.ofInventory inv |> List.map ListModel.tableCells
                render AnsiConsole.Console rows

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

/// Sync one skill into one target, reporting the result line. Returns the
/// outcome, or None if the write blew up (bad permissions, disk full, …).
let private runOneSync (cfg: AppConfig) (skill: Skill) (target: Target) : Sync.SyncOutcome option =
    let parent = Sync.targetRoot cfg target

    try
        let outcome = Sync.syncSkill cfg.SyncStrategy skill.SourcePath parent skill.Name
        printfn $"  {skill.Name} → {Target.name target} ({outcomeLabel outcome})"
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

/// Turn one raw (possibly qualified) name into a (source, skill) pair, or into
/// the lines explaining why it can't be resolved. [scanned] is every source
/// paired with its skills, scanned once for the whole batch. [command] and
/// [targetFlag] are echoed back in the qualified-form hint.
let private resolveName
    (command: string)
    (targetFlag: string)
    (scanned: (SkillSource * Skill list) list)
    (targetsLabel: string)
    (raw: string)
    : Result<SkillSource * Skill, string list> =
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
            | Some skill -> Ok(source, skill)
    | None ->
        let candidates =
            scanned
            |> List.collect (fun (source, skills) ->
                skills |> List.filter (fun s -> s.Name = skillName) |> List.map (fun s -> source, s))

        match candidates with
        | [] -> Error [ $"No skill named '{skillName}' in any configured source." ]
        | [ (source, skill) ] -> Ok(source, skill)
        | many ->
            let first, _ = List.head many

            Error
                [ $"Skill name '{skillName}' is ambiguous across sources:"
                  for source, _ in many do
                      $"  {source.Name}/{skillName}"
                  $"Re-run with the qualified form, e.g. `sklz {command} {first.Name}/{skillName} {targetFlag} {targetsLabel}`." ]

let private scanSources (cfg: AppConfig) =
    cfg.Sources |> List.map (fun s -> s, Scanner.scan s.Path)

let private resolveNames
    (command: string)
    (targetFlag: string)
    (scanned: (SkillSource * Skill list) list)
    (targetsLabel: string)
    (rawNames: string list)
    : Result<(SkillSource * Skill) list, string list> =
    let resolved = rawNames |> List.map (resolveName command targetFlag scanned targetsLabel)

    match resolved |> List.collect (function Error lines -> lines | Ok _ -> []) with
    | _ :: _ as errors -> Error errors
    | [] ->
        resolved
        |> List.choose (function Ok pair -> Some pair | Error _ -> None)
        |> List.distinctBy (fun (_, s) -> s.SourcePath)
        |> Ok

let private resolveSources
    (scanned: (SkillSource * Skill list) list)
    (sourceNames: string list)
    : Result<(SkillSource * Skill) list, string list> =
    let known = scanned |> List.map (fun (s, _) -> s.Name) |> String.concat ", "

    let resolved =
        sourceNames
        |> List.distinct
        |> List.map (fun name ->
            match scanned |> List.tryFind (fun (s, _) -> s.Name = name) with
            | None -> Error [ $"No source named '{name}' in config. Known sources: {known}" ]
            | Some(source, skills) -> Ok(skills |> List.map (fun skill -> source, skill)))

    match resolved |> List.collect (function Error lines -> lines | Ok _ -> []) with
    | _ :: _ as errors -> Error errors
    | [] ->
        resolved
        |> List.collect (function Ok pairs -> pairs | Error _ -> [])
        |> List.distinctBy (fun (_, s) -> s.SourcePath)
        |> Ok

let private validateSkillTargetPaths (cfg: AppConfig) (targets: Target list) (skills: Skill list) : string list =
    [ for skill in skills |> List.distinctBy (fun s -> s.Name) do
          for target in targets do
              match Sync.tryTargetPath (Sync.targetRoot cfg target) skill.Name with
              | Ok _ -> ()
              | Error msg -> yield msg ]
    |> List.distinct

/// Non-interactive sync of a batch of skills into a batch of targets. Every
/// name is resolved first; if any one of them fails the whole batch aborts
/// with nothing written, so a typo can never leave a half-applied sync.
let syncBatch (rawNames: string list) (useAll: bool) (targets: Target list) : int =
    match load (configPath ()) with
    | Error msg ->
        eprintfn $"{msg}"
        1
    | Ok cfg ->
        let targetsLabel = targets |> List.map Target.name |> String.concat ","
        let scanned = scanSources cfg

        let resolvedPairs =
            if useAll then
                scanned
                |> List.collect (fun (source, skills) -> skills |> List.map (fun s -> source, s))
                |> List.distinctBy (fun (_, s) -> s.SourcePath)
                |> Ok
            else
                resolveNames "sync" "--to" scanned targetsLabel rawNames

        match resolvedPairs with
        | Error errors ->
            for line in errors do
                eprintfn $"{line}"

            1
        | Ok pairs ->
            let skills = pairs |> List.map snd

            match validateSkillTargetPaths cfg targets skills with
            | _ :: _ as pathErrors ->
                for line in pathErrors do
                    eprintfn $"{line}"

                1
            | [] when List.isEmpty skills ->
                printfn "No skills found in any configured source."
                0
            | [] ->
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

                if skillCount = 1 && targetCount = 1 then
                    printfn $"Syncing 1 skill to {Target.name (List.head targets)}:"
                else
                    printfn $"Syncing {skillCount} skill(s) to {targetCount} target(s):"

                let results =
                    [ for skill in skills do
                          for target in targets do
                              runOneSync cfg skill target ]

                let created = results |> List.filter ((=) (Some Sync.Created)) |> List.length
                let overwritten = results |> List.filter ((=) (Some Sync.Overwritten)) |> List.length
                let failed = results |> List.filter Option.isNone |> List.length

                printfn ""

                if failed = 0 then
                    printfn $"Done: {created + overwritten} synced ({created} created, {overwritten} overwritten)."
                    0
                else
                    printfn $"Done: {created + overwritten} synced, {failed} failed."
                    1

type UnsyncSelection =
    | ByNames of string list
    | BySources of string list
    | AllSources

type private UnsyncItemOutcome =
    | ItemRemoved
    | ItemWouldRemove
    | ItemNotInstalled
    | ItemSkipped
    | ItemFailed

let private skipReasonLabel =
    function
    | Sync.LinkedElsewhere target -> $"linked to {target}"
    | Sync.AmbiguousCopy others ->
        let joined = String.concat ", " others
        $"copy, also in {joined}"
    | Sync.NotASkillDir -> "not a skill directory"
    | Sync.NotADirectory -> "not a directory"

let private runOneUnsync
    (cfg: AppConfig)
    (dryRun: bool)
    (skillName: string)
    (selectedPaths: string list)
    (otherOwners: string list)
    (target: Target)
    : UnsyncItemOutcome =
    let parent = Sync.targetRoot cfg target

    match Sync.tryTargetPath parent skillName with
    | Error msg ->
        Console.Error.WriteLine $"  {skillName} ← {Target.name target} (failed: {msg})"
        ItemFailed
    | Ok targetPath ->
        try
            let entry = Sync.inspect targetPath
            let decision = Sync.decide parent selectedPaths otherOwners entry

            match decision with
            | Sync.Remove _ when dryRun ->
                Console.WriteLine $"  {skillName} ← {Target.name target} (would remove)"
                ItemWouldRemove
            | Sync.Remove _ ->
                Sync.apply targetPath decision
                Console.WriteLine $"  {skillName} ← {Target.name target} (removed)"
                ItemRemoved
            | Sync.NotInstalled -> ItemNotInstalled
            | Sync.Skip reason ->
                Console.WriteLine $"  {skillName} ← {Target.name target} (skipped: {skipReasonLabel reason})"
                ItemSkipped
        with ex ->
            Console.Error.WriteLine $"  {skillName} ← {Target.name target} (failed: {ex.Message})"
            ItemFailed

/// Non-interactive unsync of a batch of skills from a batch of targets.
/// Validation completes before any entry is removed, and each (skill, target)
/// slot is decided once using ownership and safety checks.
let unsyncBatch (selection: UnsyncSelection) (targets: Target list) (dryRun: bool) : int =
    match load (configPath ()) with
    | Error msg ->
        Console.Error.WriteLine msg
        1
    | Ok cfg ->
        let targetsLabel = targets |> List.map Target.name |> String.concat ","
        let scanned = scanSources cfg

        let resolvedPairs =
            match selection with
            | AllSources ->
                scanned
                |> List.collect (fun (source, skills) -> skills |> List.map (fun s -> source, s))
                |> List.distinctBy (fun (_, s) -> s.SourcePath)
                |> Ok
            | BySources sourceNames -> resolveSources scanned sourceNames
            | ByNames rawNames -> resolveNames "unsync" "--from" scanned targetsLabel rawNames

        match resolvedPairs with
        | Error errors ->
            for line in errors do
                Console.Error.WriteLine line

            1
        | Ok pairs ->
            let skills = pairs |> List.map snd

            match validateSkillTargetPaths cfg targets skills with
            | _ :: _ as pathErrors ->
                for line in pathErrors do
                    Console.Error.WriteLine line

                1
            | [] when List.isEmpty pairs ->
                match selection with
                | BySources _ -> Console.WriteLine "No skills found in the specified source(s)."
                | _ -> Console.WriteLine "No skills found in any configured source."

                0
            | [] ->
                let grouped =
                    pairs
                    |> List.groupBy (fun (_, skill) -> skill.Name)
                    |> List.map (fun (skillName, entries) ->
                        let selectedPaths = entries |> List.map (fun (_, s) -> s.SourcePath) |> List.distinct
                        let selectedSources = entries |> List.map (fun (src, _) -> src.Name) |> Set.ofList

                        let otherOwners =
                            scanned
                            |> List.choose (fun (src, sourceSkills) ->
                                if not (Set.contains src.Name selectedSources)
                                   && sourceSkills |> List.exists (fun s -> s.Name = skillName) then
                                    Some src.Name
                                else
                                    None)

                        skillName, selectedPaths, otherOwners)

                let skillCount = List.length grouped
                let targetCount = List.length targets
                let prefix = if dryRun then "Dry run: unsyncing" else "Unsyncing"

                if skillCount = 1 && targetCount = 1 then
                    Console.WriteLine $"{prefix} 1 skill from {Target.name (List.head targets)}:"
                else
                    Console.WriteLine $"{prefix} {skillCount} skill(s) from {targetCount} target(s):"

                let results =
                    [ for skillName, selectedPaths, otherOwners in grouped do
                          for target in targets do
                              runOneUnsync cfg dryRun skillName selectedPaths otherOwners target ]

                let removed = results |> List.filter ((=) ItemRemoved) |> List.length
                let wouldRemove = results |> List.filter ((=) ItemWouldRemove) |> List.length
                let skipped = results |> List.filter ((=) ItemSkipped) |> List.length
                let notInstalled = results |> List.filter ((=) ItemNotInstalled) |> List.length
                let failed = results |> List.filter ((=) ItemFailed) |> List.length

                Console.WriteLine ""

                if dryRun then
                    Console.WriteLine $"Dry run: {wouldRemove} would remove, {skipped} skipped, {notInstalled} not installed, {failed} failed."
                else
                    Console.WriteLine $"Done: {removed} removed, {skipped} skipped, {notInstalled} not installed, {failed} failed."

                if failed = 0 then 0 else 1

let private isInteractiveTerminal () =
    AnsiConsole.Profile.Capabilities.Interactive
    && not Console.IsInputRedirected
    && not Console.IsOutputRedirected

let private pickerGlyph unicode ascii =
    if AnsiConsole.Profile.Capabilities.Unicode then unicode else ascii

let private syncPickerView (rows: SyncPicker.PickerRow list) (state: SyncPicker.PickerState) : IRenderable =
    let filtered = SyncPicker.filtered rows state
    let pageSize = 15
    let start = max 0 (min state.Cursor (max 0 (List.length filtered - pageSize)))
    let visible = filtered |> List.skip start |> List.truncate pageSize
    let pointer = pickerGlyph "❯" ">"
    let up = pickerGlyph "▲" "^"
    let down = pickerGlyph "▼" "v"
    let navigation = pickerGlyph "↑↓" "up/dn"
    let dot = pickerGlyph "·" "-"
    let selectedCount = Set.count state.Selected
    let selectedLabel = if selectedCount > 0 then $"[green]{selectedCount} selected[/]" else "[grey]0 selected[/]"
    let counts = $"{selectedLabel} [grey]{dot} {List.length filtered}/{List.length rows}[/]"

    let filterLine =
        if String.IsNullOrEmpty state.Query then
            Markup($"[green]{pointer}[/] [grey]Filter[/]  [grey italic]type to filter[/]   {counts}")
        else
            Markup($"[green]{pointer}[/] [grey]Filter[/]  [bold]{Markup.Escape state.Query}[/]   [grey](ctrl-u clear)[/]   {counts}")

    let rowLines =
        let mutable previousSource: string option = None

        [ if start > 0 then yield Markup($"[grey]  {up} {start} more[/]") :> IRenderable

          for index, pickerRow in visible |> List.indexed do
              // Browsing needs the same source orientation as the old picker.
              // Filtering stays flat, where repeated headers would add noise.
              if String.IsNullOrEmpty state.Query && previousSource <> Some pickerRow.Row.Source then
                  let source = Markup.Escape pickerRow.Row.Source
                  let path = Markup.Escape pickerRow.SourcePath
                  yield Markup($"[grey]  {source}  ({path})[/]") :> IRenderable

              previousSource <- Some pickerRow.Row.Source
              let selected = Set.contains pickerRow.Key state.Selected
              // Markup sees square brackets as style delimiters, so render the
              // checkbox literals with escaped brackets.
              let checkbox = if selected then "[fuchsia][[x]][/]" else "[grey][[ ]][/]"
              let current = start + index = state.Cursor
              let prefix = if current then $"[cyan]{pointer}[/]" else " "
              let name = Markup.Escape pickerRow.Row.Name
              let source = Markup.Escape pickerRow.Row.Source
              yield Markup($"{prefix} {checkbox} {name}  [grey]{source}[/]") :> IRenderable

          let remaining = List.length filtered - start - List.length visible
          if remaining > 0 then yield Markup($"[grey]  {down} {remaining} more[/]") :> IRenderable ]

    let body =
        if List.isEmpty filtered then
            [ Markup($"[yellow]No skills match \"{Markup.Escape state.Query}\"[/]") :> IRenderable ]
        else
            rowLines

    let footer =
        Markup($"[grey]{navigation} move {dot} space toggle {dot} ctrl-a all {dot} ctrl-u clear {dot} enter continue {dot} esc cancel[/]")

    let frame =
        [ Markup("[bold]Select skills to sync[/]") :> IRenderable
          Text("") :> IRenderable
          filterLine :> IRenderable
          Text("") :> IRenderable ]
        @ body
        @ [ Text("") :> IRenderable
            footer :> IRenderable ]

    Rows(Array.ofList frame)

let private pickerAction (key: ConsoleKeyInfo) =
    match key.Key with
    | ConsoleKey.Escape -> Some SyncPicker.Cancel
    | ConsoleKey.C when key.Modifiers.HasFlag ConsoleModifiers.Control -> Some SyncPicker.Cancel
    | ConsoleKey.Enter -> Some SyncPicker.Confirm
    | ConsoleKey.UpArrow -> Some(SyncPicker.Move -1)
    | ConsoleKey.DownArrow -> Some(SyncPicker.Move 1)
    | ConsoleKey.Backspace -> Some SyncPicker.Backspace
    | ConsoleKey.U when key.Modifiers.HasFlag ConsoleModifiers.Control -> Some SyncPicker.ClearQuery
    | ConsoleKey.Spacebar -> Some SyncPicker.ToggleCurrent
    | ConsoleKey.A when key.Modifiers.HasFlag ConsoleModifiers.Control -> Some SyncPicker.ToggleAllFiltered
    | _ when not (Char.IsControl key.KeyChar) -> Some(SyncPicker.AddCharacter key.KeyChar)
    | _ -> None

let private pickSyncSkills (rows: SyncPicker.PickerRow list) selected =
    let originalTreatControlCAsInput = Console.TreatControlCAsInput
    let mutable state = SyncPicker.initial selected
    let mutable result: Set<string> option = None

    try
        Console.TreatControlCAsInput <- true

        AnsiConsole.Live(syncPickerView rows state).Start(fun context ->
            // Live does not paint its initial target until it is refreshed.
            context.Refresh()
            let mutable running = true

            while running do
                match Console.ReadKey(true) |> pickerAction with
                | None -> ()
                | Some action ->
                    match SyncPicker.reduce rows action state with
                    | SyncPicker.Continue next ->
                        state <- next
                        context.UpdateTarget(syncPickerView rows state)
                        context.Refresh()
                    | SyncPicker.Confirmed selected ->
                        result <- Some selected
                        running <- false
                    | SyncPicker.Cancelled -> running <- false)

        result
    finally
        Console.TreatControlCAsInput <- originalTreatControlCAsInput
        Console.CursorVisible <- true

type private TargetPickerOutcome =
    | TargetsConfirmed of string list
    | BackToSkills
    | TargetsCancelled

let private targetNames = Target.all |> List.map Target.name

let private syncTargetView cursor selected : IRenderable =
    let pointer = pickerGlyph "❯" ">"
    let navigation = pickerGlyph "↑↓" "up/dn"
    let dot = pickerGlyph "·" "-"

    let rows =
        [ for index, target in targetNames |> List.indexed do
              let checkbox = if Set.contains target selected then "[fuchsia][[x]][/]" else "[grey][[ ]][/]"
              let prefix = if index = cursor then $"[cyan]{pointer}[/]" else " "
              yield Markup($"{prefix} {checkbox} {target}") :> IRenderable ]

    let frame =
        [ Markup("[bold]Sync to which targets?[/]") :> IRenderable
          Text("") :> IRenderable ]
        @ rows
        @ [ Text("") :> IRenderable
            Markup($"[grey]{navigation} move {dot} space toggle {dot} enter continue {dot} esc back[/]") :> IRenderable ]

    Rows(Array.ofList frame)

let private pickSyncTargets () =
    let originalTreatControlCAsInput = Console.TreatControlCAsInput
    let mutable cursor = 0
    let mutable selected = Set.empty
    let mutable result: TargetPickerOutcome option = None

    try
        Console.TreatControlCAsInput <- true

        AnsiConsole.Live(syncTargetView cursor selected).Start(fun context ->
            context.Refresh()
            let mutable running = true

            while running do
                let key = Console.ReadKey(true)

                match key.Key with
                | ConsoleKey.Escape ->
                    result <- Some BackToSkills
                    running <- false
                | ConsoleKey.C when key.Modifiers.HasFlag ConsoleModifiers.Control ->
                    result <- Some TargetsCancelled
                    running <- false
                | ConsoleKey.Enter ->
                    result <- Some(TargetsConfirmed(targetNames |> List.filter (fun target -> Set.contains target selected)))
                    running <- false
                | ConsoleKey.UpArrow -> cursor <- max 0 (cursor - 1)
                | ConsoleKey.DownArrow -> cursor <- min (List.length targetNames - 1) (cursor + 1)
                | ConsoleKey.Spacebar ->
                    let target = targetNames.[cursor]
                    selected <- if Set.contains target selected then Set.remove target selected else Set.add target selected
                | _ -> ()

                if running then
                    context.UpdateTarget(syncTargetView cursor selected)
                    context.Refresh())

        result |> Option.defaultValue TargetsCancelled
    finally
        Console.TreatControlCAsInput <- originalTreatControlCAsInput
        Console.CursorVisible <- true

let syncInteractive () : int =
    // Spectre throws if a selection prompt is shown without a TTY, so fail with
    // a usable message instead.
    if not (isInteractiveTerminal ()) then
        let allTargets = String.concat "," targetNames
        eprintfn "sklz sync requires an interactive terminal."
        eprintfn $"Use the non-interactive form: sklz sync <name>... --to {allTargets}"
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
                let pickerRows =
                    inventories
                    |> List.collect (fun inv ->
                        inv.Items
                        |> List.map (fun item ->
                            let pickerRow: SyncPicker.PickerRow =
                                { Key = key inv.Source.Name item
                                  SourcePath = inv.Source.Path
                                  Row = ListModel.ofItem inv.Source.Name item }

                            pickerRow))

                let rec chooseSkills selectedKeys =
                    match pickSyncSkills pickerRows (Set.ofList selectedKeys) with
                    | None -> 0
                    | Some selected when Set.isEmpty selected ->
                        printfn "No skills selected. Nothing to do."
                        0
                    | Some selected -> chooseTargets (Set.toList selected)

                and chooseTargets chosenKeys =
                    match pickSyncTargets () with
                    | BackToSkills -> chooseSkills chosenKeys
                    | TargetsCancelled -> 0
                    | TargetsConfirmed chosenTargetNames ->
                        let chosenTargets = chosenTargetNames |> List.choose Target.tryParse

                        if List.isEmpty chosenTargets then
                            printfn "No targets selected. Nothing to do."
                            0
                        else
                            let chosenSkills =
                                chosenKeys
                                |> List.choose (fun k -> Map.tryFind k byKey |> Option.map (fun item -> item.Skill))

                            match validateSkillTargetPaths cfg chosenTargets chosenSkills with
                            | _ :: _ as pathErrors ->
                                for line in pathErrors do
                                    eprintfn $"{line}"

                                1
                            | [] ->
                                printfn ""

                                let skillCount = List.length chosenSkills
                                let targetCount = List.length chosenTargets
                                printfn $"Syncing {skillCount} skill(s) to {targetCount} target(s):"

                                // runOneSync now reports an outcome for batch summaries;
                                // the interactive path prints per-skill lines as it goes.
                                for skill in chosenSkills do
                                    for target in chosenTargets do
                                        runOneSync cfg skill target |> ignore

                                0

                chooseSkills []
