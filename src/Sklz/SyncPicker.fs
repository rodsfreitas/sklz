module Sklz.SyncPicker

open System
open Sklz.ListModel

/// One selectable row in the interactive sync picker. The key is qualified by
/// source so duplicate skill names remain distinct selections.
type PickerRow =
    { Key: string
      /// Configured source root, shown in browse-mode source headers.
      SourcePath: string
      Row: ListRow }

type PickerState =
    { Query: string
      Cursor: int
      Selected: Set<string> }

type PickerAction =
    | AddCharacter of char
    | Backspace
    | ClearQuery
    | Move of int
    | ToggleCurrent
    | ToggleAllFiltered
    | Confirm
    | Cancel

type PickerOutcome =
    | Continue of PickerState
    | Confirmed of Set<string>
    | Cancelled

let initial selected =
    { Query = ""
      Cursor = 0
      Selected = selected }

/// The search is deliberately name-only: descriptions are useful context, but
/// filtering them makes a picker feel unpredictable while the user is typing.
let private matchesName (query: string) (name: string) =
    let rec subsequence start index =
        if index = query.Length then true
        else
            let found = name.IndexOf(string query.[index], start, StringComparison.OrdinalIgnoreCase)
            found >= 0 && subsequence (found + 1) (index + 1)

    String.IsNullOrEmpty query
    || name.Contains(query, StringComparison.OrdinalIgnoreCase)
    || subsequence 0 0

let filtered (rows: PickerRow list) (state: PickerState) =
    rows |> List.filter (fun pickerRow -> matchesName state.Query pickerRow.Row.Name)

let private clampCursor rows state =
    let maximum = max 0 (List.length (filtered rows state) - 1)
    { state with Cursor = min maximum (max 0 state.Cursor) }

/// Pure picker state transition. Keeping it free of console I/O makes cursor,
/// multi-select, and filter behavior directly unit-testable.
let reduce (rows: PickerRow list) action state =
    let state = clampCursor rows state

    match action with
    | Cancel -> Cancelled
    | Confirm -> Confirmed state.Selected
    | AddCharacter character ->
        { state with
            Query = state.Query + string character
            Cursor = 0 }
        |> clampCursor rows
        |> Continue
    | Backspace ->
        let query =
            if String.IsNullOrEmpty state.Query then state.Query
            else state.Query.Substring(0, state.Query.Length - 1)

        { state with Query = query; Cursor = 0 } |> clampCursor rows |> Continue
    | ClearQuery -> { state with Query = ""; Cursor = 0 } |> clampCursor rows |> Continue
    | Move amount -> { state with Cursor = state.Cursor + amount } |> clampCursor rows |> Continue
    | ToggleCurrent ->
        match filtered rows state |> List.tryItem state.Cursor with
        | None -> Continue state
        | Some row ->
            let selected =
                if Set.contains row.Key state.Selected then Set.remove row.Key state.Selected
                else Set.add row.Key state.Selected

            Continue { state with Selected = selected }
    | ToggleAllFiltered ->
        let keys = filtered rows state |> List.map (fun row -> row.Key) |> Set.ofList
        let selected =
            if not (Set.isEmpty keys) && Set.isSubset keys state.Selected then Set.difference state.Selected keys
            else Set.union state.Selected keys

        Continue { state with Selected = selected }
