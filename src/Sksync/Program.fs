module Sksync.Program

open Sksync.Commands
open Sksync.Domain

let private usage () =
    printfn "sksync — sync local AI skills across CLI tools"
    printfn ""
    printfn "Usage:"
    printfn "  sksync init                          Create ~/.skill-sync/config.toml with defaults"
    printfn "  sksync list                          List source skills and their install status"
    printfn "  sksync sync                          Interactively pick skills + targets to sync"
    printfn "  sksync sync <name> --to claude|codex Copy one skill into the named target folder"
    printfn "  sksync help                          Show this help"

let private unknown (argv: string list) =
    eprintfn "Unknown command: %s" (String.concat " " argv)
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
            eprintfn "Unknown target: %s (expected 'claude' or 'codex')" targetStr
            1
    | [ "help" ] | [ "--help" ] | [ "-h" ] -> usage (); 0
    | other -> unknown other
