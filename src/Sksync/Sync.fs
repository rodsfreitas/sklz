module Sksync.Sync

open System.IO
open Sksync.Config
open Sksync.Domain

type SyncOutcome =
    | Created
    | Overwritten

let targetRoot (cfg: AppConfig) =
    function
    | Claude -> cfg.ClaudePath
    | Codex -> cfg.CodexPath

let rec private copyDirRecursive (src: string) (dst: string) =
    Directory.CreateDirectory dst |> ignore

    for f in Directory.GetFiles(src) do
        let dest = Path.Combine(dst, Path.GetFileName f)
        File.Copy(f, dest, overwrite = true)

    for d in Directory.GetDirectories(src) do
        let dest = Path.Combine(dst, Path.GetFileName d)
        copyDirRecursive d dest

/// Copy [sourceDir] into [targetParent]/[skillName]. If a destination skill
/// folder already exists, it is wiped first so the copy is exact (no stale
/// files left behind).
let copySkill (sourceDir: string) (targetParent: string) (skillName: string) : SyncOutcome =
    let target = Path.Combine(targetParent, skillName)
    let outcome = if Directory.Exists target then Overwritten else Created

    if outcome = Overwritten then
        Directory.Delete(target, recursive = true)

    Directory.CreateDirectory targetParent |> ignore
    copyDirRecursive sourceDir target
    outcome
