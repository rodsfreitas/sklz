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

let private banner =
    [ "sklz — sync local AI skills across CLI tools"
      ""
      "Usage:" ]

let private initUsage =
    [ "  sklz init                          Create ~/.sklz/config.toml with defaults" ]

let private listUsage =
    [ "  sklz list                          List source skills and their install status"
      "  sklz list --json                   Same, as a JSON array on stdout (untruncated)" ]

let private sourceUsage =
    [ "  sklz source add <name> <path>      Add a named skill source to the config" ]

let private syncUsage =
    [ "  sklz sync                          Interactively pick skills + targets (needs a TTY)"
      "  sklz sync <name>... --to <targets> Copy the named skills into the named targets"
      "                                     <targets> is claude, codex, pi, agy, all, or a comma-separated list"
      "                                     (qualify as <source>/<name> if the name is ambiguous)"
      "  sklz sync --all --to <targets>     Copy every skill from every source" ]

let private unsyncUsage =
    [ "  sklz unsync <name>... --from <targets>           Remove the named skills from the named targets"
      "                                                   <targets> is claude, codex, pi, agy, all, or a comma-separated list"
      "                                                   (qualify as <source>/<name> if the name is ambiguous)"
      "  sklz unsync --source <sources> --from <targets>  Remove every skill from the named source(s)"
      "                                                   pass comma-separated (--source work,personal) or repeat (--source work --source personal)"
      "  sklz unsync --all --from <targets>               Remove every skill from every source"
      "  sklz unsync ... --dry-run                        Preview removals and skips without modifying files" ]

let private commonUsage =
    [ "  sklz --version, -v                 Show the installed version"
      "  sklz help                          Show this help" ]

let private examples =
    [ "Examples:"
      "  sklz sync pp --to all                    one skill into all targets"
      "  sklz sync pp iterate commit --to claude  several skills at once"
      "  sklz sync notes/pp --to claude           a name that exists in two sources"
      "  sklz sync --all --to claude              every skill, every source"
      "  sklz unsync pp --from claude             remove one skill from a target"
      "  sklz unsync --source work --from all     remove every skill from a source"
      "  sklz unsync --source work --from all --dry-run  preview before removing" ]

let private syncExamples =
    [ "Examples:"
      "  sklz sync pp --to all                    one skill into all targets"
      "  sklz sync pp iterate commit --to claude  several skills at once"
      "  sklz sync notes/pp --to claude           a name that exists in two sources"
      "  sklz sync --all --to claude              every skill, every source" ]

let private unsyncExamples =
    [ "Examples:"
      "  sklz unsync pp --from claude                    remove one skill from a target"
      "  sklz unsync notes/pp --from claude,codex        disambiguate a shared skill name"
      "  sklz unsync --source work --from all --dry-run  preview removing a whole source"
      "  sklz unsync --source work --from all            remove every skill from a source"
      "  sklz unsync --all --from claude                 remove all configured skills from claude" ]

let private scriptingNotes =
    [ "Scripting:"
      "  Every form except bare `sklz sync` is non-interactive; prefer those in"
      "  scripts and agents, and use `sklz list --json` to inspect state."
      "  A batch is validated before anything is modified, so an unknown skill, an"
      "  unknown source, an ambiguous name or a bad target aborts with nothing"
      "  changed — fix the reported names and re-run."
      "  Exit code is 0 on success, 1 on any error or failed operation."
      "  SKLZ_CONFIG=<path> reads config from somewhere other than the default." ]

let private writeUsage (writer: string -> unit) lines =
    lines |> List.iter writer

let private usage writer =
    banner
    @ initUsage
    @ listUsage
    @ sourceUsage
    @ syncUsage
    @ unsyncUsage
    @ commonUsage
    @ [ "" ]
    @ examples
    @ [ "" ]
    @ scriptingNotes
    |> writeUsage writer

let private listHelp writer =
    banner @ listUsage |> writeUsage writer

let private syncHelp writer =
    banner @ syncUsage @ [ "" ] @ syncExamples @ [ "" ] @ scriptingNotes
    |> writeUsage writer

let private unsyncHelp writer =
    banner @ unsyncUsage @ [ "" ] @ unsyncExamples @ [ "" ] @ scriptingNotes
    |> writeUsage writer

let private writeOut (line: string) = Console.WriteLine line
let private writeErr (line: string) = Console.Error.WriteLine line

let private unknown (argv: string list) =
    let cmd = String.concat " " argv
    eprintfn $"Unknown command: {cmd}"
    usage writeErr
    1

/// An argument a subcommand doesn't recognise: reported against that subcommand
/// rather than swallowed into a misleading "Unknown command: list --json".
let private unknownArg (command: string) (arg: string) =
    if arg.StartsWith "-" then
        eprintfn $"Unknown flag for '{command}': {arg}"
    else
        eprintfn $"Unknown argument for '{command}': {arg}"

    usage writeErr
    1

type private CommandParseResult<'a> =
    | Parsed of 'a
    | HelpRequested
    | ParseError of string

let private parseListArgs (args: string list) : CommandParseResult<ListOptions> =
    let rec go opts rest =
        match rest with
        | "--help" :: _ | "-h" :: _ ->
            listHelp writeOut
            HelpRequested
        | [] -> Parsed opts
        | "--json" :: tail -> go { opts with Json = true } tail
        | arg :: _ -> ParseError arg

    go ListOptions.defaults args

type private SyncArgs =
    { Names: string list
      All: bool
      /// Raw `--to` values, still to be split on commas and parsed.
      Targets: string list }

let private noSyncArgs = { Names = []; All = false; Targets = [] }

let private expectedTargets = "'claude', 'codex', 'pi', 'agy', or 'all'"

let private splitStrictValues (flagName: string) (expected: string) (rawValues: string list) : Result<string list, string> =
    let rec go (acc: string list) (remaining: string list) =
        match remaining with
        | [] -> Ok(List.rev acc)
        | raw :: rest ->
            let parts = raw.Split(',') |> Array.map (fun s -> s.Trim()) |> Array.toList

            if String.IsNullOrWhiteSpace raw || parts |> List.exists String.IsNullOrEmpty then
                Error $"Empty value in {flagName} (expected {expected})."
            else
                go (List.rev parts @ acc) rest

    go [] rawValues

let private parseTargets (flagName: string) (rawValues: string list) : Result<Target list, string list> =
    let parseToken (token: string) =
        if String.IsNullOrEmpty token then
            Error $"Empty value in {flagName} (expected {expectedTargets})."
        elif token.Equals("all", StringComparison.OrdinalIgnoreCase) then
            Ok Target.all
        else
            match Target.tryParse token with
            | Some target -> Ok [ target ]
            | None -> Error $"Unknown target: {token} (expected {expectedTargets})"

    let parsed =
        rawValues
        |> List.collect (fun raw ->
            if String.IsNullOrWhiteSpace raw then
                [ "" ]
            else
                raw.Split(',') |> Array.map (fun s -> s.Trim()) |> Array.toList)
        |> List.map parseToken

    match parsed |> List.choose (function Error msg -> Some msg | Ok _ -> None) |> List.distinct with
    | _ :: _ as errors -> Error errors
    | [] ->
        parsed
        |> List.collect (function Ok ts -> ts | Error _ -> [])
        |> List.distinct
        |> Ok

let rec private parseSyncArgs (acc: SyncArgs) (args: string list) : CommandParseResult<SyncArgs> =
    match args with
    | "--help" :: _ | "-h" :: _ ->
        syncHelp writeOut
        HelpRequested
    | [] -> Parsed acc
    | "--all" :: rest -> parseSyncArgs { acc with All = true } rest
    | "--to" :: value :: _ when value.StartsWith "-" ->
        ParseError $"Missing value for --to (expected {expectedTargets})."
    | "--to" :: value :: rest -> parseSyncArgs { acc with Targets = acc.Targets @ [ value ] } rest
    | [ "--to" ] -> ParseError $"Missing value for --to (expected {expectedTargets})."
    | arg :: rest when arg.StartsWith "--to=" ->
        parseSyncArgs { acc with Targets = acc.Targets @ [ arg.Substring 5 ] } rest
    | arg :: _ when arg.StartsWith "-" -> ParseError $"Unknown option: {arg}"
    | name :: rest -> parseSyncArgs { acc with Names = acc.Names @ [ name ] } rest

let private sync (args: string list) =
    match parseSyncArgs noSyncArgs args with
    | HelpRequested -> 0
    | ParseError msg ->
        Console.Error.WriteLine msg
        1
    | Parsed parsed when parsed.Names.IsEmpty && not parsed.All && parsed.Targets.IsEmpty -> syncInteractive ()
    | Parsed parsed ->
        if parsed.All && not parsed.Names.IsEmpty then
            Console.Error.WriteLine "--all cannot be combined with skill names."
            1
        else
            match parseTargets "--to" parsed.Targets with
            | Error targetErrors ->
                // Every bad target is reported, same as every bad skill name is.
                for line in targetErrors do
                    Console.Error.WriteLine line

                1
            | Ok [] ->
                Console.Error.WriteLine $"Missing --to (expected {expectedTargets})."
                1
            | Ok _ when parsed.Names.IsEmpty && not parsed.All ->
                Console.Error.WriteLine "No skills given. Pass one or more skill names, or --all."
                1
            | Ok targets -> syncBatch parsed.Names parsed.All targets

type private UnsyncArgs =
    { Names: string list
      Sources: string list
      All: bool
      DryRun: bool
      /// Raw `--from` values, still to be split on commas and parsed.
      Targets: string list }

let private noUnsyncArgs =
    { Names = []
      Sources = []
      All = false
      DryRun = false
      Targets = [] }

let rec private parseUnsyncArgs (acc: UnsyncArgs) (args: string list) : CommandParseResult<UnsyncArgs> =
    match args with
    | "--help" :: _ | "-h" :: _ ->
        unsyncHelp writeOut
        HelpRequested
    | [] -> Parsed acc
    | "--all" :: rest -> parseUnsyncArgs { acc with All = true } rest
    | "--dry-run" :: rest -> parseUnsyncArgs { acc with DryRun = true } rest
    | "--source" :: value :: _ when value.StartsWith "-" ->
        ParseError "Missing value for --source (expected a configured source name)."
    | "--source" :: value :: rest -> parseUnsyncArgs { acc with Sources = acc.Sources @ [ value ] } rest
    | [ "--source" ] -> ParseError "Missing value for --source (expected a configured source name)."
    | arg :: rest when arg.StartsWith "--source=" ->
        parseUnsyncArgs { acc with Sources = acc.Sources @ [ arg.Substring 9 ] } rest
    | "--from" :: value :: _ when value.StartsWith "-" ->
        ParseError $"Missing value for --from (expected {expectedTargets})."
    | "--from" :: value :: rest -> parseUnsyncArgs { acc with Targets = acc.Targets @ [ value ] } rest
    | [ "--from" ] -> ParseError $"Missing value for --from (expected {expectedTargets})."
    | arg :: rest when arg.StartsWith "--from=" ->
        parseUnsyncArgs { acc with Targets = acc.Targets @ [ arg.Substring 7 ] } rest
    | arg :: _ when arg.StartsWith "-" -> ParseError $"Unknown option: {arg}"
    | name :: rest -> parseUnsyncArgs { acc with Names = acc.Names @ [ name ] } rest

let private unsync (args: string list) =
    match parseUnsyncArgs noUnsyncArgs args with
    | HelpRequested -> 0
    | ParseError msg ->
        Console.Error.WriteLine msg
        1
    | Parsed parsed when parsed = noUnsyncArgs ->
        Console.Error.WriteLine "sklz unsync requires skill names, --source <name>, or --all, plus --from <targets>."
        Console.Error.WriteLine "Examples:"
        Console.Error.WriteLine "  sklz unsync pp --from claude"
        Console.Error.WriteLine "  sklz unsync --source work --from all --dry-run"
        Console.Error.WriteLine "  sklz unsync --all --from claude,codex"
        1
    | Parsed parsed ->
        match splitStrictValues "--source" "a configured source name" parsed.Sources with
        | Error msg ->
            Console.Error.WriteLine msg
            1
        | Ok sourceNames ->
            let selectorCount =
                (if not parsed.Names.IsEmpty then 1 else 0)
                + (if not sourceNames.IsEmpty then 1 else 0)
                + (if parsed.All then 1 else 0)

            if selectorCount > 1 then
                Console.Error.WriteLine "Specify only one of: skill names, --source, or --all."
                1
            else
                match parseTargets "--from" parsed.Targets with
                | Error targetErrors ->
                    for line in targetErrors do
                        Console.Error.WriteLine line

                    1
                | Ok [] ->
                    Console.Error.WriteLine $"Missing --from (expected {expectedTargets})."
                    1
                | Ok _ when selectorCount = 0 ->
                    Console.Error.WriteLine "No skills given. Pass one or more skill names, --source <name>, or --all."
                    1
                | Ok targets ->
                    let selection =
                        if parsed.All then AllSources
                        elif not sourceNames.IsEmpty then BySources sourceNames
                        else ByNames parsed.Names

                    unsyncBatch selection targets parsed.DryRun

let private run (argv: string list) =
    match argv with
    | [] -> usage writeOut; 0
    | [ "init" ] -> init ()
    | [ "source"; "add"; name; path ] -> addSource name path
    | [ "source"; "add"; "--help" ]
    | [ "source"; "--help" ]
    | [ "help"; "source" ] ->
        banner @ sourceUsage |> writeUsage writeOut
        0
    | [ "source"; "add" ]
    | [ "source"; "add"; _ ] ->
        Console.Error.WriteLine "Missing arguments: expected <name> <path>."
        1
    | "source" :: "add" :: arg :: _ -> unknownArg "source add" arg
    | "source" :: arg :: _ -> unknownArg "source" arg
    | [ "source" ] ->
        Console.Error.WriteLine "Missing source subcommand: expected 'add'."
        1
    | "list" :: rest ->
        match parseListArgs rest with
        | Parsed opts -> list opts
        | HelpRequested -> 0
        | ParseError arg -> unknownArg "list" arg
    | "sync" :: rest -> sync rest
    | "unsync" :: rest -> unsync rest
    | [ "--version" ] | [ "-v" ] -> printVersion (); 0
    | [ "help"; "sync" ] -> syncHelp writeOut; 0
    | [ "help"; "unsync" ] -> unsyncHelp writeOut; 0
    | [ "help"; "list" ] -> listHelp writeOut; 0
    | [ "help" ] | [ "--help" ] | [ "-h" ] -> usage writeOut; 0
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
