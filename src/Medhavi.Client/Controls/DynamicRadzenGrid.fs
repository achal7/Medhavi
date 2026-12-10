namespace Medhavi.Client.Controls

open System
open Radzen
open Medhavi.Client.ViewComposition.Schema

module DynamicGridColumn =

    type FooterOptionItem =
        {
            Key: string
            Label: string
            Icon: string
            FormattedValue: string
            IsActive: bool
        }

    type FooterDefinition =
        {
            DisplayText: string
            Tooltip: string
            IsHidden: bool
            Aggregation: FooterAggregation option
            FormatString: string option
            Options: FooterOptionItem list
        }

    type Definition =
        {
            Key: string
            Title: string
            ValueType: Type
            FormatString: string option
            Width: string option
            TextAlign: TextAlign
            Sortable: bool
            Filterable: bool
            Groupable: bool
            Frozen: bool
            Visible: bool
            RenderHint: string option
            Footer: FooterDefinition option
        }

    let create (key: string) (title: string) (valueType: Type) : Definition =
        {
            Key = key
            Title = title
            ValueType = valueType
            FormatString = None
            Width = None
            TextAlign = TextAlign.Left
            Sortable = true
            Filterable = true
            Groupable = true
            Frozen = false
            Visible = true
            RenderHint = None
            Footer = None
        }

    let withFormat (formatString: string) (definition: Definition) : Definition =
        { definition with
            FormatString = Some formatString
        }

    let withWidth (width: string) (definition: Definition) : Definition = { definition with Width = Some width }

    let withTextAlign (textAlign: TextAlign) (definition: Definition) : Definition =
        { definition with
            TextAlign = textAlign
        }

    let frozen (definition: Definition) : Definition = { definition with Frozen = true }

    let withSortable (sortable: bool) (definition: Definition) : Definition = { definition with Sortable = sortable }

    let withFilterable (filterable: bool) (definition: Definition) : Definition =
        { definition with
            Filterable = filterable
        }

    let withGroupable (groupable: bool) (definition: Definition) : Definition =
        { definition with
            Groupable = groupable
        }

    let withVisible (visible: bool) (definition: Definition) : Definition = { definition with Visible = visible }

open System.Collections.Generic

module DynamicGridRow =

    type Value = IDictionary<string, obj>

    let create (values: (string * obj) list) : Value =
        let row = Dictionary<string, obj>()
        values |> List.iter(fun (key: string, value: obj) -> row.Add(key, value))
        row :> IDictionary<string, obj>

module GridAggregation =

    open System.Globalization
    open DynamicGridRow

    let tryBoxedDecimal (value: obj) : decimal option =
        match value with
        | null -> None
        | :? decimal as d -> Some d
        | :? int as i -> Some(decimal i)
        | :? int64 as i -> Some(decimal i)
        | :? int16 as i -> Some(decimal i)
        | :? uint32 as i -> Some(decimal i)
        | :? byte as b -> Some(decimal b)
        | :? float as f when not(Double.IsNaN f || Double.IsInfinity f) -> Some(decimal f)
        | :? float32 as f when not(Single.IsNaN f || Single.IsInfinity f) -> Some(decimal f)
        | _ -> None

    let aggregationKey (agg: FooterAggregation) : string =
        match agg with
        | Sum -> "Sum"
        | Average -> "Average"
        | Min -> "Min"
        | Max -> "Max"
        | Count -> "Count"
        | Label text -> $"Label:{text}"

    let aggregationLabel (agg: FooterAggregation) : string =
        match agg with
        | Sum -> "Sum"
        | Average -> "Avg"
        | Min -> "Min"
        | Max -> "Max"
        | Count -> "Count"
        | Label text -> text

    let aggregationIcon (agg: FooterAggregation) : string =
        match agg with
        | Sum -> "functions"
        | Average -> "analytics"
        | Min -> "arrow_downward"
        | Max -> "arrow_upward"
        | Count -> "tag"
        | Label _ -> "label"

    let tryParseAggregation
        (allowed: FooterAggregation list)
        (defaultAgg: FooterAggregation)
        (key: string)
        : FooterAggregation option =
        if key = "Hidden" then
            None
        else
            (defaultAgg :: allowed)
            |> List.tryFind(fun agg -> aggregationKey agg = key)
            |> Option.orElse(Some defaultAgg)

    let computeRawValue
        (culture: IFormatProvider)
        (formatOpt: string option)
        (agg: FooterAggregation)
        (rowCount: int)
        (values: decimal list)
        : string =
        if rowCount <= 0 then
            match agg with
            | Label text -> text
            | _ -> "-"
        else
            let formatDecimal (defaultFmt: string) (d: decimal) =
                let fmt = formatOpt |> Option.defaultValue defaultFmt
                d.ToString(fmt, culture)

            match agg with
            | Label text -> text
            | Count -> rowCount.ToString("N0", culture)
            | Sum -> if List.isEmpty values then "-" else List.sum values |> formatDecimal "N0"
            | Average -> if List.isEmpty values then "-" else List.average values |> formatDecimal "N2"
            | Min -> if List.isEmpty values then "-" else List.min values |> formatDecimal "N0"
            | Max -> if List.isEmpty values then "-" else List.max values |> formatDecimal "N0"

    let formatDisplayText (agg: FooterAggregation) (rawValue: string) : string =
        if rawValue = "-" then
            "-"
        else
            match agg with
            | Label _ -> rawValue
            | _ -> $"{aggregationLabel agg}: {rawValue}"

    let rec flattenGroupRows (gr: GroupResult) : Value list =
        if isNull(box gr) then
            []
        else
            let directRows =
                if isNull gr.Items then
                    []
                else
                    gr.Items
                    |> Seq.cast<obj>
                    |> Seq.choose(fun item ->
                        match item with
                        | :? Value as row -> Some row
                        | _ -> None)
                    |> Seq.toList

            let subRows =
                if isNull gr.Subgroups then
                    []
                else
                    gr.Subgroups |> Seq.collect flattenGroupRows |> Seq.toList

            directRows @ subRows

    let computeGroupFooterText
        (culture: IFormatProvider)
        (columnKey: string)
        (formatOpt: string option)
        (agg: FooterAggregation)
        (group: Group)
        : string =
        if isNull(box group) || isNull(box group.Data) then
            "-"
        else
            let rows = flattenGroupRows group.Data

            let values =
                rows
                |> List.choose(fun row ->
                    let mutable v: obj = null
                    if row.TryGetValue(columnKey, &v) then tryBoxedDecimal v else None)

            computeRawValue culture formatOpt agg rows.Length values |> formatDisplayText agg

open System.Globalization
open Microsoft.AspNetCore.Components
open Microsoft.AspNetCore.Components.Web
open Bolero
open Bolero.Html
open Radzen.Blazor
open DynamicGridColumn
open DynamicGridRow

type DynamicRadzenGrid() =
    inherit Component()

    let mutable lastCacheKey: obj = null

    [<Parameter>]
    member val Rows: IReadOnlyList<Value> = Array.empty<Value> :> IReadOnlyList<Value> with get, set

    [<Parameter>]
    member val CacheKey: obj = null with get, set

    [<Parameter>]
    member val DataBuilder: Func<IReadOnlyList<Value>> = null with get, set

    override this.OnParametersSet() =
        base.OnParametersSet()

        if not(isNull this.DataBuilder) && not(Unchecked.equals this.CacheKey lastCacheKey) then
            this.Rows <- this.DataBuilder.Invoke()
            lastCacheKey <- this.CacheKey

    [<Parameter>]
    member val Columns: IReadOnlyList<Definition> = Array.empty<Definition> :> IReadOnlyList<Definition> with get, set

    [<Parameter>]
    member val AllowPaging: bool = false with get, set

    [<Parameter>]
    member val PageSize: int = 50 with get, set

    [<Parameter>]
    member val AllowSorting: bool = true with get, set

    [<Parameter>]
    member val AllowFiltering: bool = true with get, set

    [<Parameter>]
    member val AllowGrouping: bool = true with get, set

    [<Parameter>]
    member val AllowVirtualization: bool = false with get, set

    [<Parameter>]
    member val AllowColumnResize: bool = true with get, set

    [<Parameter>]
    member val AllowColumnPicking: bool = true with get, set

    [<Parameter>]
    member val SelectedValues: IList<Value> = (ResizeArray<Value>() :> IList<Value>) with get, set

    [<Parameter>]
    member val SelectedKeys: Set<string> = Set.empty with get, set

    [<Parameter>]
    member val ActiveSortField: string option = None with get, set

    [<Parameter>]
    member val ActiveSortDirection: string option = None with get, set

    [<Parameter>]
    member val SelectedKey: string option = None with get, set

    [<Parameter>]
    member val KeyColumnId: string option = None with get, set

    [<Parameter>]
    member val SelectionMode: DataGridSelectionMode = DataGridSelectionMode.Single with get, set

    [<Parameter>]
    member val AllowRowSelectOnRowClick: bool = true with get, set

    [<Parameter>]
    member val FormatProvider: IFormatProvider = CultureInfo.CurrentCulture with get, set

    [<Parameter>]
    member val Density: Radzen.Density = Radzen.Density.Compact with get, set

    [<Parameter>]
    member val OnRowSelected: Action<Value> = null with get, set

    [<Parameter>]
    member val OnMultiSelectionChanged: Action<string list> = null with get, set

    [<Parameter>]
    member val OnSort: Action<DataGridColumnSortEventArgs<Value>> = null with get, set

    [<Parameter>]
    member val OnFilter: Action<DataGridColumnFilterEventArgs<Value>> = null with get, set

    [<Parameter>]
    member val CellTemplates: IDictionary<string, Func<obj, Node>> = null with get, set

    [<Parameter>]
    member val HeaderContent: Node option = None with get, set

    [<Parameter>]
    member val OnFooterOptionSelected: Action<string * string> = null with get, set

    [<Inject>]
    member val ContextMenuService: ContextMenuService = Unchecked.defaultof<ContextMenuService> with get, set

    member private this.TryGetRowKey(row: Value) : string option =
        match this.KeyColumnId with
        | Some kc when not(isNull(box row)) ->
            let mutable v: obj = null

            if row.TryGetValue(kc, &v) && not(isNull v) then
                let s = string v
                if String.IsNullOrWhiteSpace s then None else Some s
            else
                None
        | _ -> None

    member private this.IsRowHighlighted(row: Value) : bool =
        match this.TryGetRowKey row with
        | Some key ->
            let isFocused =
                match this.SelectedKey with
                | Some k when not(String.IsNullOrEmpty k) -> k = key
                | _ -> false

            let isChecked = this.SelectionMode = DataGridSelectionMode.Multiple && Set.contains key this.SelectedKeys

            isFocused || isChecked
        | None -> false

    member private this.ToggleRowKey (key: string) (isSelected: bool) : unit =
        if not(isNull this.OnMultiSelectionChanged) then
            let nextKeys =
                if isSelected then
                    Set.add key this.SelectedKeys
                else
                    Set.remove key this.SelectedKeys

            this.OnMultiSelectionChanged.Invoke(Set.toList nextKeys)

    member private this.ToggleSelectAll(selectAll: Nullable<bool>) : unit =
        if not(isNull this.OnMultiSelectionChanged) then
            let nextKeys =
                if selectAll.HasValue && selectAll.Value then
                    this.Rows |> Seq.choose this.TryGetRowKey |> Seq.distinct |> Seq.toList
                else
                    []

            this.OnMultiSelectionChanged.Invoke(nextKeys)

    member private this.RenderSelectionColumn() : Node =
        let visibleKeys = this.Rows |> Seq.choose this.TryGetRowKey |> Seq.distinct |> Seq.toList

        let headerValue =
            if List.isEmpty visibleKeys || Set.isEmpty this.SelectedKeys then
                Nullable false
            elif visibleKeys |> List.forall(fun k -> Set.contains k this.SelectedKeys) then
                Nullable true
            else
                Nullable()

        comp<RadzenDataGridColumn<Value>> {
            "Width" => "46px"
            "Sortable" => false
            "Filterable" => false
            "Groupable" => false
            "Pickable" => false
            "Resizable" => false
            "Reorderable" => false
            "Frozen" => true
            "TextAlign" => TextAlign.Center

            attr.fragment
                "HeaderTemplate"
                (div {
                    attr.style "display: flex; align-items: center; justify-content: center; width: 100%;"
                    on.stopPropagation "click" true

                    comp<RadzenCheckBox<Nullable<bool>>> {
                        "TriState" => false
                        "Value" => headerValue
                        attr.callback "ValueChanged" (fun (v: Nullable<bool>) -> this.ToggleSelectAll v)
                    }
                })

            attr.fragmentWith "Template" (fun (row: Value) ->
                let rowKeyOpt = this.TryGetRowKey row
                let isSelected = rowKeyOpt |> Option.exists(fun k -> Set.contains k this.SelectedKeys)

                div {
                    attr.style "display: flex; align-items: center; justify-content: center; width: 100%;"
                    on.stopPropagation "click" true

                    comp<RadzenCheckBox<bool>> {
                        "TriState" => false
                        "Value" => isSelected

                        attr.callback "ValueChanged" (fun (checkedVal: bool) ->
                            match rowKeyOpt with
                            | Some k -> this.ToggleRowKey k checkedVal
                            | None -> ())
                    }
                })
        }

    member private this.JustifyForAlign(align: TextAlign) : string =
        match align with
        | TextAlign.Right -> "flex-end"
        | TextAlign.Center -> "center"
        | _ -> "flex-start"

    member private this.OpenFooterMenu (args: MouseEventArgs) (columnKey: string) (footer: FooterDefinition) : unit =
        if
            not(isNull(box this.ContextMenuService))
            && not(isNull this.OnFooterOptionSelected)
            && not(List.isEmpty footer.Options)
        then
            let items = ResizeArray<ContextMenuItem>()

            for opt in footer.Options do
                let item = ContextMenuItem()
                let activePrefix = if opt.IsActive then "✓ " else ""
                item.Text <- $"{activePrefix}{opt.Label}: {opt.FormattedValue}"
                item.Icon <- opt.Icon
                item.Value <- box opt.Key
                items.Add item

            let hideItem = ContextMenuItem()
            hideItem.Text <- if footer.IsHidden then "Show Footer (Default)" else "Hide Footer"
            hideItem.Icon <- if footer.IsHidden then "visibility" else "visibility_off"
            hideItem.Value <- box(if footer.IsHidden then "Default" else "Hidden")
            items.Add hideItem

            this.ContextMenuService.Open(
                args,
                items,
                Action<MenuItemEventArgs>(fun e ->
                    this.ContextMenuService.Close()

                    if not(isNull(box e)) then
                        match e.Value with
                        | :? string as selectedKey -> this.OnFooterOptionSelected.Invoke(columnKey, selectedKey)
                        | _ -> ())
            )

    member private this.FormatValue (formatString: string option) (value: obj) : string =
        if isNull value then
            String.Empty
        else
            match formatString, value with
            | Some format, (:? IFormattable as formattable) -> formattable.ToString(format, this.FormatProvider)
            | _, (:? DateTime as dateTime) -> dateTime.ToString("yyyy-MM-dd", this.FormatProvider)
            | _, (:? DateTimeOffset as dateTimeOffset) -> dateTimeOffset.ToString("yyyy-MM-dd", this.FormatProvider)
            | _ -> Convert.ToString(value, this.FormatProvider)

    member private this.RenderColumn(definition: Definition) : Node =
        let isSorted =
            match this.ActiveSortField with
            | Some field when field = definition.Key ->
                if this.ActiveSortDirection = Some "Descending" then
                    Nullable SortOrder.Descending
                else
                    Nullable SortOrder.Ascending
            | _ -> Nullable()

        comp<RadzenDataGridColumn<Value>> {
            "Property" => definition.Key
            "GroupProperty" => $@"it[""{definition.Key}""]"
            "Title" => definition.Title
            "Type" => definition.ValueType
            "Sortable" => definition.Sortable
            "Filterable" => definition.Filterable
            "Groupable" => definition.Groupable
            "Frozen" => definition.Frozen
            "TextAlign" => definition.TextAlign
            "Visible" => definition.Visible
            "Pickable" => true
            "ColumnPickerTitle" => definition.Title
            "SortOrder" => isSorted

            match definition.Width with
            | Some width -> "Width" => width
            | None -> attr.empty()

            let renderContent (row: Value) =
                let mutable value: obj = null

                let contentNode =
                    match definition.RenderHint with
                    | Some hint when not(isNull this.CellTemplates) && this.CellTemplates.ContainsKey(hint) ->
                        let templateFunc = this.CellTemplates.[hint]

                        if row.TryGetValue(definition.Key, &value) then
                            templateFunc.Invoke(value)
                        else
                            Bolero.Html.empty()
                    | _ ->
                        if row.TryGetValue(definition.Key, &value) then
                            text(this.FormatValue definition.FormatString value)
                        else
                            text String.Empty

                let minHeightStyle =
                    if this.Density = Radzen.Density.Compact then
                        "min-height: 18px;"
                    else
                        "min-height: 24px;"

                div {
                    attr.style("width: 100%; height: 100%; " + minHeightStyle + " display: flex; align-items: center;")
                    contentNode
                }

            attr.fragmentWith "Template" (fun (row: Value) -> renderContent row)

            match definition.Footer with
            | Some footer ->
                let justify = this.JustifyForAlign definition.TextAlign
                let hasMenu = not(List.isEmpty footer.Options)

                attr.fragment
                    "FooterTemplate"
                    (div {
                        attr.style(
                            $"width: 100%%; display: flex; align-items: center; justify-content: {justify}; gap: 4px; "
                            + "font-weight: 600; font-variant-numeric: tabular-nums; font-size: 12px; "
                            + (if footer.IsHidden then
                                   "color: var(--rz-text-secondary-color); opacity: 0.7; "
                               else
                                   "color: var(--rz-text-title-color); ")
                            + (if hasMenu then "cursor: pointer; user-select: none;" else "")
                        )

                        attr.title footer.Tooltip

                        if hasMenu then
                            on.click(fun (e: MouseEventArgs) -> this.OpenFooterMenu e definition.Key footer)
                        else
                            attr.empty()

                        span { text(if footer.IsHidden then "Summary" else footer.DisplayText) }

                        if hasMenu then
                            span {
                                attr.``class`` "rzi"
                                attr.style "font-size: 14px; opacity: 0.75;"
                                text "arrow_drop_down"
                            }
                        else
                            empty()
                    })

                match footer.Aggregation with
                | Some agg when not footer.IsHidden ->
                    attr.fragmentWith "GroupFooterTemplate" (fun (group: Group) ->
                        let groupText =
                            GridAggregation.computeGroupFooterText
                                this.FormatProvider
                                definition.Key
                                footer.FormatString
                                agg
                                group

                        div {
                            attr.style
                                $"width: 100%%; display: flex; align-items: center; justify-content: {justify}; font-weight: 600; font-variant-numeric: tabular-nums; font-size: 11px; color: var(--rz-text-secondary-color);"

                            text groupText
                        })
                | _ -> attr.empty()
            | None -> attr.empty()
        }

    override this.Render() =
        div {
            attr.style "width: 100%; height: 100%; min-height: 0;"

            comp<RadzenDataGrid<Value>> {
                "Data" => this.Rows
                "Count" => this.Rows.Count
                "AllowPaging" => this.AllowPaging
                "PageSize" => this.PageSize
                "AllowSorting" => this.AllowSorting
                "AllowFiltering" => this.AllowFiltering
                "AllowGrouping" => this.AllowGrouping
                "AllGroupsExpanded" => Nullable true
                "GroupPanelText" => "Drop column header to group"
                "AllowVirtualization" => (this.AllowVirtualization && not this.AllowGrouping)
                "AllowRowSelectOnRowClick" => this.AllowRowSelectOnRowClick
                "AllowColumnResize" => this.AllowColumnResize
                "AllowColumnPicking" => this.AllowColumnPicking
                "Value" => this.SelectedValues
                "SelectionMode" => this.SelectionMode
                "FilterCaseSensitivity" => FilterCaseSensitivity.CaseInsensitive
                "Density" => this.Density
                "Responsive" => true
                "Style" => "width: 100%; height: 100%; min-height: 0;"

                "RowRender"
                => Action<RowRenderEventArgs<Value>>(fun args ->
                    if not(isNull(box args.Data)) && this.IsRowHighlighted args.Data then
                        let existingClass =
                            if args.Attributes.ContainsKey("class") then
                                string args.Attributes.["class"] + " "
                            else
                                ""

                        args.Attributes.["class"] <- existingClass + "rz-state-highlight"

                        let existingStyle =
                            if args.Attributes.ContainsKey("style") then
                                string args.Attributes.["style"] + "; "
                            else
                                ""

                        args.Attributes.["style"] <-
                            existingStyle
                            + "background-color: var(--rz-primary-lighter) !important; color: var(--rz-primary-dark) !important; font-weight: 600;")

                "CellRender"
                => Action<DataGridCellRenderEventArgs<Value>>(fun args ->
                    if not(isNull(box args.Data)) && this.IsRowHighlighted args.Data then
                        let existingStyle =
                            if args.Attributes.ContainsKey("style") then
                                string args.Attributes.["style"] + "; "
                            else
                                ""

                        args.Attributes.["style"] <-
                            existingStyle
                            + "background-color: var(--rz-primary-lighter) !important; color: var(--rz-primary-dark) !important; font-weight: 600;")

                "LoadData" => EventCallback.Factory.Create<LoadDataArgs>(obj(), Action<LoadDataArgs>(fun _ -> ()))

                "RowSelect"
                => EventCallback.Factory.Create<Value>(
                    this,
                    Action<Value>(fun row ->
                        if this.SelectionMode = DataGridSelectionMode.Single && not(isNull this.OnRowSelected) then
                            this.OnRowSelected.Invoke(row))
                )

                "RowClick"
                => EventCallback.Factory.Create<DataGridRowMouseEventArgs<Value>>(
                    this,
                    Action<DataGridRowMouseEventArgs<Value>>(fun args ->
                        if
                            this.SelectionMode = DataGridSelectionMode.Multiple
                            && not this.AllowRowSelectOnRowClick
                            && not(isNull this.OnRowSelected)
                            && not(isNull(box args.Data))
                        then
                            this.OnRowSelected.Invoke(args.Data))
                )

                "CellClick"
                => EventCallback.Factory.Create<DataGridCellMouseEventArgs<Value>>(
                    this,
                    Action<DataGridCellMouseEventArgs<Value>>(fun _ -> ())
                )

                "RowDeselect" => EventCallback.Factory.Create<Value>(this, Action<Value>(fun _ -> ()))

                "ValueChanged" => EventCallback.Factory.Create<IList<Value>>(this, Action<IList<Value>>(fun _ -> ()))

                "Sort"
                => EventCallback.Factory.Create<DataGridColumnSortEventArgs<Value>>(
                    this,
                    Action<DataGridColumnSortEventArgs<Value>>(fun args ->
                        if not(isNull this.OnSort) then
                            this.OnSort.Invoke(args))
                )

                "Filter"
                => EventCallback.Factory.Create<DataGridColumnFilterEventArgs<Value>>(
                    this,
                    Action<DataGridColumnFilterEventArgs<Value>>(fun args ->
                        if not(isNull this.OnFilter) then
                            this.OnFilter.Invoke(args))
                )

                attr.fragment
                    "Columns"
                    (concat {
                        if this.SelectionMode = DataGridSelectionMode.Multiple then
                            this.RenderSelectionColumn()

                        forEach this.Columns this.RenderColumn
                    })

                match this.HeaderContent with
                | Some headerNode -> attr.fragment "HeaderTemplate" headerNode
                | None -> attr.empty()
            }
        }
