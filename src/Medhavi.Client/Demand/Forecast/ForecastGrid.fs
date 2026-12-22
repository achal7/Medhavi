module Medhavi.Client.Demand.Forecast.ForecastGrid

open System
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Geometry
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ViewComposition.Schema
open Medhavi.Client.ViewComposition.Data
open Medhavi.Client.ViewComposition.Context
open Medhavi.Client.Registries
open Medhavi.Client.Controls
open Medhavi.Client.Rendering
open Medhavi.Common.Validation
open Medhavi.Client.Components.Shared

/// Declarative metadata descriptors for Forecast Publication actions.
module ForecastActions =

    let initiateCycle: ActionDescriptor =
        { Id = ActionDefId.literal "forecast_publication.initiate_cycle"
          DisplayName = "Initiate Cycle"
          Icon = "add_circle_outline"
          Scope = GlobalScope
          ExecutionMode = Parameterized("forecast-initiate-cycle-form", "Initiate Forecast Cycle")
          RequiredRoles = [ "Planner"; "DemandAnalyst" ]
          IsPrimary = false }

    let selectChampionModel: ActionDescriptor =
        { Id = ActionDefId.literal "forecast_publication.select_champion"
          DisplayName = "Select Champion Model"
          Icon = "model_training"
          Scope = SingleEntityScope
          ExecutionMode = Parameterized("forecast-select-champion-form", "Select Champion Forecast Model")
          RequiredRoles = [ "Planner"; "DemandAnalyst" ]
          IsPrimary = false }

    let produceProjection: ActionDescriptor =
        { Id = ActionDefId.literal "forecast_publication.produce_projection"
          DisplayName = "Produce Projection"
          Icon = "timeline"
          Scope = SingleEntityScope
          ExecutionMode = Direct
          RequiredRoles = [ "Planner"; "DemandAnalyst" ]
          IsPrimary = false }

    let applyOverride: ActionDescriptor =
        { Id = ActionDefId.literal "forecast_publication.apply_override"
          DisplayName = "Apply Override"
          Icon = "edit"
          Scope = SingleEntityScope
          ExecutionMode = Parameterized("forecast-apply-override-form", "Apply Planner Forecast Override")
          RequiredRoles = [ "Planner"; "LeadPlanner" ]
          IsPrimary = false }

    let publishForecast: ActionDescriptor =
        { Id = ActionDefId.literal "forecast_publication.publish"
          DisplayName = "Publish Forecast"
          Icon = "publish"
          Scope = SingleEntityScope
          ExecutionMode = RequiresConfirmation "Publish this forecast publication to downstream planning systems?"
          RequiredRoles = [ "Planner"; "DemandAnalyst" ]
          IsPrimary = true }

    let all: ActionDescriptor list =
        [ publishForecast; initiateCycle; produceProjection; applyOverride; selectChampionModel ]

let schemaId = SchemaDefId.literal "forecast-publication-schema"
let storeId = DataStoreId.literal "forecast-publication-store"
let definitionId = ComponentDefId.literal "comp-forecast-publication"

let schema: SchemaDefinition =
    { Id = schemaId
      DisplayName = "Forecast Publications"
      Capabilities = [ "Tabular" ]
      SupportedActions = ForecastActions.all |> List.map (fun a -> a.Id)
      Actions = ForecastActions.all
      Columns =
        [ { ColumnId = "PublicationId"
            PropertyName = Some "PublicationId"
            Title = "Publication ID"
            DefaultOrder = 0
            DefaultWidthInPixels = Some 160
            DefaultVisible = true
            DefaultPinned = true
            Sortable = true
            Filterable = true
            Groupable = false
            FilterValueKind = Some Text
            UserConfigurable = true
            RenderHint = None
            Alignment = Left
            CellType = TextType
            IsKey = true
            FormatString = None
            Footer = None }
          { ColumnId = "PlanningScopeId"
            PropertyName = Some "PlanningScopeId"
            Title = "Planning Scope"
            DefaultOrder = 1
            DefaultWidthInPixels = Some 160
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = true
            FilterValueKind = Some Text
            UserConfigurable = true
            RenderHint = None
            Alignment = Left
            CellType = TextType
            IsKey = false
            FormatString = None
            Footer = None }
          { ColumnId = "HorizonStart"
            PropertyName = Some "HorizonStart"
            Title = "Horizon Start"
            DefaultOrder = 2
            DefaultWidthInPixels = Some 130
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = false
            FilterValueKind = Some FilterValueKind.DateTimeOffset
            UserConfigurable = true
            RenderHint = None
            Alignment = Left
            CellType = DateTimeType
            IsKey = false
            FormatString = Some "yyyy-MM-dd"
            Footer = None }
          { ColumnId = "HorizonEnd"
            PropertyName = Some "HorizonEnd"
            Title = "Horizon End"
            DefaultOrder = 3
            DefaultWidthInPixels = Some 130
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = false
            FilterValueKind = Some FilterValueKind.DateTimeOffset
            UserConfigurable = true
            RenderHint = None
            Alignment = Left
            CellType = DateTimeType
            IsKey = false
            FormatString = Some "yyyy-MM-dd"
            Footer = None }
          { ColumnId = "VersionNumber"
            PropertyName = Some "VersionNumber"
            Title = "Version"
            DefaultOrder = 4
            DefaultWidthInPixels = Some 90
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = false
            FilterValueKind = Some Number
            UserConfigurable = true
            RenderHint = None
            Alignment = Right
            CellType = NumberType
            IsKey = false
            FormatString = Some "N0"
            Footer = None }
          { ColumnId = "ConfidenceIndex"
            PropertyName = Some "ConfidenceIndex"
            Title = "Confidence Index"
            DefaultOrder = 5
            DefaultWidthInPixels = Some 130
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = false
            FilterValueKind = Some Number
            UserConfigurable = true
            RenderHint = None
            Alignment = Right
            CellType = NumberType
            IsKey = false
            FormatString = Some "P1"
            Footer = None }
          { ColumnId = "CompletenessScore"
            PropertyName = Some "CompletenessScore"
            Title = "Completeness"
            DefaultOrder = 6
            DefaultWidthInPixels = Some 120
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = false
            FilterValueKind = Some Number
            UserConfigurable = true
            RenderHint = None
            Alignment = Right
            CellType = NumberType
            IsKey = false
            FormatString = Some "P1"
            Footer = None }
          { ColumnId = "ChampionModelId"
            PropertyName = Some "ChampionModelId"
            Title = "Champion Model"
            DefaultOrder = 7
            DefaultWidthInPixels = Some 160
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = true
            FilterValueKind = Some Text
            UserConfigurable = true
            RenderHint = None
            Alignment = Left
            CellType = TextType
            IsKey = false
            FormatString = None
            Footer = None }
          { ColumnId = "LifecycleState"
            PropertyName = Some "LifecycleState"
            Title = "Status"
            DefaultOrder = 8
            DefaultWidthInPixels = Some 120
            DefaultVisible = true
            DefaultPinned = false
            Sortable = true
            Filterable = true
            Groupable = true
            FilterValueKind = Some Text
            UserConfigurable = true
            RenderHint = Some "StatusBadge"
            Alignment = Left
            CellType = TextType
            IsKey = false
            FormatString = None
            Footer = None } ]
      DefaultSort =
        Some
            { Field = "VersionNumber"
              Direction = Descending
              Priority = 1 }
      DefaultFilters = [] }

let definition: SchemaDefinition = schema

let adapter: ProjectionAdapter<ForecastPublicationDto> =
    match ProjectionCompiler.compile<ForecastPublicationDto> schema with
    | Valid a -> a
    | Invalid errs ->
        let msg = errs |> String.concat "; "
        invalidOp $"ForecastGrid compilation failed: {msg}"

let componentDefinition: ComponentDefinition =
    { Id = definitionId
      DisplayName = "Forecast Publication Studio"
      Icon = "query_stats"
      Category = ComponentCategory.DataDisplay
      RequiredSchemaCapabilities = [ "Tabular" ]
      DefaultGridSpan = GridSpan.literal 12 6
      DefaultSchemaId = Some schemaId
      DefaultStoreId = Some storeId
      IsResizable = true
      IsDraggable = true
      SelectionMode = SingleSelection }

let runtime: ComponentRuntime =
    { Render = UniversalEnterpriseGrid.render }

let registration: ComponentRegistration =
    { Definition = componentDefinition
      Schema = schema
      Runtime = runtime }
