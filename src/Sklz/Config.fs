module Sklz.Config

open System
open System.IO
open Sklz.Domain

type SkillSource =
    { Name: string
      Path: string }

type AppConfig =
    { Sources: SkillSource list
      ClaudePath: string
      CodexPath: string
      PiPath: string
      AgyPath: string
      SyncStrategy: SyncStrategy }

let private home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)

let defaultConfigDir = Path.Combine(home, ".sklz")
let defaultConfigPath = Path.Combine(defaultConfigDir, "config.toml")

/// The active config file: SKLZ_CONFIG overrides the default location, mainly
/// so the app can be driven against fixture configs in tests.
let configPath () =
    match Environment.GetEnvironmentVariable "SKLZ_CONFIG" with
    | null
    | "" -> defaultConfigPath
    | path -> path

let defaultConfig =
    { Sources = [ { Name = "default"; Path = Path.Combine(home, "ai-skills") } ]
      ClaudePath = Path.Combine(home, ".claude", "skills")
      CodexPath = Path.Combine(home, ".codex", "skills")
      PiPath = Path.Combine(home, ".pi", "agent", "skills")
      AgyPath = Path.Combine(home, ".gemini", "config", "skills")
      SyncStrategy = Copy }

let private renderToml (c: AppConfig) =
    String.concat
        "\n"
        [ for s in c.Sources do
              $"[sources.{s.Name}]"
              $"path = \"{s.Path}\""
              ""
          "[targets.claude]"
          $"path = \"{c.ClaudePath}\""
          ""
          "[targets.codex]"
          $"path = \"{c.CodexPath}\""
          ""
          "[targets.pi]"
          $"path = \"{c.PiPath}\""
          ""
          "[targets.agy]"
          $"path = \"{c.AgyPath}\""
          ""
          "[sync]"
          $"strategy = \"{SyncStrategy.name c.SyncStrategy}\""
          "" ]

/// Returns true if a new file was created, false if it already existed.
let writeDefaultConfig () : bool =
    let path = configPath ()

    if File.Exists path then
        false
    else
        let dir = Path.GetDirectoryName path

        if dir <> "" then
            Directory.CreateDirectory dir |> ignore

        File.WriteAllText(path, renderToml defaultConfig)
        true

let private stripQuotes (s: string) =
    if s.Length >= 2 then
        let first = s.[0]
        let last = s.[s.Length - 1]
        if (first = '"' && last = '"') || (first = '\'' && last = '\'') then
            s.Substring(1, s.Length - 2)
        else
            s
    else
        s

let private stripComment (s: string) =
    // Strip an unquoted trailing "# comment". Good enough for v1: doesn't try
    // to handle a "#" sitting inside a quoted string.
    let idx = s.IndexOf('#')
    if idx < 0 then s else s.Substring(0, idx)

let private expandHome (p: string) =
    if p = "~" then home
    elif p.StartsWith("~/") then Path.Combine(home, p.Substring(2))
    else p

/// Parse a deliberately narrow TOML subset: top-level [a.b.c] section headers,
/// `key = "value"` entries inside them. No arrays, no nesting beyond what the
/// section header implies, no multi-line strings. The spec calls this out as
/// acceptable for v1.
let private parseToml (text: string) : Map<string list, string> =
    let mutable section : string list = []
    let mutable result = Map.empty

    let lines = text.Replace("\r\n", "\n").Split('\n')

    for raw in lines do
        let line = (stripComment raw).Trim()

        if line = "" then
            ()
        elif line.StartsWith("[") && line.EndsWith("]") then
            let inner = line.Substring(1, line.Length - 2).Trim()

            section <-
                inner.Split('.')
                |> Array.map (fun s -> s.Trim())
                |> Array.toList
        else
            let idx = line.IndexOf('=')

            if idx > 0 then
                let key = line.Substring(0, idx).Trim()
                let value = line.Substring(idx + 1).Trim() |> stripQuotes
                result <- Map.add (section @ [ key ]) value result

    result

let load (path: string) : Result<AppConfig, string> =
    if not (File.Exists path) then
        Error($"Config file not found at {path}. Run `sklz init` first.")
    else
        try
            let entries = File.ReadAllText path |> parseToml

            let get keyPath fallback =
                Map.tryFind keyPath entries |> Option.defaultValue fallback

            // Named [sources.<name>] sections. Map keys iterate sorted, so
            // sources come out in alphabetical order by name.
            let named =
                entries
                |> Map.toList
                |> List.choose (fun (key, value) ->
                    match key with
                    | [ "sources"; name; "path" ] -> Some { Name = name; Path = expandHome value }
                    | _ -> None)

            // Legacy single [skills].source keeps working as the unnamed
            // default source, listed first.
            let legacy =
                Map.tryFind [ "skills"; "source" ] entries
                |> Option.map (fun p -> { Name = "default"; Path = expandHome p })
                |> Option.toList

            let sources =
                match legacy @ named with
                | [] -> defaultConfig.Sources
                | ss -> ss

            let strategyValue =
                get [ "sync"; "strategy" ] (SyncStrategy.name defaultConfig.SyncStrategy)

            match SyncStrategy.tryParse strategyValue with
            | None -> Error($"Unknown sync strategy '{strategyValue}'. Expected one of: copy, symlink.")
            | Some strategy ->
                Ok
                    { Sources = sources
                      ClaudePath = get [ "targets"; "claude"; "path" ] defaultConfig.ClaudePath |> expandHome
                      CodexPath = get [ "targets"; "codex"; "path" ] defaultConfig.CodexPath |> expandHome
                      PiPath = get [ "targets"; "pi"; "path" ] defaultConfig.PiPath |> expandHome
                      AgyPath = get [ "targets"; "agy"; "path" ] defaultConfig.AgyPath |> expandHome
                      SyncStrategy = strategy }
        with ex ->
            Error($"Failed to parse {path}: {ex.Message}")

let private isValidSourceName (name: string) =
    not (String.IsNullOrWhiteSpace name)
    && name |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '-' || c = '_')

/// Add a source section without rewriting the rest of the user's TOML file.
let addSource (configFile: string) (name: string) (sourcePath: string) : Result<string, string> =
    if not (isValidSourceName name) then
        Error("Source name must contain only letters, numbers, hyphens, or underscores.")
    elif String.IsNullOrWhiteSpace sourcePath then
        Error("Source path cannot be empty.")
    elif sourcePath.Contains('"') || sourcePath.Contains('\n') || sourcePath.Contains('\r') then
        Error("Source path cannot contain quotes or newlines.")
    else
        match load configFile with
        | Error msg -> Error msg
        | Ok cfg when cfg.Sources |> List.exists (fun source -> source.Name = name) ->
            Error($"A source named '{name}' already exists in config.")
        | Ok _ ->
            let path = sourcePath |> expandHome |> Path.GetFullPath

            if not (Directory.Exists path) then
                Error($"Source folder does not exist: {path}")
            else
                try
                    let prefix =
                        if File.ReadAllText(configFile).EndsWith("\n") then "\n" else "\n\n"

                    File.AppendAllText(configFile, $"{prefix}[sources.{name}]\npath = \"{path}\"\n")
                    Ok path
                with ex ->
                    Error($"Failed to update {configFile}: {ex.Message}")
