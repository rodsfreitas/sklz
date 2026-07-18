module Sklz.Program

open Sklz.Commands
open Sklz.Domain

let private usage () =
    printfn "sklz — sync local AI skills across CLI tools"
    printfn ""
    printfn "Usage:"
    printfn "  sklz init                          Create ~/.skill-sync/config.toml with defaults"
    printfn "  sklz list                          List source skills and their install status"
    printfn "  sklz sync                          Interactively pick skills + targets to sync"
    printfn "  sklz sync <name> --to claude|codex Copy one skill into the named target folder"
    printfn "                                     (qualify as <source>/<name> if the name is ambiguous)"
    printfn "  sklz help                          Show this help"

let private unknown (argv: string list) =
    let cmd = String.concat " " argv
    eprintfn $"Unknown command: {cmd}"
    usage ()
    1

[<EntryPoint>]
let main argv =
    match argv |> Array.toList with
    | [] -> usage (); 0
    | [ "init" ] -> init ()
    | [ "list" ] -> list ()
    | [ "sync" ] -> syncInteractive ()
    | [ "sync"; name; "--to"; targetStr ]
    | [ "sync"; "--to"; targetStr; name ] ->
        match Target.tryParse targetStr with
        | Some t -> syncNamed name t
        | None ->
            eprintfn $"Unknown target: {targetStr} (expected 'claude' or 'codex')"
            1
    | [ "help" ] | [ "--help" ] | [ "-h" ] -> usage (); 0
    | other -> unknown other
