module Medhavi.Client.ViewSurfaceTests

open System.Globalization
open Medhavi.Client.Registries
open Medhavi.Client.Rendering
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.Shells
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ViewComposition.Schema
open Medhavi.Client.ViewComposition.Geometry
open Medhavi.Client.ViewComposition.Session
open Medhavi.Client.ViewComposition.Layout
open Medhavi.Client.Components
open Medhavi.Client.Controls
open Medhavi.Client.ActionExecution
open Medhavi.Client.ViewComposition.Data
open Medhavi.Client.Supply.Inventory
open Medhavi.Client.Supply.Capacity
open Medhavi.Client.Supply.SupplyOrders
open Medhavi.Client.Supply.ChangeSensing
open Medhavi.Contracts.Client


    // ==================================================================
    // Fixtures
    // ==================================================================
    let private defId = ComponentDefId.literal "demand-grid"
    let private schemaId = SchemaDefId.literal "demand-schema"
    let private storeId = DataStoreId.literal "demand-store"
    let private culture = CultureInfo.InvariantCulture

    let private hints =
        { DashboardRenderHints.RowHeight = 80
          Gap = 8 }

    let private noopDispatch (_: ViewSurfaceMsg) = ()
    let private noopAdapterError (_: LayoutAdapterError) = ()

    let private testDefinition: ComponentDefinition =
        { Id = defId
          DisplayName = "Demand Grid"
          Icon = "grid"
          Category = DataDisplay
          RequiredSchemaCapabilities = [ "Tabular" ]
          DefaultGridSpan = GridSpan.literal 4 4
          DefaultSchemaId = Some schemaId
          DefaultStoreId = Some storeId
          IsResizable = true
          IsDraggable = true
          SelectionMode = SelectionMode.SingleSelection }

    let private testSchema: SchemaDefinition =
        { Id = schemaId
          DisplayName = "Demand Schema"
          Capabilities = [ "Tabular" ]
          SupportedActions = []
          Actions = []
          Columns = []
          DefaultSort = None
          DefaultFilters = [] }

    let private incompatibleSchema: SchemaDefinition =
        { testSchema with
            Capabilities = [ "TimeSeries" ] }

    let private testRuntime: ComponentRuntime = { Render = fun _ _ -> Bolero.Html.text "rendered" }

    let private testRegistration: ComponentRegistration =
        { Definition = testDefinition
          Schema = testSchema
          Runtime = testRuntime }

    let private testVC: ViewComponent =
        { ComponentDefId = defId
          Binding =
            { StoreId = storeId
              SchemaDefId = schemaId }
          Configuration =
            { LocalFilters = []
              Parameters = Map.empty }
          Title = None
          Icon = None }

    let private componentRegistry =
        match ComponentRegistry.ofList [ testRegistration ] with
        | Ok r -> r
        | Error _ -> failwith "reg"

    let private schemaRegistry =
        match SchemaRegistry.ofList [ testSchema ] with
        | Ok r -> r
        | Error _ -> failwith "schema"

    let private incompatibleSchemaRegistry =
        match SchemaRegistry.ofList [ incompatibleSchema ] with
        | Ok r -> r
        | Error _ -> failwith "inc"

    // ==================================================================
    // R2.2 Resolution Tests
    // ==================================================================
    let private testR1MissingComponentDef () =
        let unknownVC =
            { testVC with
                ComponentDefId = ComponentDefId.literal "missing" }

        match ComponentResolver.resolve componentRegistry schemaRegistry unknownVC with
        | Error(ComponentResolver.ComponentNotRegistered _) -> true
        | _ -> false

    let private testR2MissingSchemaDef () =
        let unknownVC =
            { testVC with
                Binding =
                    { testVC.Binding with
                        SchemaDefId = SchemaDefId.literal "missing" } }

        match ComponentResolver.resolve componentRegistry schemaRegistry unknownVC with
        | Error(ComponentResolver.SchemaNotRegistered _) -> true
        | _ -> false

    let private testR3IncompatibleBinding () =
        match ComponentResolver.resolve componentRegistry incompatibleSchemaRegistry testVC with
        | Error(ComponentResolver.IncompatibleBinding errs) ->
            errs
            |> List.exists (function
                | MissingCapability("Tabular", _) -> true
                | _ -> false)
        | _ -> false

    let private testR4ValidResolution () =
        match ComponentResolver.resolve componentRegistry schemaRegistry testVC with
        | Ok(reg, schema) -> reg.Definition.Id = defId && schema.Id = schemaId
        | _ -> false

    let private testR5SchemaExtensionMonotonicity () =
        let extSchema =
            { testSchema with
                Capabilities = [ "Tabular"; "FutureCapability" ] }

        let extReg =
            match SchemaRegistry.ofList [ extSchema ] with
            | Ok r -> r
            | _ -> failwith "ext"

        match ComponentResolver.resolve componentRegistry extReg testVC with
        | Ok _ -> true
        | Error _ -> false

    // ==================================================================
    // R2.3 Context Construction Tests
    // ==================================================================
    let private testC5MissingDataStateDefaultsToIdle () =
        let id = ViewComponentId.literal "A"

        let renderState: ViewRenderState =
            { State =
                { Title = "T"
                  Components = Map.ofList [ (id, testVC) ]
                  Layout = Single id
                  SharedContext = None }
              DataStates = Map.empty
              Selections = Map.empty
              MultiSelections = Map.empty }

        let ctx = ComponentResolver.buildContext id testVC testDefinition testSchema renderState Map.empty culture Density.Compact
        ctx.DataState = Idle && ctx.Selection = None && ctx.SelectedKeys = []

    // ==================================================================
    // R2.1 Topology Tests
    // Note: Container topologies (Dashboard, Split, Tabbed) defer child
    // evaluation into Blazor RenderFragment delegates. Pure unit tests
    // cannot observe side-effects inside deferred delegates. We verify
    // that the interpreter successfully produces a Node description
    // without throwing, respecting the presentation boundary.
    // ==================================================================

    let private recordingLeaf () : (ViewComponentId -> Bolero.Node) * (unit -> ViewComponentId list) =
        let mutable called: ViewComponentId list = []

        let leaf id =
            called <- id :: called
            Bolero.Html.empty()

        let read () = List.rev called
        leaf, read

    // L1: Empty layout does not invoke leaf (no deferred children)
    let private testL1EmptyDoesNotInvokeLeaf () =
        let leaf, read = recordingLeaf()
        let _ = LayoutInterpreter.render hints false leaf noopDispatch noopAdapterError Empty
        read() = []

    // L2: Single layout invokes leaf eagerly (no comp<T> container)
    let private testL2SingleInvokesLeaf () =
        let leaf, read = recordingLeaf()
        let id = ViewComponentId.literal "A"
        let _ = LayoutInterpreter.render hints false leaf noopDispatch noopAdapterError (LayoutDefinition.Single id)
        read() = [ id ]

    // L3: Split successfully interprets both branches to a presentation description
    let private testL3SplitInterpretsSuccessfully () =
        let leaf _ = Bolero.Html.empty()
        let idA = ViewComponentId.literal "A"
        let idB = ViewComponentId.literal "B"
        let layout = Split(SplitDirection.Horizontal, Single idA, Single idB, SplitRatio.literal 0.5m)

        try
            let _ = LayoutInterpreter.render hints false leaf noopDispatch noopAdapterError layout
            true
        with _ ->
            false

    // L4: Dashboard successfully interprets all tiles to a presentation description
    let private testL4DashboardInterpretsSuccessfully () =
        let leaf _ = Bolero.Html.empty()
        let idA = ViewComponentId.literal "A"
        let idB = ViewComponentId.literal "B"
        let dims = GridDimensions.literal 12 12
        let tiles = Map.ofList [ idA, TilePosition.literal 1 1 4 4; idB, TilePosition.literal 5 1 4 4 ]

        try
            let _ = LayoutInterpreter.render hints false leaf noopDispatch noopAdapterError (Dashboard(dims, tiles))
            true
        with _ ->
            false

    // L5: Tabbed successfully interprets all tabs to a presentation description
    let private testL5TabbedInterpretsSuccessfully () =
        let leaf _ = Bolero.Html.empty()
        let idA = ViewComponentId.literal "A"
        let idB = ViewComponentId.literal "B"

        let layout =
            Tabbed
                [ { Id = TabId.literal "T1"
                    Label = "t1"
                    Content = Single idA }
                  { Id = TabId.literal "T2"
                    Label = "t2"
                    Content = Single idB } ]

        try
            let _ = LayoutInterpreter.render hints false leaf noopDispatch noopAdapterError layout
            true
        with _ ->
            false

    // ==================================================================
    // Supply Foundation Workbench Validation
    // ==================================================================
    let private testInventoryWorkbenchResolves () =
        let vc: ViewComponent =
            { ComponentDefId = InventoryGrid.definitionId
              Binding =
                { StoreId = InventoryGrid.storeId
                  SchemaDefId = InventoryGrid.schemaId }
              Configuration = { LocalFilters = []; Parameters = Map.empty }
              Title = None
              Icon = None }
        match ComponentResolver.resolve ComponentCatalog.components ComponentCatalog.schemas vc with
        | Ok _ -> true
        | Error _ -> false

    let private testCapacityWorkbenchResolves () =
        let vc: ViewComponent =
            { ComponentDefId = CapacityGrid.definitionId
              Binding =
                { StoreId = CapacityGrid.storeId
                  SchemaDefId = CapacityGrid.schemaId }
              Configuration = { LocalFilters = []; Parameters = Map.empty }
              Title = None
              Icon = None }
        match ComponentResolver.resolve ComponentCatalog.components ComponentCatalog.schemas vc with
        | Ok _ -> true
        | Error _ -> false

    let private testSupplyWorkbenchResolves () =
        let vc: ViewComponent =
            { ComponentDefId = SupplyGrid.definitionId
              Binding =
                { StoreId = SupplyGrid.storeId
                  SchemaDefId = SupplyGrid.schemaId }
              Configuration = { LocalFilters = []; Parameters = Map.empty }
              Title = None
              Icon = None }
        match ComponentResolver.resolve ComponentCatalog.components ComponentCatalog.schemas vc with
        | Ok _ -> true
        | Error _ -> false

    let private testSupplyChangeSensingResolves () =
        let vc: ViewComponent =
            { ComponentDefId = SupplyChangeSensingGrid.definitionId
              Binding =
                { StoreId = SupplyChangeSensingGrid.storeId
                  SchemaDefId = SupplyChangeSensingGrid.schemaId }
              Configuration = { LocalFilters = []; Parameters = Map.empty }
              Title = None
              Icon = None }
        match ComponentResolver.resolve ComponentCatalog.components ComponentCatalog.schemas vc with
        | Ok _ -> true
        | Error _ -> false

    let private testMultiSelectionContextPropagation () =
        let id = ViewComponentId.literal "demand-comp"

        let renderState: ViewRenderState =
            { State =
                { Title = "T"
                  Components = Map.ofList [ (id, testVC) ]
                  Layout = Single id
                  SharedContext = None }
              DataStates = Map.empty
              Selections = Map.ofList [ (id, Some "D-1") ]
              MultiSelections = Map.ofList [ (id, [ "D-1"; "D-2" ]) ] }

        let ctx = ComponentResolver.buildContext id testVC testDefinition testSchema renderState Map.empty culture Density.Compact
        ctx.Selection = Some "D-1" && ctx.SelectedKeys = [ "D-1"; "D-2" ]

    let private testSchemaFooterValidation () =
        let badSchema: SchemaDefinition =
            { testSchema with
                Columns =
                    [ { ColumnId = "Name"
                        PropertyName = Some "Name"
                        Title = "Name"
                        DefaultOrder = 0
                        DefaultWidthInPixels = None
                        DefaultVisible = true
                        DefaultPinned = false
                        Sortable = true
                        Filterable = true
                        Groupable = true
                        FilterValueKind = Some Medhavi.Client.ViewComposition.Context.Text
                        UserConfigurable = true
                        RenderHint = None
                        Alignment = Left
                        CellType = TextType
                        IsKey = true
                        FormatString = None
                        Footer = Some ColumnFooterConfig.sum } ] }

        match SchemaValidation.validate badSchema with
        | Medhavi.Common.Validation.Invalid errs ->
            errs
            |> List.exists (function
                | InvalidFooterAggregation("Name", TextType, Sum) -> true
                | _ -> false)
        | Medhavi.Common.Validation.Valid _ -> false

    let private testFooterAggregationEmptyAndPopulated () =
        let qtyCol: SchemaColumnDefinition =
            { ColumnId = "Qty"
              PropertyName = Some "Qty"
              Title = "Qty"
              DefaultOrder = 0
              DefaultWidthInPixels = None
              DefaultVisible = true
              DefaultPinned = false
              Sortable = true
              Filterable = true
              Groupable = false
              FilterValueKind = Some Medhavi.Client.ViewComposition.Context.Number
              UserConfigurable = true
              RenderHint = None
              Alignment = Right
              CellType = NumberType
              IsKey = false
              FormatString = Some "N0"
              Footer = Some ColumnFooterConfig.sum }

        let keyCol: SchemaColumnDefinition =
            { qtyCol with
                ColumnId = "Id"
                PropertyName = Some "Id"
                Title = "Id"
                DefaultOrder = 1
                CellType = TextType
                Alignment = Left
                IsKey = true
                FormatString = None
                Footer = None }

        let schema: SchemaDefinition =
            { testSchema with
                Columns = [ keyCol; qtyCol ] }

        let emptyCols = UniversalGridAdapter.toDynamicColumnsWithFooters culture Map.empty [] schema
        let emptyQtyFooter = emptyCols.[0].Footer
        let emptyIsDash = emptyQtyFooter |> Option.exists (fun f -> f.DisplayText = "-")

        let rows: UniversalRow list =
            [ { Key = "1"; Cells = Map.ofList [ ("Id", TextValue "1"); ("Qty", NumberValue 100m) ] }
              { Key = "2"; Cells = Map.ofList [ ("Id", TextValue "2"); ("Qty", NumberValue 250m) ] } ]

        let sumCols = UniversalGridAdapter.toDynamicColumnsWithFooters culture Map.empty rows schema
        let sumIs350 = sumCols.[0].Footer |> Option.exists (fun f -> f.DisplayText = "Sum: 350" && f.Options.Length = 5)

        let avgParams = Map.ofList [ ("FooterAgg:Qty", StringValue "Average") ]
        let avgCols = UniversalGridAdapter.toDynamicColumnsWithFooters culture avgParams rows schema
        let avgIs175 = avgCols.[0].Footer |> Option.exists (fun f -> f.DisplayText = "Avg: 175")

        let hiddenParams = Map.ofList [ ("FooterAgg:Qty", StringValue "Hidden") ]
        let hiddenCols = UniversalGridAdapter.toDynamicColumnsWithFooters culture hiddenParams rows schema
        let hiddenOk = hiddenCols.[0].Footer |> Option.exists (fun f -> f.IsHidden && f.DisplayText = "")

        emptyIsDash && sumIs350 && avgIs175 && hiddenOk

    let private testActionHandlerTargetCombinators () =
        let mkCtx keys : ActionExecutionContext =
            { DomainServices = Unchecked.defaultof<Medhavi.Client.DomainServices>
              OriginComponentId = ViewComponentId.literal "grid-1"
              TargetKeys = keys
              Payload = NoPayload
              PlanningContext = Unchecked.defaultof<Medhavi.Client.PlanningContext> }

        let resolved = ActionHandler.resolveTargets (mkCtx [ "A"; " "; "B"; "A" ]) = [ "A"; "B" ]
        let singleNoneEmpty = ActionHandler.trySingleTarget (mkCtx []) = None
        let singleOne = ActionHandler.trySingleTarget (mkCtx [ "A" ]) = Some "A"
        let singleNoneMulti = ActionHandler.trySingleTarget (mkCtx [ "A"; "B" ]) = None

        let singleHandler =
            ActionHandler.forSingleTarget "Empty" (fun k _ ->
                System.Threading.Tasks.Task.FromResult(Ok(ActionExecutionOutcome.ExplainRequested(k, "Demand"))))

        let singleOk =
            match (singleHandler (mkCtx [ "D-1" ])).Result with
            | Ok(ActionExecutionOutcome.ExplainRequested("D-1", "Demand")) -> true
            | _ -> false

        let singleRejectMulti =
            match (singleHandler (mkCtx [ "D-1"; "D-2" ])).Result with
            | Error _ -> true
            | _ -> false

        let batchHandler =
            ActionHandler.forEachTarget
                "None selected"
                [ storeId ]
                (ActionHandler.defaultBatchSummary "item" "processed")
                (fun k _ ->
                    if k = "BAD" then System.Threading.Tasks.Task.FromResult(Error "boom")
                    else System.Threading.Tasks.Task.FromResult(Ok $"Item '{k}' processed."))

        let batchEmpty =
            match (batchHandler (mkCtx [])).Result with
            | Error "None selected" -> true
            | _ -> false

        let batchPartial =
            match (batchHandler (mkCtx [ "OK-1"; "BAD" ])).Result with
            | Ok(ActionExecutionOutcome.Completed(msg, _)) -> msg.Contains("1 item(s) processed") && msg.Contains("1 failed")
            | _ -> false

        let batchAllFail =
            match (batchHandler (mkCtx [ "BAD" ])).Result with
            | Error msg -> msg.Contains("BAD: boom")
            | _ -> false

        resolved && singleNoneEmpty && singleOne && singleNoneMulti && singleOk && singleRejectMulti && batchEmpty && batchPartial && batchAllFail

    let private testColumnPickerVisibilityResolution () =
        let colA: SchemaColumnDefinition =
            { ColumnId = "A"
              PropertyName = Some "A"
              Title = "Col A"
              DefaultOrder = 0
              DefaultWidthInPixels = None
              DefaultVisible = true
              DefaultPinned = false
              Sortable = true
              Filterable = true
              Groupable = true
              FilterValueKind = Some Medhavi.Client.ViewComposition.Context.Text
              UserConfigurable = true
              RenderHint = None
              Alignment = Left
              CellType = TextType
              IsKey = true
              FormatString = None
              Footer = None }

        let colB = { colA with ColumnId = "B"; PropertyName = Some "B"; Title = "Col B"; DefaultOrder = 1; IsKey = false; DefaultVisible = false }
        let colSys = { colA with ColumnId = "Sys"; PropertyName = Some "Sys"; Title = "Sys"; DefaultOrder = 2; IsKey = false; DefaultVisible = false; UserConfigurable = false }
        let schema = { testSchema with Columns = [ colA; colB; colSys ] }

        let defaultIds = UniversalGridAdapter.getVisibleConfigurableColumnIds Map.empty schema
        let customParams = Map.ofList [ ("VisibleColumns", StringListValue [ "B" ]) ]
        let customIds = UniversalGridAdapter.getVisibleConfigurableColumnIds customParams schema
        let cols = UniversalGridAdapter.toDynamicColumnsWithFooters culture customParams [] schema

        defaultIds = [ "A" ]
        && customIds = [ "B" ]
        && not cols.[0].Visible
        && cols.[1].Visible
        && not cols.[2].Visible

    // ==================================================================
    // Runner
    // ==================================================================
    let run () : (string * bool) list =
        [ "R2.2: missing component def -> error", testR1MissingComponentDef()
          "R2.2: missing schema def -> error", testR2MissingSchemaDef()
          "R2.2: incompatible binding -> error", testR3IncompatibleBinding()
          "R2.2: valid resolution succeeds", testR4ValidResolution()
          "R2.2: schema extension monotonicity", testR5SchemaExtensionMonotonicity()
          "R2.3: missing DataState defaults to Idle", testC5MissingDataStateDefaultsToIdle()
          "R2.1: Empty layout does not invoke leaf", testL1EmptyDoesNotInvokeLeaf()
          "R2.1: Single layout invokes leaf eagerly", testL2SingleInvokesLeaf()
          "R2.1: Split interprets successfully", testL3SplitInterpretsSuccessfully()
          "R2.1: Dashboard interprets successfully", testL4DashboardInterpretsSuccessfully()
          "R2.1: Tabbed interprets successfully", testL5TabbedInterpretsSuccessfully()
          "Supply: CA-S-003 Inventory Workbench resolves", testInventoryWorkbenchResolves()
          "Supply: CA-S-004 Capacity Workbench resolves", testCapacityWorkbenchResolves()
          "Supply: CA-S-002 Planned Order Schedule resolves", testSupplyWorkbenchResolves()
          "Supply: CA-S-009 Change Sensing resolves", testSupplyChangeSensingResolves()
          "MultiSelection: Context propagates SelectedKeys", testMultiSelectionContextPropagation()
          "Footer: SchemaValidation rejects numeric agg on TextType", testSchemaFooterValidation()
          "Footer: Empty rows show '-' and Sum/Avg/Hidden work", testFooterAggregationEmptyAndPopulated()
          "ActionHandler: TargetKeys combinators (single, batch, partial)", testActionHandlerTargetCombinators()
          "Columns: VisibleColumns overrides UserConfigurable visibility", testColumnPickerVisibilityResolution() ]

    let report () : unit =
        let results = run()
        results |> List.iter(fun (name, passed) -> printfn "[%s] %s" (if passed then "PASS" else "FAIL") name)
        let failed = results |> List.filter(not << snd) |> List.length
        printfn "ViewSurface contracts: %d/%d checks hold" (List.length results - failed) (List.length results)
