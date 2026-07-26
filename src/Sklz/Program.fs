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
    printfn "  sklz sync                          Interactively pick skills + targets to sync"
    printfn "  sklz sync <name> --to claude|codex Copy one skill into the named target folder"
    printfn "                                     (qualify as <source>/<name> if the name is ambiguous)"
    printfn "  sklz --version, -v                 Show the installed version"
    printfn "  sklz help                          Show this help"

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

let private run (argv: string list) =
    match argv with
    | [] -> usage (); 0
    | [ "init" ] -> init ()
    | "list" :: rest ->
        match parseListArgs rest with
        | Ok opts -> list opts
        | Error arg -> unknownArg "list" arg
    | [ "sync" ] -> syncInteractive ()
    | [ "sync"; name; "--to"; targetStr ]
    | [ "sync"; "--to"; targetStr; name ] ->
        match Target.tryParse targetStr with
        | Some t -> syncNamed name t
        | None ->
            eprintfn $"Unknown target: {targetStr} (expected 'claude' or 'codex')"
            1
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
