module Sksync.Table

open System

let private truncate (max: int) (s: string) =
    if s.Length <= max then s
    elif max <= 1 then s.Substring(0, max)
    else s.Substring(0, max - 1) + "…"

/// Render a simple bordered table. Each row must have the same arity as [headers].
/// Column width is computed per-column with a min/max clamp.
let render (headers: string list) (rows: string list list) : string =
    let minWidth = 3
    let maxWidth = 60

    let widths =
        headers
        |> List.mapi (fun i h ->
            let cellWidths =
                rows |> List.map (fun r -> (List.item i r).Length)

            (h.Length :: cellWidths) |> List.max |> max minWidth |> min maxWidth)

    let pad (w: int) (s: string) =
        let t = truncate w s
        t + String.replicate (w - t.Length) " "

    let line () =
        widths
        |> List.map (fun w -> String.replicate (w + 2) "─")
        |> String.concat "┼"
        |> fun s -> "├" + s + "┤"

    let topLine () =
        widths
        |> List.map (fun w -> String.replicate (w + 2) "─")
        |> String.concat "┬"
        |> fun s -> "┌" + s + "┐"

    let bottomLine () =
        widths
        |> List.map (fun w -> String.replicate (w + 2) "─")
        |> String.concat "┴"
        |> fun s -> "└" + s + "┘"

    let renderRow (cells: string list) =
        cells
        |> List.mapi (fun i c -> " " + pad widths.[i] c + " ")
        |> String.concat "│"
        |> fun s -> "│" + s + "│"

    let body =
        [ topLine ()
          renderRow headers
          line ()
          yield! rows |> List.map renderRow
          bottomLine () ]

    String.concat "\n" body
