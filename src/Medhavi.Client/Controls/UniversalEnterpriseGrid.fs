module Medhavi.Client.Controls.UniversalEnterpriseGrid

open System
open Bolero
open Bolero.Html
open Radzen
open Radzen.Blazor
open Microsoft.AspNetCore.Components.Web
open Medhavi.Client.ViewComposition.Context
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ViewComposition.Schema
open Medhavi.Client.ViewComposition.Data
open Medhavi.Client.Rendering
open DynamicGridColumn
open DynamicGridRow
open System.Collections.Generic

type ColumnPickerOption = { Id: string; Title: string }

/// Render the universal enterprise grid
let render (ctx: ComponentRenderContext) (dispatch: ComponentEvent -> unit) : Node =

    let rawRows =
        match ctx.Data with
        | Tabular r -> RowNormalization.completeRows ctx.Schema r
        | NoData -> []

    // Decode sort from parameters or fall back to schema default
    let sortOpt =
        match
            ctx.Configuration.Parameters |> Map.tryFind "SortField",
            ctx.Configuration.Parameters |> Map.tryFind "SortDirection"
        with
        | Some(StringValue field), Some(StringValue dir) ->
            let direction = if dir = "Descending" then Descending else Ascending

            Some
                {
                    Field = field
                    Direction = direction
                    Priority = 1
                }
        | _ -> ctx.Schema.DefaultSort

    // Apply functional pipeline: local filters then sorting
    let filteredRows = UniversalGridPipeline.applyFilters ctx.Configuration.LocalFilters rawRows

    let sortedRows =
        match sortOpt with
        | Some s -> UniversalGridPipeline.applySort s filteredRows
        | None -> filteredRows

    let dynamicRows = UniversalGridAdapter.toDynamicRows sortedRows
    let dynamicColumns =
        UniversalGridAdapter.toDynamicColumnsWithFooters
            (ctx.Culture :> IFormatProvider)
            ctx.Configuration.Parameters
            sortedRows
            ctx.Schema

    let selectedKey = ctx.Selection |> Option.defaultValue ""
    let selectedKeysSet = Set.ofList ctx.SelectedKeys

    let keyColumn = ctx.Schema.Columns |> List.tryFind(fun c -> c.IsKey)
    let keyColId = keyColumn |> Option.map(fun c -> c.ColumnId)

    // Build the selected values list for RadzenDataGrid to highlight selected row(s)
    let selectedRowValues: IList<Value> =
        match ctx.Definition.SelectionMode, keyColumn with
        | MultiSelection, Some kc when not (Set.isEmpty selectedKeysSet) ->
            dynamicRows
            |> Array.filter(fun r ->
                let mutable v: obj = null
                r.TryGetValue(kc.ColumnId, &v) && not (isNull v) && Set.contains (string v) selectedKeysSet)
            |> fun arr -> (ResizeArray<Value>(arr) :> IList<Value>)
        | SingleSelection, Some kc when not(String.IsNullOrEmpty selectedKey) ->
            dynamicRows
            |> Array.filter(fun r ->
                let mutable v: obj = null
                r.TryGetValue(kc.ColumnId, &v) && not (isNull v) && string v = selectedKey)
            |> fun arr -> (ResizeArray<Value>(arr) :> IList<Value>)
        | _ -> (ResizeArray<Value>() :> IList<Value>)

    let isFiltered = not(List.isEmpty ctx.Configuration.LocalFilters) || (sortedRows.Length < List.length rawRows)

    let selectedCount =
        match ctx.Definition.SelectionMode with
        | MultiSelection -> ctx.SelectedKeys.Length
        | SingleSelection -> if selectedKey <> "" then 1 else 0
        | NoSelection -> 0

    let badgeText =
        match ctx.Definition.SelectionMode with
        | MultiSelection | SingleSelection ->
            if isFiltered then
                $"{selectedCount} / {sortedRows.Length} selected ({rawRows.Length} total)"
            else
                $"{selectedCount} / {sortedRows.Length} selected"
        | NoSelection ->
            if isFiltered then
                $"{sortedRows.Length} / {rawRows.Length} records (Filtered)"
            else
                $"{sortedRows.Length} records"

    let badgeStyle =
        if isFiltered then BadgeStyle.Warning
        elif selectedCount > 0 then BadgeStyle.Primary
        else BadgeStyle.Secondary

    let selectionMode =
        match ctx.Definition.SelectionMode with
        | SingleSelection -> DataGridSelectionMode.Single
        | MultiSelection -> DataGridSelectionMode.Multiple
        | NoSelection -> DataGridSelectionMode.Single

    let activeSortField = sortOpt |> Option.map(fun s -> s.Field)

    let activeSortDirection =
        sortOpt |> Option.map(fun s -> if s.Direction = Descending then "Descending" else "Ascending")

    let radzenDensity =
        match ctx.Density with
        | Medhavi.Contracts.Client.Density.Comfortable -> Radzen.Density.Default
        | Medhavi.Contracts.Client.Density.Compact -> Radzen.Density.Compact

    let isLargeDataset = dynamicRows.Length > 100

    let allowGrouping =
        match ctx.Configuration.Parameters |> Map.tryFind "AllowGrouping" with
        | Some(ParameterValue.BooleanValue enabled) -> enabled && not isLargeDataset
        | _ -> false

    let columnPickerItems =
        ctx.Schema.Columns
        |> List.filter(fun c -> c.UserConfigurable)
        |> List.sortBy(fun c -> c.DefaultOrder)
        |> List.map(fun c -> { Id = c.ColumnId; Title = c.Title })
        |> List.toArray

    let visibleColumnIds: IEnumerable<string> =
        UniversalGridAdapter.getVisibleConfigurableColumnIds ctx.Configuration.Parameters ctx.Schema
        :> IEnumerable<string>

    let headerBarNode: Node =
        comp<RadzenStack> {
            "Orientation" => Orientation.Horizontal
            "AlignItems" => AlignItems.Center
            "Wrap" => FlexWrap.NoWrap
            "Gap" => "0.5rem"
            "Style" => "width: 100%; min-width: 0;"

            Rz.badge(
                badgeText,
                style = badgeStyle,
                variant = Variant.Flat,
                isPill = true
            )

            if isFiltered then
                Rz.button(
                    "Clear filter",
                    onClick = (fun (_: MouseEventArgs) ->
                        let cleared = { ctx.Configuration with LocalFilters = [] }
                        dispatch (ConfigurationChangeRequested cleared)
                        dispatch (SelectionChanged None)
                        if ctx.Definition.SelectionMode = MultiSelection then
                            dispatch (MultiSelectionChanged [])),
                    style = ButtonStyle.Primary,
                    size = ButtonSize.ExtraSmall,
                    variant = Variant.Text
                )

            comp<RadzenStack> {
                "Orientation" => Orientation.Horizontal
                "AlignItems" => AlignItems.Center
                "Wrap" => FlexWrap.NoWrap
                "Gap" => "0.25rem"
                attr.``class`` "rz-ms-auto"

                if not (List.isEmpty ctx.Schema.Actions) then
                    comp<RadzenMenu> {
                        "Responsive" => false
                        "Style" => "background: transparent; flex: 0 1 auto;"

                        for action in ctx.Schema.Actions do
                            let isDisabled, labelText, invokeAction =
                                match action.Scope with
                                | GlobalScope ->
                                    false,
                                    action.DisplayName,
                                    (fun () -> dispatch(ActionRequested(action.Id, [], NoPayload)))
                                | SingleEntityScope ->
                                    let targets = if selectedKey <> "" then [ selectedKey ] else []
                                    List.isEmpty targets,
                                    action.DisplayName,
                                    (fun () -> dispatch(ActionRequested(action.Id, targets, NoPayload)))
                                | MultiEntityScope ->
                                    let targets =
                                        if ctx.Definition.SelectionMode = MultiSelection then
                                            ctx.SelectedKeys
                                        elif selectedKey <> "" then
                                            [ selectedKey ]
                                        else
                                            []

                                    let countSuffix =
                                        if List.isEmpty targets then ""
                                        else $" ({targets.Length})"

                                    List.isEmpty targets,
                                    $"{action.DisplayName}{countSuffix}",
                                    (fun () -> dispatch(ActionRequested(action.Id, targets, NoPayload)))

                            comp<RadzenMenuItem> {
                                "Text" => labelText
                                "Icon" => action.Icon
                                "Disabled" => isDisabled
                                if action.IsPrimary then "IconColor" => "var(--rz-primary)" else attr.empty()
                                attr.callback "Click" (fun (_: MenuItemEventArgs) ->
                                    if not isDisabled then
                                        invokeAction())
                            }
                    }
                else
                    empty()

                Rz.iconButton(
                    "workspaces",
                    onClick = (fun (_: MouseEventArgs) ->
                        let nextParams =
                            ctx.Configuration.Parameters
                            |> Map.add "AllowGrouping" (ParameterValue.BooleanValue(not allowGrouping))

                        dispatch(ConfigurationChangeRequested { ctx.Configuration with Parameters = nextParams })),
                    tooltip =
                        (if isLargeDataset then "Grouping disabled on datasets over 100 rows"
                         elif allowGrouping then "Hide grouping bar"
                         else "Show grouping bar"),
                    style = (if allowGrouping then ButtonStyle.Primary else ButtonStyle.Base),
                    size = ButtonSize.Small,
                    variant = (if allowGrouping then Variant.Flat else Variant.Text),
                    disabled = isLargeDataset
                )

                if not (Array.isEmpty columnPickerItems) then
                    comp<RadzenDropDown<IEnumerable<string>>> {
                        attr.``class`` "rz-icon-col-picker"
                        "Data" => columnPickerItems
                        "TextProperty" => "Title"
                        "ValueProperty" => "Id"
                        "Multiple" => true
                        "AllowSelectAll" => true
                        "SelectAllText" => "All"
                        "AllowFiltering" => (columnPickerItems.Length > 6)
                        "FilterCaseSensitivity" => FilterCaseSensitivity.CaseInsensitive
                        "AllowClear" => false
                        "Placeholder" => "Columns"
                        "Value" => visibleColumnIds
                        "PopupStyle" => "min-width: 220px;"
                        attr.title "Show or hide columns"

                        attr.callback "ValueChanged" (fun (selected: IEnumerable<string>) ->
                            let nextIds =
                                if isNull (box selected) then []
                                else selected |> Seq.distinct |> Seq.toList

                            let nextParams =
                                ctx.Configuration.Parameters
                                |> Map.add "VisibleColumns" (StringListValue nextIds)

                            dispatch(ConfigurationChangeRequested { ctx.Configuration with Parameters = nextParams }))
                    }
                else
                    empty()

                Rz.iconButton(
                    "refresh",
                    onClick = (fun (_: MouseEventArgs) -> dispatch RefreshRequested),
                    tooltip = "Refresh data",
                    style = ButtonStyle.Base,
                    size = ButtonSize.Small,
                    variant = Variant.Text
                )
            }
        }

    div {
        attr.style
            "width: 100%; height: 100%; display: flex; flex-direction: column; min-height: 0; padding: 4px 8px; box-sizing: border-box;"

        // Grid with Unified HeaderTemplate (Badge + Actions Menu + Group Toggle + Refresh + Column Picker)
        div {
            attr.style "flex: 1; min-height: 0; width: 100%; height: 100%; overflow: hidden;"

            comp<DynamicRadzenGrid> {
                "Density" => radzenDensity
                "Rows" => (dynamicRows :> IReadOnlyList<Value>)
                "Columns" => (dynamicColumns :> IReadOnlyList<Definition>)
                "HeaderContent" => Some headerBarNode
                "AllowPaging" => false
                "AllowSorting" => true
                "AllowFiltering" => true
                "AllowGrouping" => allowGrouping
                "AllowVirtualization" => isLargeDataset
                "AllowColumnResize" => true
                "AllowColumnPicking" => false
                "SelectedValues" => selectedRowValues
                "SelectedKeys" => selectedKeysSet
                "SelectedKey" => ctx.Selection
                "KeyColumnId" => keyColId
                "ActiveSortField" => activeSortField
                "ActiveSortDirection" => activeSortDirection
                "SelectionMode" => selectionMode
                "AllowRowSelectOnRowClick" => (ctx.Definition.SelectionMode = SingleSelection)
                "FormatProvider" => (ctx.Culture :> IFormatProvider)
                "CellTemplates" => CellRenderers.templates

                "OnRowSelected"
                => Action<Value>(fun (row: Value) ->
                    if ctx.Definition.SelectionMode <> NoSelection then
                        let mutable key: obj = null

                        match keyColumn with
                        | Some kc ->
                            if row.TryGetValue(kc.ColumnId, &key) && not (isNull key) then
                                dispatch(SelectionChanged(Some(string key)))
                        | None -> ())

                "OnMultiSelectionChanged"
                => Action<string list>(fun (keys: string list) ->
                    if ctx.Definition.SelectionMode = MultiSelection then
                        dispatch(MultiSelectionChanged keys))

                "OnFooterOptionSelected"
                => Action<string * string>(fun (colId: string, optionKey: string) ->
                    let paramKey = $"FooterAgg:{colId}"
                    let nextParams =
                        if optionKey = "Default" then
                            ctx.Configuration.Parameters |> Map.remove paramKey
                        else
                            ctx.Configuration.Parameters |> Map.add paramKey (StringValue optionKey)
                    let updatedConfig = { ctx.Configuration with Parameters = nextParams }
                    dispatch(ConfigurationChangeRequested updatedConfig))

                "OnSort"
                => Action<DataGridColumnSortEventArgs<Value>>(fun (args: DataGridColumnSortEventArgs<Value>) ->
                    let colId = args.Column.Property

                    let sortCriterion =
                        if args.SortOrder.HasValue then
                            let dir = if args.SortOrder.Value = SortOrder.Ascending then Ascending else Descending

                            Some
                                {
                                    Field = colId
                                    Direction = dir
                                    Priority = 1
                                }
                        else
                            None

                    dispatch(SortChanged sortCriterion))

                "OnFilter"
                => Action<DataGridColumnFilterEventArgs<Value>>(fun (args: DataGridColumnFilterEventArgs<Value>) ->
                    let colId = args.Column.Property

                    let filterValStr =
                        if isNull args.FilterValue then
                            None
                        else
                            let s = string args.FilterValue
                            if String.IsNullOrWhiteSpace s then None else Some s

                    let op =
                        match args.FilterOperator with
                        | Radzen.FilterOperator.Equals -> FilterOperator.Equals
                        | Radzen.FilterOperator.NotEquals -> FilterOperator.NotEquals
                        | Radzen.FilterOperator.GreaterThan -> FilterOperator.GreaterThan
                        | Radzen.FilterOperator.GreaterThanOrEquals -> FilterOperator.GreaterThanOrEqual
                        | Radzen.FilterOperator.LessThan -> FilterOperator.LessThan
                        | Radzen.FilterOperator.LessThanOrEquals -> FilterOperator.LessThanOrEqual
                        | Radzen.FilterOperator.Contains -> FilterOperator.Contains
                        | Radzen.FilterOperator.IsEmpty -> FilterOperator.IsEmpty
                        | Radzen.FilterOperator.IsNotEmpty -> FilterOperator.IsNotEmpty
                        | _ -> FilterOperator.Contains

                    let filterCriterion =
                        match filterValStr with
                        | Some v ->
                            Some
                                {
                                    Field = colId
                                    Operator = op
                                    Value = Some v
                                }
                        | None -> None

                    dispatch(FilterChanged(colId, filterCriterion)))
            }
        }
    }
