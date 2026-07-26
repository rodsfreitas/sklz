module Sklz.Program

open System
open System.Reflection
open Sklz.Commands
open Sklz.Domain

let private informationalVersion () =
    let assembly = Assembly.GetExecutingAssembly()

    match assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
    | null ->
        match assembly.GetName().Version with
        | null -> "unknown"
        | version -> version.ToString()
    | attribute when String.IsNullOrWhiteSpace attribute.InformationalVersion -> "unknown"
    | attribute -> attribute.InformationalVersion

let private printVersion () =
    printfn $"sklz {informationalVersion ()}"

let private usage () =
    printfn "sklz — sync local AI skills across CLI tools"
    printfn ""
    printfn "Usage:"
    printfn "  sklz init                          Create ~/.skill-sync/config.toml with defaults"
    printfn "  sklz list                          List source skills and their install status"
    printfn "  sklz list --json                   Same, as a JSON array on stdout (untruncated)"
    printfn "  sklz sync                          Interactively pick skills + targets (needs a TTY)"
    printfn "  sklz sync <name>... --to <targets> Copy the named skills into the named targets"
    printfn "                                     <targets> is claude, codex, or claude,codex"
    printfn "                                     (qualify as <source>/<name> if the name is ambiguous)"
    printfn "  sklz sync --all --to <targets>     Copy every skill from every source"
    printfn "  sklz --version, -v                 Show the installed version"
    printfn "  sklz help                          Show this help"
    printfn ""
    printfn "Examples:"
    printfn "  sklz sync pp --to claude,codex           one skill into both targets"
    printfn "  sklz sync pp iterate commit --to claude  several skills at once"
    printfn "  sklz sync obsidian/pp --to claude        a name that exists in two sources"
    printfn "  sklz sync --all --to claude              every skill, every source"
    printfn ""
    printfn "Scripting:"
    printfn "  Every form except bare `sklz sync` is non-interactive; prefer those in"
    printfn "  scripts and agents, and use `sklz list --json` to inspect state."
    printfn "  A batch is validated before anything is copied, so an unknown skill, an"
    printfn "  ambiguous name or a bad target aborts with nothing written — fix the"
    printfn "  reported names and re-run; a failed batch leaves no partial state."
    printfn "  Exit code is 0 on success, 1 on any error or failed copy."
    printfn "  SKLZ_CONFIG=<path> reads config from somewhere other than the default."

let private unknown (argv: string list) =
    let cmd = String.concat " " argv
    eprintfn $"Unknown command: {cmd}"
    usage ()
    1

/// An argument a subcommand doesn't recognise: reported against that subcommand
/// rather than swallowed into a misleading "Unknown command: list --json".
let private unknownArg (command: string) (arg: string) =
    if arg.StartsWith "-" then
        eprintfn $"Unknown flag for '{command}': {arg}"
    else
        eprintfn $"Unknown argument for '{command}': {arg}"

    usage ()
    1

let private parseListArgs (args: string list) : Result<ListOptions, string> =
    let rec go opts rest =
        match rest with
        | [] -> Ok opts
        | "--json" :: tail -> go { opts with Json = true } tail
        | arg :: _ -> Error arg

    go ListOptions.defaults args

type private SyncArgs =
    { Names: string list
      All: bool
      /// Raw `--to` values, still to be split on commas and parsed.
      Targets: string list }

let private noSyncArgs = { Names = []; All = false; Targets = [] }

let rec private parseSyncArgs (acc: SyncArgs) (args: string list) : Result<SyncArgs, string> =
    match args with
    | [] -> Ok acc
    | "--all" :: rest -> parseSyncArgs { acc with All = true } rest
    | "--to" :: value :: rest -> parseSyncArgs { acc with Targets = acc.Targets @ [ value ] } rest
    | [ "--to" ] -> Error "Missing value for --to (expected 'claude' or 'codex')."
    | arg :: rest when arg.StartsWith "--to=" ->
        parseSyncArgs { acc with Targets = acc.Targets @ [ arg.Substring 5 ] } rest
    | arg :: _ when arg.StartsWith "-" -> Error $"Unknown option: {arg}"
    | name :: rest -> parseSyncArgs { acc with Names = acc.Names @ [ name ] } rest

let private sync (args: string list) =
    match parseSyncArgs noSyncArgs args with
    | Error msg ->
        eprintfn $"{msg}"
        1
    | Ok parsed when parsed.Names.IsEmpty && not parsed.All && parsed.Targets.IsEmpty -> syncInteractive ()
    | Ok parsed ->
        let rawTargets =
            parsed.Targets
            |> List.collect (fun s -> s.Split(',') |> Array.toList)
            |> List.map (fun s -> s.Trim())
            |> List.filter (fun s -> s <> "")

        let badTargets = rawTargets |> List.filter (Target.tryParse >> Option.isNone)

        if parsed.All && not parsed.Names.IsEmpty then
            eprintfn "--all cannot be combined with skill names."
            1
        elif not badTargets.IsEmpty then
            // Every bad target is reported, same as every bad skill name is.
            for t in badTargets do
                eprintfn $"Unknown target: {t} (expected 'claude' or 'codex')"

            1
        elif rawTargets.IsEmpty then
            eprintfn "Missing --to (expected 'claude' or 'codex')."
            1
        elif parsed.Names.IsEmpty && not parsed.All then
            eprintfn "No skills given. Pass one or more skill names, or --all."
            1
        else
            let targets = rawTargets |> List.choose Target.tryParse |> List.distinct
            syncBatch parsed.Names parsed.All targets

let private run (argv: string list) =
    match argv with
    | [] -> usage (); 0
    | [ "init" ] -> init ()
    | "list" :: rest ->
        match parseListArgs rest with
        | Ok opts -> list opts
        | Error arg -> unknownArg "list" arg
    | "sync" :: rest -> sync rest
    | [ "--version" ] | [ "-v" ] -> printVersion (); 0
    | [ "help" ] | [ "--help" ] | [ "-h" ] -> usage (); 0
    | other -> unknown other

[<EntryPoint>]
let main argv =
    // Never let an exception escape: an unhandled one would print a stack trace
    // and still exit 0, so callers checking $? would read a crash as success.
    try
        run (argv |> Array.toList)
    with ex ->
        if Environment.GetEnvironmentVariable "SKLZ_DEBUG" = "1" then
            eprintfn $"{ex}"
        else
            eprintfn $"{ex.Message}"

        1
