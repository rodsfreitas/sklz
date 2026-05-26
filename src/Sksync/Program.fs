module Sksync.Program

open Sksync.Commands

let private usage () =
    printfn "sksync — sync local AI skills across CLI tools"
    printfn ""
    printfn "Usage:"
    printfn "  sksync init     Create ~/.skill-sync/config.toml with defaults"
    printfn "  sksync list     List source skills and their install status"
    printfn "  sksync help     Show this help"

[<EntryPoint>]
let main argv =
    match argv |> Array.toList with
    | [] -> usage (); 0
    | [ "init" ] -> init ()
    | [ "list" ] -> list ()
    | [ "help" ] | [ "--help" ] | [ "-h" ] -> usage (); 0
    | other ->
        eprintfn "Unknown command: %s" (String.concat " " other)
        usage ()
        1
