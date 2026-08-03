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
    [ "  sklz init                          Create ~/.skill-sync/config.toml with defaults" ]

let private listUsage =
    [ "  sklz list                          List source skills and their install status"
      "  sklz list --json                   Same, as a JSON array on stdout (untruncated)"
      "  sklz list <pattern>                Only skills whose name or description contains"
      "                                     <pattern> (case-insensitive)"
      "  sklz list --source <name>          Only skills from that configured source"
      "  sklz list --not-installed <target> Only skills missing from claude|codex|pi"
      "                                     (filters combine, and apply to --json)" ]

let private sourceUsage =
    [ "  sklz source add <name> <path>      Add a named skill source to the config" ]

let private syncUsage =
    [ "  sklz sync                          Interactively pick skills + targets (needs a TTY)"
      "  sklz sync <name>... --to <targets> Copy the named skills into the named targets"
      "                                     <targets> is claude, codex, pi, or a comma-separated list"
      "                                     (qualify as <source>/<name> if the name is ambiguous)"
      "  sklz sync --all --to <targets>     Copy every skill from every source"
      "  sklz sync ... --dry-run            Print what any sync form would do; write nothing" ]

let private commonUsage =
    [ "  sklz --version, -v                 Show the installed version"
      "  sklz help                          Show this help" ]

let private examples =
    [ "Examples:"
      "  sklz sync pp --to claude,codex,pi        one skill into all targets"
      "  sklz sync pp iterate commit --to claude  several skills at once"
      "  sklz sync obsidian/pp --to claude        a name that exists in two sources"
      "  sklz sync --all --to claude              every skill, every source"
      "  sklz sync --all --to claude --dry-run    preview it first, write nothing" ]

let private scriptingNotes =
    [ "Scripting:"
      "  Every form except bare `sklz sync` is non-interactive; prefer those in"
      "  scripts and agents, and use `sklz list --json` to inspect state."
      "  --dry-run works on every sync form: it reports the same lines a real run"
      "  would, marked (would create) or (would overwrite), and writes nothing."
      "  A batch is validated before anything is copied, so an unknown skill, an"
      "  ambiguous name or a bad target aborts with nothing written — fix the"
      "  reported names and re-run; a failed batch leaves no partial state."
      "  Exit code is 0 on success, 1 on any error or failed copy."
      "  SKLZ_CONFIG=<path> reads config from somewhere other than the default." ]

let private writeUsage (writer: string -> unit) lines =
    lines |> List.iter writer

let private usage writer =
    banner @ initUsage @ listUsage @ sourceUsage @ syncUsage @ commonUsage @ [ "" ] @ examples @ [ "" ] @ scriptingNotes
    |> writeUsage writer

let private listHelp writer =
    banner @ listUsage |> writeUsage writer

let private syncHelp writer =
    banner @ syncUsage @ [ "" ] @ examples @ [ "" ] @ scriptingNotes
    |> writeUsage writer

let private writeOut line = printfn "%s" line
let private writeErr line = eprintfn "%s" line

let private unknown (argv: string list) =
    let cmd = String.concat " " argv
    eprintfn $"Unknown command: {cmd}"
    usage writeErr
    1

/// An argument a subcommand doesn't recognise: reported against that subcommand
/// rather than swallowed into a misleading "Unknown command: list --json".
let private unknownArgMessage (command: string) (arg: string) =
    if arg.StartsWith "-" then
        $"Unknown flag for '{command}': {arg}"
    else
        $"Unknown argument for '{command}': {arg}"

let private failWithUsage (msg: string) =
    eprintfn $"{msg}"
    usage writeErr
    1

type private CommandParseResult<'a> =
    | Parsed of 'a
    | HelpRequested
    | ParseError of string

/// `list` takes one optional positional pattern plus option pairs, in any order.
let private parseListArgs (args: string list) : CommandParseResult<ListOptions> =
    let rec go opts rest =
        match rest with
        | "--help" :: _ | "-h" :: _ ->
            listHelp writeOut
            HelpRequested
        | [] -> Parsed opts
        | "--json" :: tail -> go { opts with Json = true } tail
        | "--not-installed" :: value :: tail ->
            match Target.tryParse value with
            | Some t -> go { opts with NotInstalledIn = Some t } tail
            | None -> ParseError $"Unknown target: {value} (expected 'claude', 'codex', or 'pi')"
        | [ "--not-installed" ] -> ParseError "--not-installed requires a target ('claude', 'codex', or 'pi')."
        | "--source" :: value :: tail -> go { opts with SourceName = Some value } tail
        | [ "--source" ] -> ParseError "--source requires a source name."
        | arg :: _ when arg.StartsWith "-" -> ParseError(unknownArgMessage "list" arg)
        | arg :: tail ->
            match opts.Pattern with
            | Some _ -> ParseError "list takes at most one pattern."
            | None -> go { opts with Pattern = Some arg } tail

    go ListOptions.defaults args

type private SyncArgs =
    { Names: string list
      All: bool
      DryRun: bool
      /// Raw `--to` values, still to be split on commas and parsed.
      Targets: string list }

let private noSyncArgs =
    { Names = []
      All = false
      DryRun = false
      Targets = [] }

let rec private parseSyncArgs (acc: SyncArgs) (args: string list) : CommandParseResult<SyncArgs> =
    match args with
    | "--help" :: _ | "-h" :: _ ->
        syncHelp writeOut
        HelpRequested
    | [] -> Parsed acc
    | "--all" :: rest -> parseSyncArgs { acc with All = true } rest
    | "--dry-run" :: rest -> parseSyncArgs { acc with DryRun = true } rest
    | "--to" :: value :: rest -> parseSyncArgs { acc with Targets = acc.Targets @ [ value ] } rest
    | [ "--to" ] -> ParseError "Missing value for --to (expected 'claude', 'codex', or 'pi')."
    | arg :: rest when arg.StartsWith "--to=" ->
        parseSyncArgs { acc with Targets = acc.Targets @ [ arg.Substring 5 ] } rest
    | arg :: _ when arg.StartsWith "-" -> ParseError $"Unknown option: {arg}"
    | name :: rest -> parseSyncArgs { acc with Names = acc.Names @ [ name ] } rest

let private sync (args: string list) =
    match parseSyncArgs noSyncArgs args with
    | HelpRequested -> 0
    | ParseError msg ->
        eprintfn $"{msg}"
        1
    | Parsed parsed when parsed.Names.IsEmpty && not parsed.All && parsed.Targets.IsEmpty ->
        syncInteractive parsed.DryRun
    | Parsed parsed ->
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
                eprintfn $"Unknown target: {t} (expected 'claude', 'codex', or 'pi')"

            1
        elif rawTargets.IsEmpty then
            eprintfn "Missing --to (expected 'claude', 'codex', or 'pi')."
            1
        elif parsed.Names.IsEmpty && not parsed.All then
            eprintfn "No skills given. Pass one or more skill names, or --all."
            1
        else
            let targets = rawTargets |> List.choose Target.tryParse |> List.distinct
            syncBatch parsed.Names parsed.All targets parsed.DryRun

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
        eprintfn "Missing arguments: expected <name> <path>."
        1
    | "source" :: "add" :: arg :: _ -> failWithUsage (unknownArgMessage "source add" arg)
    | "source" :: arg :: _ -> failWithUsage (unknownArgMessage "source" arg)
    | [ "source" ] ->
        eprintfn "Missing source subcommand: expected 'add'."
        1
    | "list" :: rest ->
        match parseListArgs rest with
        | Parsed opts -> list opts
        | HelpRequested -> 0
        | ParseError msg -> failWithUsage msg
    | "sync" :: rest -> sync rest
    | [ "--version" ] | [ "-v" ] -> printVersion (); 0
    | [ "help"; "sync" ] -> syncHelp writeOut; 0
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
