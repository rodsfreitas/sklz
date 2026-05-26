module Sksync.Config

open System
open System.IO

type AppConfig =
    { SourcePath: string
      ClaudePath: string
      CodexPath: string
      SyncStrategy: string }

let private home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)

let defaultConfigDir = Path.Combine(home, ".skill-sync")
let defaultConfigPath = Path.Combine(defaultConfigDir, "config.toml")

let defaultConfig =
    { SourcePath = Path.Combine(home, "ai-skills")
      ClaudePath = Path.Combine(home, ".claude", "skills")
      CodexPath = Path.Combine(home, ".codex", "skills")
      SyncStrategy = "copy" }

let private renderToml (c: AppConfig) =
    String.concat
        "\n"
        [ "[skills]"
          sprintf "source = \"%s\"" c.SourcePath
          ""
          "[targets.claude]"
          sprintf "path = \"%s\"" c.ClaudePath
          ""
          "[targets.codex]"
          sprintf "path = \"%s\"" c.CodexPath
          ""
          "[sync]"
          sprintf "strategy = \"%s\"" c.SyncStrategy
          "" ]

/// Returns true if a new file was created, false if it already existed.
let writeDefaultConfig () : bool =
    if File.Exists defaultConfigPath then
        false
    else
        Directory.CreateDirectory defaultConfigDir |> ignore
        File.WriteAllText(defaultConfigPath, renderToml defaultConfig)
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
        Error(sprintf "Config file not found at %s. Run `sksync init` first." path)
    else
        try
            let entries = File.ReadAllText path |> parseToml

            let get keyPath fallback =
                Map.tryFind keyPath entries |> Option.defaultValue fallback

            Ok
                { SourcePath = get [ "skills"; "source" ] defaultConfig.SourcePath
                  ClaudePath = get [ "targets"; "claude"; "path" ] defaultConfig.ClaudePath
                  CodexPath = get [ "targets"; "codex"; "path" ] defaultConfig.CodexPath
                  SyncStrategy = get [ "sync"; "strategy" ] defaultConfig.SyncStrategy }
        with ex ->
            Error(sprintf "Failed to parse %s: %s" path ex.Message)
