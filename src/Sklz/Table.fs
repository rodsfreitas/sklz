module Sklz.Table

open System
open Spectre.Console
open Spectre.Console.Rendering

let private truncate width (value: string) =
    if value.Length <= width then value
    elif width <= 1 then "…"
    else value.Substring(0, width - 1) + "…"

let private statusCell unicode value : IRenderable =
    match unicode, value with
    | true, "yes" -> Markup("[bold green]✓[/]") :> IRenderable
    | false, "yes" -> Markup("[bold]+[/]") :> IRenderable
    | true, _ -> Markup("[dim]·[/]") :> IRenderable
    | false, _ -> Markup("[dim]-[/]") :> IRenderable

/// Render a source label with enough hierarchy to distinguish adjacent tables.
let renderSource (console: IAnsiConsole) (name: string) (path: string) : unit =
    let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)

    let displayPath =
        if path.StartsWith(home, StringComparison.Ordinal) then
            "~" + path.Substring(home.Length)
        else
            path

    let title =
        if console.Profile.Width < 70 then
            $"[bold]{Markup.Escape(name)}[/]"
        else
            $"[bold]{Markup.Escape(name)}[/] [dim]({Markup.Escape(displayPath)})[/]"

    let rule = Rule(title)
    rule.Justification <- Justify.Left
    console.Write(rule)

/// Render a Spectre table that fits the supplied console. Status columns have
/// bounded widths; the description receives all remaining space after a
/// bounded skill-name column. Cells are truncated before rendering so they
/// stay on one line at narrow widths.
let render (console: IAnsiConsole) (rows: string list list) : unit =
    let width = max 60 console.Profile.Width
    let dateWidth, claudeWidth, codexWidth, piWidth, agyWidth = 10, 6, 5, 3, 3
    let statusWidth = dateWidth + claudeWidth + codexWidth + piWidth + agyWidth
    // Seven columns add fourteen padding cells and the rounded border adds eight.
    let remaining = width - 22 - statusWidth
    let skillWidth = min 24 (max 5 (remaining / 3))
    let descriptionWidth = remaining - skillWidth
    let cellWidths = [ skillWidth; descriptionWidth; dateWidth; claudeWidth; codexWidth; piWidth; agyWidth ]

    let table = Table()
    table.Border <- TableBorder.Rounded
    table.Expand <- true

    [ "[bold]Skill[/]", skillWidth
      "[bold]Description[/]", descriptionWidth
      "[bold]Date Added[/]", dateWidth ]
    |> List.iter (fun (header, columnWidth) -> table.AddColumn(TableColumn(header).Width(columnWidth)) |> ignore)

    [ "[bold]Claude[/]", claudeWidth
      "[bold]Codex[/]", codexWidth
      "[bold]Pi[/]", piWidth
      "[bold]Agy[/]", agyWidth ]
    |> List.iter (fun (header, columnWidth) -> table.AddColumn(TableColumn(header).Width(columnWidth).Centered()) |> ignore)

    let unicode = console.Profile.Capabilities.Unicode

    for cells in rows do
        let renderedCells =
            cells
            |> List.mapi (fun i cell ->
                if i >= 3 then statusCell unicode cell
                else Text(truncate cellWidths.[i] cell) :> IRenderable)

        table.AddRow(renderedCells) |> ignore

    console.Write(table)
