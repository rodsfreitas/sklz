module Sksync.Frontmatter

open System
open System.IO

// Minimal YAML-ish frontmatter parser:
// - file starts with a line that is exactly "---"
// - read until the next "---" line
// - split each line on the first ":" into key/value
// - strip surrounding whitespace and matching single/double quotes
// Anything more elaborate is intentionally out of scope for v1.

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

let parse (text: string) : Map<string, string> =
    let lines = text.Replace("\r\n", "\n").Split('\n')

    if lines.Length = 0 || lines.[0].Trim() <> "---" then
        Map.empty
    else
        let body =
            lines
            |> Array.skip 1
            |> Array.takeWhile (fun l -> l.Trim() <> "---")

        body
        |> Array.choose (fun line ->
            let trimmed = line.TrimStart()

            if trimmed = "" || trimmed.StartsWith("#") then
                None
            else
                let idx = trimmed.IndexOf(':')

                if idx <= 0 then
                    None
                else
                    let key = trimmed.Substring(0, idx).Trim()
                    let value = trimmed.Substring(idx + 1).Trim() |> stripQuotes
                    Some(key, value))
        |> Map.ofArray

let readFile (path: string) : Map<string, string> =
    if File.Exists path then
        File.ReadAllText path |> parse
    else
        Map.empty
