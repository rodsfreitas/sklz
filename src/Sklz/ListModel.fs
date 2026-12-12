module Sklz.ListModel

open System
open System.IO
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open Sklz.Domain
open Sklz.Inventory

/// One row of `sklz list`, holding the full untruncated values. Both the table
/// renderer and the JSON writer consume this — neither formats from the raw
/// inventory, so the two views can never drift.
type ListRow =
    { Name: string
      Source: string
      SourcePath: string
      Description: string option
      DateAdded: DateOnly option
      InstalledInClaude: bool
      InstalledInCodex: bool
      InstalledInPi: bool
      InstalledInAgy: bool }

let ofItem (source: string) (item: SkillInventoryItem) : ListRow =
    { Name = item.Skill.Name
      Source = source
      SourcePath = Path.GetFullPath item.Skill.SourcePath
      Description = item.Skill.Description
      DateAdded = item.Skill.DateAdded
      InstalledInClaude = item.InstalledInClaude
      InstalledInCodex = item.InstalledInCodex
      InstalledInPi = item.InstalledInPi
      InstalledInAgy = item.InstalledInAgy }

/// Rows for a single source, in scan order.
let ofInventory (inv: SourceInventory) : ListRow list =
    inv.Items |> List.map (ofItem inv.Source.Name)

/// Every row across every source, sources in config order.
let ofInventories (inventories: SourceInventory list) : ListRow list =
    inventories |> List.collect ofInventory

// ---- table view -------------------------------------------------------------

let private yesNo b = if b then "yes" else "no"

/// Cells for one list-table row. The table renderer sizes and truncates them.
let tableCells (row: ListRow) : string list =
    [ row.Name
      row.Description |> Option.defaultValue ""
      row.DateAdded |> Option.map (fun d -> d.ToString("yyyy-MM-dd")) |> Option.defaultValue "—"
      yesNo row.InstalledInClaude
      yesNo row.InstalledInCodex
      yesNo row.InstalledInPi
      yesNo row.InstalledInAgy ]

// ---- json view --------------------------------------------------------------

// Descriptions are prose full of backticks, angle brackets and em dashes. This
// output is piped into scripts and agents, never into HTML, so escape only what
// JSON itself requires and leave the rest readable.
let private writerOptions =
    JsonWriterOptions(Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

let private writeRow (w: Utf8JsonWriter) (row: ListRow) =
    w.WriteStartObject()
    w.WriteString("name", row.Name)
    w.WriteString("source", row.Source)
    w.WriteString("sourcePath", row.SourcePath)

    match row.Description with
    | Some d -> w.WriteString("description", d)
    | None -> w.WriteNull("description")

    match row.DateAdded with
    | Some d -> w.WriteString("dateAdded", d.ToString("yyyy-MM-dd"))
    | None -> w.WriteNull("dateAdded")

    w.WriteStartObject("installed")
    w.WriteBoolean("claude", row.InstalledInClaude)
    w.WriteBoolean("codex", row.InstalledInCodex)
    w.WriteBoolean("pi", row.InstalledInPi)
    w.WriteBoolean("agy", row.InstalledInAgy)
    w.WriteEndObject()

    w.WriteEndObject()

/// Serialize rows as a JSON array. Values are never truncated.
let toJson (rows: ListRow list) : string =
    use stream = new MemoryStream()
    use writer = new Utf8JsonWriter(stream, writerOptions)

    writer.WriteStartArray()

    for row in rows do
        writeRow writer row

    writer.WriteEndArray()
    writer.Flush()

    Encoding.UTF8.GetString(stream.ToArray())
