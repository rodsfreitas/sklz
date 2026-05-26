module Sksync.Scanner

open System
open System.IO
open Sksync.Domain
open Sksync.Frontmatter

let private tryParseDate (s: string) =
    match DateOnly.TryParse(s) with
    | true, d -> Some d
    | false, _ -> None

let private skillFromDirectory (dir: string) : Skill option =
    let skillFile = Path.Combine(dir, "SKILL.md")

    if not (File.Exists skillFile) then
        None
    else
        let fm = readFile skillFile
        let name = Map.tryFind "name" fm |> Option.defaultValue (Path.GetFileName dir)

        { Name = name
          SourcePath = dir
          SkillFilePath = skillFile
          Description = Map.tryFind "description" fm
          DateAdded = Map.tryFind "dateAdded" fm |> Option.bind tryParseDate }
        |> Some

/// Discover skills directly under [sourceRoot]. Only the top level is scanned.
let scan (sourceRoot: string) : Skill list =
    if not (Directory.Exists sourceRoot) then
        []
    else
        Directory.GetDirectories(sourceRoot)
        |> Array.sort
        |> Array.choose skillFromDirectory
        |> Array.toList

/// True if [targetRoot]/[skillName]/SKILL.md exists.
let isInstalled (targetRoot: string) (skillName: string) : bool =
    File.Exists(Path.Combine(targetRoot, skillName, "SKILL.md"))
