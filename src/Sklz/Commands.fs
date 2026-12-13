module Sklz.Commands

open System
open System.IO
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

type private IndexedSkill =
    { SourceId: int
      Source: SkillSource
      SkillName: string
      SourcePath: string
      IsStale: bool }

let private scanSources (cfg: AppConfig) : (int * SkillSource * Skill list) list =
    cfg.Sources
    |> List.indexed
    |> List.map (fun (idx, s) ->
        let normalizedSource = { s with Path = Sync.normalizeConfiguredPath s.Path }
        idx, normalizedSource, Scanner.scan normalizedSource.Path)

/// Turn one raw (possibly qualified) name into matching skill entries, or into
/// the lines explaining why it can't be resolved. Live scanned skills are
/// checked before stale dangling-link discoveries so moving a skill folder
/// never causes false source ambiguity.
let private resolveName
    (command: string)
    (targetFlag: string)
    (allSources: (int * SkillSource) list)
    (entries: IndexedSkill list)
    (targetsLabel: string)
    (raw: string)
    : Result<IndexedSkill list, string list> =
    let sourceName, skillName = splitQualified raw

    let attachMatchingStale (liveMatches: IndexedSkill list) =
        let liveSourceIds = liveMatches |> List.map (fun e -> e.SourceId) |> Set.ofList

        let matchingStale =
            entries
            |> List.filter (fun e ->
                e.IsStale
                && e.SkillName = skillName
                && Set.contains e.SourceId liveSourceIds)

        liveMatches @ matchingStale

    match sourceName with
    | Some name ->
        let matchingSources = allSources |> List.filter (fun (_, s) -> s.Name = name)

        match matchingSources with
        | [] ->
            let known =
                allSources
                |> List.map (fun (_, s) -> s.Name)
                |> List.distinct
                |> String.concat ", "

            Error [ $"No source named '{name}' in config. Known sources: {known}" ]
        | sources ->
            let matchingIds = sources |> List.map fst |> Set.ofList

            let liveCandidates =
                entries
                |> List.filter (fun e -> not e.IsStale && Set.contains e.SourceId matchingIds && e.SkillName = skillName)

            let staleCandidates =
                entries
                |> List.filter (fun e -> e.IsStale && Set.contains e.SourceId matchingIds && e.SkillName = skillName)

            let primary = if not (List.isEmpty liveCandidates) then liveCandidates else staleCandidates

            let distinctSourceIds = primary |> List.map (fun e -> e.SourceId) |> List.distinct

            let distinctPaths =
                primary
                |> List.map (fun e -> Sync.resolveRealPath e.SourcePath)
                |> List.distinct

            match primary with
            | [] ->
                let paths = sources |> List.map (fun (_, s) -> s.Path) |> String.concat ", "
                Error [ $"No skill named '{skillName}' under {name} ({paths})." ]
            | _ when List.length distinctPaths > 1 ->
                if List.length distinctSourceIds > 1 then
                    Error
                        [ $"Skill name '{name}/{skillName}' is ambiguous because multiple configured sources share the name '{name}':"
                          for c in primary |> List.distinctBy (fun e -> e.SourceId) do
                              $"  {c.Source.Name} ({c.Source.Path})" ]
                else
                    Error
                        [ $"Skill name '{name}/{skillName}' is ambiguous across multiple directories in source '{name}':"
                          for c in primary |> List.distinctBy (fun e -> Sync.resolveRealPath e.SourcePath) do
                              $"  {c.SourcePath}" ]
            | _ ->
                if not (List.isEmpty liveCandidates) then
                    Ok(attachMatchingStale liveCandidates)
                else
                    Ok staleCandidates
    | None ->
        let liveCandidates =
            entries |> List.filter (fun e -> not e.IsStale && e.SkillName = skillName)

        let staleCandidates =
            entries |> List.filter (fun e -> e.IsStale && e.SkillName = skillName)

        let primary = if not (List.isEmpty liveCandidates) then liveCandidates else staleCandidates

        let distinctSourceIds = primary |> List.map (fun e -> e.SourceId) |> List.distinct

        let distinctPaths =
            primary
            |> List.map (fun e -> Sync.resolveRealPath e.SourcePath)
            |> List.distinct

        match primary with
        | [] -> Error [ $"No skill named '{skillName}' in any configured source." ]
        | _ when List.length distinctPaths = 1 ->
            if not (List.isEmpty liveCandidates) then
                Ok(attachMatchingStale liveCandidates)
            else
                Ok staleCandidates
        | many when List.length distinctSourceIds = 1 ->
            let sourceName = (List.head many).Source.Name

            Error
                [ $"Skill name '{skillName}' is ambiguous across multiple directories in source '{sourceName}':"
                  for entry in many |> List.distinctBy (fun e -> Sync.resolveRealPath e.SourcePath) do
                      $"  {entry.SourcePath}" ]
        | many ->
            let distinctBySource = many |> List.distinctBy (fun e -> e.SourceId)
            let distinctSourceNames = distinctBySource |> List.map (fun e -> e.Source.Name) |> List.distinct

            if List.length distinctSourceNames = 1 then
                let sharedName = List.head distinctSourceNames

                Error
                    [ $"Skill name '{skillName}' is ambiguous because multiple configured sources share the name '{sharedName}':"
                      for entry in distinctBySource do
                          $"  {entry.Source.Name} ({entry.Source.Path})"
                      $"Rename the conflicting [sources.{sharedName}] section in config so each source has a unique name." ]
            else
                let first = List.head distinctBySource

                Error
                    [ $"Skill name '{skillName}' is ambiguous across sources:"
                      for entry in distinctBySource do
                          $"  {entry.Source.Name}/{skillName}"
                      $"Re-run with the qualified form, e.g. `sklz {command} {first.Source.Name}/{skillName} {targetFlag} {targetsLabel}`." ]

let private resolveNames
    (command: string)
    (targetFlag: string)
    (allSources: (int * SkillSource) list)
    (entries: IndexedSkill list)
    (targetsLabel: string)
    (rawNames: string list)
    : Result<IndexedSkill list, string list> =
    let resolved =
        rawNames
        |> List.map (resolveName command targetFlag allSources entries targetsLabel)

    match resolved |> List.collect (function Error lines -> lines | Ok _ -> []) with
    | _ :: _ as errors -> Error errors
    | [] ->
        resolved
        |> List.collect (function Ok items -> items | Error _ -> [])
        |> List.distinctBy (fun e -> e.SourceId, e.SkillName, e.SourcePath, e.IsStale)
        |> Ok

let private resolveSources
    (allSources: (int * SkillSource) list)
    (entries: IndexedSkill list)
    (sourceNames: string list)
    : Result<IndexedSkill list, string list> =
    let known =
        allSources
        |> List.map (fun (_, s) -> s.Name)
        |> List.distinct
        |> String.concat ", "

    let resolved =
        sourceNames
        |> List.distinct
        |> List.map (fun name ->
            let matchingSources = allSources |> List.filter (fun (_, s) -> s.Name = name)

            match matchingSources with
            | [] -> Error [ $"No source named '{name}' in config. Known sources: {known}" ]
            | sources ->
                let matchingIds = sources |> List.map fst |> Set.ofList
                Ok(entries |> List.filter (fun e -> Set.contains e.SourceId matchingIds)))

    match resolved |> List.collect (function Error lines -> lines | Ok _ -> []) with
    | _ :: _ as errors -> Error errors
    | [] ->
        resolved
        |> List.collect (function Ok items -> items | Error _ -> [])
        |> List.distinctBy (fun e -> e.SourceId, e.SkillName, e.SourcePath, e.IsStale)
        |> Ok

let private validateSkillNameTargetPaths (cfg: AppConfig) (targets: Target list) (skillNames: string list) : string list =
    [ for skillName in skillNames |> List.distinct do
          for target in targets do
              match Sync.tryTargetPath (Sync.targetRoot cfg target) skillName with
              | Ok _ -> ()
              | Error msg -> yield msg ]
    |> List.distinct

let private validateSkillTargetPaths (cfg: AppConfig) (targets: Target list) (skills: Skill list) : string list =
    skills |> List.map (fun s -> s.Name) |> validateSkillNameTargetPaths cfg targets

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
        let allSources = scanned |> List.map (fun (id, src, _) -> id, src)

        let indexedEntries =
            scanned
            |> List.collect (fun (id, src, skills) ->
                skills
                |> List.map (fun s ->
                    { SourceId = id
                      Source = src
                      SkillName = s.Name
                      SourcePath = s.SourcePath
                      IsStale = false }))

        let skillsByKey =
            scanned
            |> List.collect (fun (id, _, skills) -> skills |> List.map (fun s -> (id, s.SourcePath), s))
            |> Map.ofList

        let resolvedEntries =
            if useAll then
                Ok indexedEntries
            else
                resolveNames "sync" "--to" allSources indexedEntries targetsLabel rawNames

        match resolvedEntries with
        | Error errors ->
            for line in errors do
                eprintfn $"{line}"

            1
        | Ok entries ->
            let skills =
                entries
                |> List.choose (fun e -> Map.tryFind (e.SourceId, e.SourcePath) skillsByKey)
                |> List.distinctBy (fun s -> s.SourcePath)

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

type private PlannedUnsync =
    | PlannedRemove of skillName: string * target: Target * targetPath: string * decision: Sync.UnsyncDecision
    | PlannedSkip of skillName: string * target: Target * reason: Sync.SkipReason
    | PlannedNotInstalled
    | PlannedFailed of skillName: string * target: Target * error: string

let private skipReasonLabel =
    function
    | Sync.LinkedElsewhere target -> $"linked to {target}"
    | Sync.AmbiguousCopy others ->
        let joined = String.concat ", " others
        $"copy, also in {joined}"
    | Sync.CopyNotOwnedBySelectedSource -> "copy, no live skill in selected source"
    | Sync.IsSourceDirectory -> "is a configured source directory"
    | Sync.NotASkillDir -> "not a skill directory"
    | Sync.NotADirectory -> "not a directory"

let private checkSourcesAndTargetsAccess
    (cfg: AppConfig)
    (targets: Target list)
    : string list =
    let sourceErrors =
        cfg.Sources
        |> List.collect (fun src ->
            let normalizedRoot = Sync.normalizeConfiguredPath src.Path

            match Sync.checkDirectoryAccess normalizedRoot with
            | Error msg -> [ $"Failed to inspect source '{src.Name}' ({src.Path}): {msg}" ]
            | Ok false -> []
            | Ok true ->
                try
                    Directory.GetDirectories(normalizedRoot)
                    |> Array.toList
                    |> List.choose (fun childDir ->
                        match Sync.checkDirectoryAccess childDir with
                        | Ok _ -> None
                        | Error msg ->
                            Some $"Failed to inspect source '{src.Name}' subdirectory ({childDir}): {msg}")
                with ex ->
                    [ $"Failed to inspect source '{src.Name}' ({src.Path}): {ex.Message}" ])

    let targetErrors =
        targets
        |> List.choose (fun target ->
            let parent = Sync.targetRoot cfg target

            match Sync.checkDirectoryAccess parent with
            | Ok _ -> None
            | Error msg -> Some $"Failed to inspect target '{Target.name target}' ({parent}): {msg}")

    (sourceErrors @ targetErrors) |> List.distinct

let private discoverStaleEntries
    (cfg: AppConfig)
    (allSources: (int * SkillSource) list)
    (targets: Target list)
    : Result<IndexedSkill list, string list> =
    let results =
        [ for target in targets do
              let parent = Sync.normalizeConfiguredPath (Sync.targetRoot cfg target)

              for id, source in allSources do
                  try
                      match Sync.discoverStaleLinks parent source.Path with
                      | Error errs -> yield Error errs
                      | Ok links ->
                          let found =
                              links
                              |> List.map (fun link ->
                                  { SourceId = id
                                    Source = source
                                    SkillName = link.SkillName
                                    SourcePath = link.ResolvedTarget
                                    IsStale = true })

                          yield Ok found
                  with ex ->
                      yield Error [ $"Failed to inspect target '{Target.name target}' ({parent}): {ex.Message}" ] ]

    match results |> List.collect (function Error errs -> errs | Ok _ -> []) with
    | _ :: _ as errors -> Error(List.distinct errors)
    | [] ->
        results
        |> List.collect (function Ok items -> items | Error _ -> [])
        |> List.distinctBy (fun e -> e.SourceId, e.SkillName, e.SourcePath)
        |> Ok

type private TargetOwnershipContext =
    { DirIndex: Sync.TargetDirIndex
      OwnersBySlot: Map<string, (int * string * string) list>
      SelectedLiveBySlot: Map<string, Set<int * string>> }

let private buildTargetOwnershipContexts
    (cfg: AppConfig)
    (targets: Target list)
    (scanned: (int * SkillSource * Skill list) list)
    (selectedEntries: IndexedSkill list)
    : Map<Target, TargetOwnershipContext> =
    let liveSkills =
        scanned
        |> List.collect (fun (id, src, skills) ->
            skills
            |> List.map (fun s -> id, src.Name, s.Name, Sync.resolveRealPath s.SourcePath))

    let selectedLive =
        selectedEntries
        |> List.filter (fun e -> not e.IsStale)
        |> List.map (fun e -> e.SourceId, e.SkillName, Sync.resolveRealPath e.SourcePath)

    targets
    |> List.map (fun target ->
        let parent = Sync.normalizeConfiguredPath (Sync.targetRoot cfg target)
        let dirIndex = Sync.buildTargetDirIndex parent

        let ownersBySlot =
            liveSkills
            |> List.choose (fun (id, srcName, skillName, realSrcPath) ->
                match Sync.tryTargetPath parent skillName with
                | Ok _ -> Some(Sync.indexedSlotKey dirIndex skillName, (id, srcName, realSrcPath))
                | Error _ -> None)
            |> List.groupBy fst
            |> List.map (fun (slot, items) -> slot, items |> List.map snd)
            |> Map.ofList

        let selectedLiveBySlot =
            selectedLive
            |> List.choose (fun (id, skillName, realSrcPath) ->
                match Sync.tryTargetPath parent skillName with
                | Ok _ -> Some(Sync.indexedSlotKey dirIndex skillName, (id, realSrcPath))
                | Error _ -> None)
            |> List.groupBy fst
            |> List.map (fun (slot, items) -> slot, items |> List.map snd |> Set.ofList)
            |> Map.ofList

        target,
        { DirIndex = dirIndex
          OwnersBySlot = ownersBySlot
          SelectedLiveBySlot = selectedLiveBySlot })
    |> Map.ofList

let private otherOwnersForSlot (ctx: TargetOwnershipContext) (slotKey: string) : string list =
    let allOwners = Map.tryFind slotKey ctx.OwnersBySlot |> Option.defaultValue []
    let selectedAtSlot = Map.tryFind slotKey ctx.SelectedLiveBySlot |> Option.defaultValue Set.empty
    let selectedRealPathsAtSlot = selectedAtSlot |> Set.map snd

    allOwners
    |> List.choose (fun (id, srcName, realSrcPath) ->
        if Set.contains (id, realSrcPath) selectedAtSlot
           || Set.contains realSrcPath selectedRealPathsAtSlot then
            None
        else
            Some srcName)
    |> List.distinct

let private planOneUnsync
    (targetContexts: Map<Target, TargetOwnershipContext>)
    (protection: Sync.SourceProtectionIndex)
    (plannedSlots: Set<string>)
    (skillName: string)
    (selectedSources: (string * string) list)
    (allowCopyRemoval: bool)
    (target: Target)
    : PlannedUnsync * Set<string> =
    let ctx = Map.find target targetContexts
    let parent = ctx.DirIndex.Parent

    match Sync.tryTargetPath parent skillName with
    | Error msg -> PlannedFailed(skillName, target, msg), plannedSlots
    | Ok targetPath ->
        try
            let slotKey = Sync.indexedSlotKey ctx.DirIndex skillName

            if Set.contains slotKey plannedSlots then
                PlannedNotInstalled, plannedSlots
            else
                let actualPathOpt, entry = Sync.inspectIndexed ctx.DirIndex skillName
                let actualPath = actualPathOpt |> Option.defaultValue targetPath

                let otherOwners =
                    match entry with
                    | Sync.RealDir true -> otherOwnersForSlot ctx slotKey
                    | _ -> []

                let decision =
                    Sync.decideWithContext
                        parent
                        actualPath
                        slotKey
                        protection
                        selectedSources
                        allowCopyRemoval
                        otherOwners
                        entry

                match decision with
                | Sync.Remove _ ->
                    PlannedRemove(skillName, target, actualPath, decision), Set.add slotKey plannedSlots
                | Sync.NotInstalled -> PlannedNotInstalled, plannedSlots
                | Sync.Skip reason -> PlannedSkip(skillName, target, reason), plannedSlots
        with ex ->
            PlannedFailed(skillName, target, ex.Message), plannedSlots

let private executePlan (dryRun: bool) (plan: PlannedUnsync list) : UnsyncItemOutcome list =
    if dryRun then
        plan
        |> List.map (function
            | PlannedNotInstalled -> ItemNotInstalled
            | PlannedSkip(skillName, target, reason) ->
                Console.WriteLine $"  {skillName} ← {Target.name target} (skipped: {skipReasonLabel reason})"
                ItemSkipped
            | PlannedFailed(skillName, target, err) ->
                Console.Error.WriteLine $"  {skillName} ← {Target.name target} (failed: {err})"
                ItemFailed
            | PlannedRemove(skillName, target, _, _) ->
                Console.WriteLine $"  {skillName} ← {Target.name target} (would remove)"
                ItemWouldRemove)
    else
        // Execute removals deepest-path-first so nested targets (e.g. a target
        // root inside another target's skill directory) remove inner entries
        // before outer recursive directory deletions.
        let indexed = plan |> List.indexed

        let removalResults =
            indexed
            |> List.choose (fun (idx, item) ->
                match item with
                | PlannedRemove(_, _, actualPath, decision) ->
                    let depthKey = (Sync.resolveRealPath actualPath).Length
                    Some(idx, depthKey, actualPath, decision)
                | _ -> None)
            |> List.sortByDescending (fun (_, depthKey, _, _) -> depthKey)
            |> List.map (fun (idx, _, actualPath, decision) ->
                let result =
                    try
                        Sync.applyExact actualPath decision
                    with ex ->
                        Error ex.Message

                idx, result)
            |> Map.ofList

        indexed
        |> List.map (fun (idx, item) ->
            match item with
            | PlannedNotInstalled -> ItemNotInstalled
            | PlannedSkip(skillName, target, reason) ->
                Console.WriteLine $"  {skillName} ← {Target.name target} (skipped: {skipReasonLabel reason})"
                ItemSkipped
            | PlannedFailed(skillName, target, err) ->
                Console.Error.WriteLine $"  {skillName} ← {Target.name target} (failed: {err})"
                ItemFailed
            | PlannedRemove(skillName, target, _, _) ->
                match Map.find idx removalResults with
                | Ok() ->
                    Console.WriteLine $"  {skillName} ← {Target.name target} (removed)"
                    ItemRemoved
                | Error msg ->
                    Console.Error.WriteLine $"  {skillName} ← {Target.name target} (failed: {msg})"
                    ItemFailed)

/// Non-interactive unsync of a batch of skills from a batch of targets.
/// Validation and ownership planning complete before any entry is removed, so
/// chained symlinks, nested targets, shared targets, and dry runs stay consistent.
let unsyncBatch (selection: UnsyncSelection) (targets: Target list) (dryRun: bool) : int =
    match load (configPath ()) with
    | Error msg ->
        Console.Error.WriteLine msg
        1
    | Ok cfg ->
        match checkSourcesAndTargetsAccess cfg targets with
        | _ :: _ as accessErrors ->
            for line in accessErrors do
                Console.Error.WriteLine line

            1
        | [] ->
            let targetsLabel = targets |> List.map Target.name |> String.concat ","
            let scanned = scanSources cfg
            let allSources = scanned |> List.map (fun (id, src, _) -> id, src)

            let configuredSourceRoots = allSources |> List.map (fun (_, s) -> s.Path)

            let scannedSkillPaths =
                scanned |> List.collect (fun (_, _, skills) -> skills |> List.map (fun s -> s.SourcePath))

            let protection = Sync.buildSourceProtectionIndex configuredSourceRoots scannedSkillPaths

            let scannedEntries =
                scanned
                |> List.collect (fun (id, src, skills) ->
                    skills
                    |> List.map (fun s ->
                        { SourceId = id
                          Source = src
                          SkillName = s.Name
                          SourcePath = s.SourcePath
                          IsStale = false }))

            match discoverStaleEntries cfg allSources targets with
            | Error discoveryErrors ->
                for line in discoveryErrors do
                    Console.Error.WriteLine line

                1
            | Ok staleEntries ->
                let allEntries =
                    scannedEntries @ staleEntries
                    |> List.distinctBy (fun e -> e.SourceId, e.SkillName, Sync.resolveRealPath e.SourcePath, e.IsStale)

                let resolvedEntries =
                    match selection with
                    | AllSources -> Ok allEntries
                    | BySources sourceNames -> resolveSources allSources allEntries sourceNames
                    | ByNames rawNames -> resolveNames "unsync" "--from" allSources allEntries targetsLabel rawNames

                match resolvedEntries with
                | Error errors ->
                    for line in errors do
                        Console.Error.WriteLine line

                    1
                | Ok entries ->
                    let skillNames = entries |> List.map (fun e -> e.SkillName)

                    match validateSkillNameTargetPaths cfg targets skillNames with
                    | _ :: _ as pathErrors ->
                        for line in pathErrors do
                            Console.Error.WriteLine line

                        1
                    | [] when List.isEmpty entries ->
                        match selection with
                        | BySources _ -> Console.WriteLine "No skills found in the specified source(s)."
                        | _ -> Console.WriteLine "No skills found in any configured source."

                        0
                    | [] ->
                        let targetContexts = buildTargetOwnershipContexts cfg targets scanned entries

                        let grouped =
                            entries
                            |> List.groupBy (fun e -> e.SkillName)
                            |> List.map (fun (skillName, groupEntries) ->
                                let selectedSources =
                                    groupEntries
                                    |> List.map (fun e -> e.SourcePath)
                                    |> List.distinct
                                    |> List.map (fun p -> Sync.fastEntrySlotKey p, Sync.resolveRealPath p)

                                let allowCopyRemoval =
                                    groupEntries |> List.exists (fun e -> not e.IsStale)

                                skillName, selectedSources, allowCopyRemoval)

                        let skillCount = List.length grouped
                        let targetCount = List.length targets
                        let prefix = if dryRun then "Dry run: unsyncing" else "Unsyncing"

                        if skillCount = 1 && targetCount = 1 then
                            Console.WriteLine $"{prefix} 1 skill from {Target.name (List.head targets)}:"
                        else
                            Console.WriteLine $"{prefix} {skillCount} skill(s) from {targetCount} target(s):"

                        let operations =
                            [ for skillName, selectedSources, allowCopyRemoval in grouped do
                                  for target in targets do
                                      skillName, selectedSources, allowCopyRemoval, target ]

                        let revPlan, _ =
                            operations
                            |> List.fold
                                (fun (acc, planned) (skillName, selectedSources, allowCopyRemoval, target) ->
                                    let item, nextPlanned =
                                        planOneUnsync
                                            targetContexts
                                            protection
                                            planned
                                            skillName
                                            selectedSources
                                            allowCopyRemoval
                                            target

                                    item :: acc, nextPlanned)
                                ([], Set.empty)

                        let results = revPlan |> List.rev |> executePlan dryRun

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
