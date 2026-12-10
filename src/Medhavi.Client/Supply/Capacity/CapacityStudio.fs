module Medhavi.Client.Supply.Capacity.CapacityStudio

open System
open Bolero
open Bolero.Html
open Radzen
open Medhavi.Contracts.Supply
open Medhavi.Client
open Medhavi.Client.Registries
open Medhavi.Client.Controls
open Medhavi.Client.Rendering
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ViewComposition.Geometry
open Medhavi.Client.ViewComposition.Data

let definitionId = ComponentDefId.literal "capacity-studio"
let storeId = CapacityGrid.storeId

let definition: ComponentDefinition =
    {
        Id = definitionId
        DisplayName = "Capacity Planning Studio (Gantt & Operations)"
        Icon = "view_timeline"
        Category = ComponentCategory.Visualization
        RequiredSchemaCapabilities = [ "Tabular" ]
        DefaultGridSpan = GridSpan.literal 12 12
        DefaultSchemaId = Some CapacityGrid.schemaId
        DefaultStoreId = Some storeId
        IsResizable = true
        IsDraggable = true
        SelectionMode = SelectionMode.SingleSelection
    }

type StudioTab =
    | GanttTimeline
    | OperatingEnvelopes
    | PositionTable

type ViewPerspective =
    | ResourcePerspective
    | OrderPerspective

type OperationMaterialRequirement =
    {
        ComponentItemId: string
        RequiredQuantity: decimal
        AvailableQuantity: decimal
        UnitOfMeasure: string
        IsAvailable: bool
        LeadTimeNotice: string
    }

type ProductionOperation =
    {
        OperationId: string
        OrderNumber: string
        ItemId: string
        ItemName: string
        WorkCenterId: string
        OperationStep: string
        PlannedStart: DateTimeOffset
        PlannedEnd: DateTimeOffset
        StartDayIndex: int
        DurationDays: int
        Quantity: decimal
        RunHours: decimal
        SetupHours: decimal
        PrecedingOperationId: string option
        SucceedingOperationId: string option
        CampaignId: string
        Status: string
        Feasibility: ScheduleFeasibilityStatus
        PeggedCustomer: string
        InputMaterials: OperationMaterialRequirement list
    }

type StudioFilter =
    | AllOperations
    | ByResource of resourceId: string
    | ByGroup of groupId: string
    | ByCell of resourceId: string * dayIndex: int
    | ByOrder of orderNumber: string

type OperationDetailTab =
    | InputMaterialsTab
    | ResourceSpecsTab
    | CampaignSetupTab
    | AiCopilotTab

type WorkCenterTask =
    {
        OrderId: string
        Item: string
        StartDay: int
        DurationDays: int
        PlannedHours: decimal
        ProgressPct: float
        IsOverload: bool
        StatusBadge: string
        OperationId: string
        OrderNumber: string
    }

type WorkCenterSchedule =
    {
        ResourceId: string
        DisplayName: string
        AvailableHours: decimal
        LoadHours: decimal
        UtilizationPct: decimal
        Status: CapacityUtilizationStatus
        Constraint: CapacityConstraintStatus
        Bottleneck: BottleneckAssessmentStatus
        OverloadRisk: CapacityRiskLevel
        Envelope: CapacityOperatingEnvelopeDto
        Tasks: WorkCenterTask list
    }

let private defaultEnvelope (availHours: decimal) : CapacityOperatingEnvelopeDto =
    let safeAvail = max 1.0m availHours

    {
        MinEconomicHours = safeAvail * 0.25m
        TargetLowerHours = safeAvail * 0.75m
        TargetUpperHours = safeAvail * 0.90m
        MaxPlannedHours = safeAvail
        AbsoluteCapacityHours = max (safeAvail * 1.125m) 1.0m
        OvertimeThresholdHours = safeAvail * 0.95m
    }

let private buildDefaultOperations (baseDate: DateTimeOffset) : ProductionOperation list =
    [
        // WO-2026-W45-01: High-Capacity Storage Drive 1TB (400 EA, Pegged: TitanCloud, Due: +14d)
        {
            OperationId = "OP-DRV-901-10"
            OrderNumber = "WO-2026-W45-01"
            ItemId = "Drive-1TB"
            ItemName = "High-Capacity Storage Drive 1TB"
            WorkCenterId = "AssemblyLine-1"
            OperationStep = "Surface Mount & Subassembly"
            PlannedStart = baseDate.AddDays 1.0
            PlannedEnd = baseDate.AddDays 3.0
            StartDayIndex = 1
            DurationDays = 3
            Quantity = 400.0m
            RunHours = 16.0m
            SetupHours = 1.5m
            PrecedingOperationId = None
            SucceedingOperationId = Some "OP-DRV-901-20"
            CampaignId = "BATCH-DRV-901"
            Status = "InProduction"
            Feasibility = ScheduleFeasibilityStatus.FullyFeasible
            PeggedCustomer = "TitanCloud"
            InputMaterials =
                [
                    {
                        ComponentItemId = "StorageController"
                        RequiredQuantity = 400.0m
                        AvailableQuantity = 400.0m
                        UnitOfMeasure = "EA"
                        IsAvailable = true
                        LeadTimeNotice = "Staged in Hub"
                    }
                    {
                        ComponentItemId = "MemoryModule-512G"
                        RequiredQuantity = 800.0m
                        AvailableQuantity = 2500.0m
                        UnitOfMeasure = "EA"
                        IsAvailable = true
                        LeadTimeNotice = "Allocated (PO-MEM-803)"
                    }
                    {
                        ComponentItemId = "SteelChassis"
                        RequiredQuantity = 400.0m
                        AvailableQuantity = 500.0m
                        UnitOfMeasure = "EA"
                        IsAvailable = true
                        LeadTimeNotice = "Allocated (PO-CHS-804)"
                    }
                ]
        }
        {
            OperationId = "OP-DRV-901-20"
            OrderNumber = "WO-2026-W45-01"
            ItemId = "Drive-1TB"
            ItemName = "High-Capacity Storage Drive 1TB"
            WorkCenterId = "TestingCell-1"
            OperationStep = "Functional Burn-In & QA Validation"
            PlannedStart = baseDate.AddDays 4.0
            PlannedEnd = baseDate.AddDays 6.0
            StartDayIndex = 4
            DurationDays = 2
            Quantity = 400.0m
            RunHours = 10.0m
            SetupHours = 1.0m
            PrecedingOperationId = Some "OP-DRV-901-10"
            SucceedingOperationId = Some "OP-DRV-901-30"
            CampaignId = "BATCH-DRV-901"
            Status = "Scheduled"
            Feasibility = ScheduleFeasibilityStatus.FullyFeasible
            PeggedCustomer = "TitanCloud"
            InputMaterials = []
        }
        {
            OperationId = "OP-DRV-901-30"
            OrderNumber = "WO-2026-W45-01"
            ItemId = "Drive-1TB"
            ItemName = "High-Capacity Storage Drive 1TB"
            WorkCenterId = "PackagingLine-1"
            OperationStep = "Protective Pack & Palletizing"
            PlannedStart = baseDate.AddDays 6.0
            PlannedEnd = baseDate.AddDays 9.0
            StartDayIndex = 6
            DurationDays = 3
            Quantity = 400.0m
            RunHours = 13.3m
            SetupHours = 1.5m
            PrecedingOperationId = Some "OP-DRV-901-20"
            SucceedingOperationId = None
            CampaignId = "BATCH-DRV-901"
            Status = "NearCapacity"
            Feasibility = ScheduleFeasibilityStatus.ConditionallyFeasible
            PeggedCustomer = "TitanCloud"
            InputMaterials = []
        }

        // WO-2026-W45-02: Industrial Battery Pack 48V (250 EA, Pegged: GlobalLogistics, Due: +15d)
        {
            OperationId = "OP-BAT-902-10"
            OrderNumber = "WO-2026-W45-02"
            ItemId = "Battery-Pro"
            ItemName = "Industrial Battery Pack 48V"
            WorkCenterId = "AssemblyLine-1"
            OperationStep = "Cell Welding & Module Assembly"
            PlannedStart = baseDate.AddDays 4.0
            PlannedEnd = baseDate.AddDays 6.0
            StartDayIndex = 4
            DurationDays = 2
            Quantity = 250.0m
            RunHours = 12.5m
            SetupHours = 2.0m
            PrecedingOperationId = None
            SucceedingOperationId = Some "OP-BAT-902-20"
            CampaignId = "BATCH-BAT-902"
            Status = "Scheduled"
            Feasibility = ScheduleFeasibilityStatus.FullyFeasible
            PeggedCustomer = "GlobalLogistics"
            InputMaterials =
                [
                    {
                        ComponentItemId = "LithiumCell-48V"
                        RequiredQuantity = 1000.0m
                        AvailableQuantity = 1200.0m
                        UnitOfMeasure = "EA"
                        IsAvailable = true
                        LeadTimeNotice = "Staged in Hub"
                    }
                    {
                        ComponentItemId = "PowerSupply-850W"
                        RequiredQuantity = 250.0m
                        AvailableQuantity = 500.0m
                        UnitOfMeasure = "EA"
                        IsAvailable = true
                        LeadTimeNotice = "Staged in Hub"
                    }
                ]
        }
        {
            OperationId = "OP-BAT-902-20"
            OrderNumber = "WO-2026-W45-02"
            ItemId = "Battery-Pro"
            ItemName = "Industrial Battery Pack 48V"
            WorkCenterId = "TestingCell-1"
            OperationStep = "High-Voltage Balancing & Calibration"
            PlannedStart = baseDate.AddDays 6.0
            PlannedEnd = baseDate.AddDays 8.0
            StartDayIndex = 6
            DurationDays = 2
            Quantity = 250.0m
            RunHours = 7.1m
            SetupHours = 1.0m
            PrecedingOperationId = Some "OP-BAT-902-10"
            SucceedingOperationId = Some "OP-BAT-902-30"
            CampaignId = "BATCH-BAT-902"
            Status = "Scheduled"
            Feasibility = ScheduleFeasibilityStatus.FullyFeasible
            PeggedCustomer = "GlobalLogistics"
            InputMaterials = []
        }
        {
            OperationId = "OP-BAT-902-30"
            OrderNumber = "WO-2026-W45-02"
            ItemId = "Battery-Pro"
            ItemName = "Industrial Battery Pack 48V"
            WorkCenterId = "PackagingLine-1"
            OperationStep = "Heavy-Duty Enclosure & Final Boxing"
            PlannedStart = baseDate.AddDays 8.0
            PlannedEnd = baseDate.AddDays 11.0
            StartDayIndex = 8
            DurationDays = 3
            Quantity = 250.0m
            RunHours = 16.7m
            SetupHours = 2.0m
            PrecedingOperationId = Some "OP-BAT-902-20"
            SucceedingOperationId = None
            CampaignId = "BATCH-BAT-902"
            Status = "BottleneckConstrained"
            Feasibility = ScheduleFeasibilityStatus.Infeasible
            PeggedCustomer = "GlobalLogistics"
            InputMaterials = []
        }

        // WO-2026-W45-03: Modular Power Unit 850W (100 EA, Pegged: NordicMfg, Due: +12d)
        {
            OperationId = "OP-PSU-903-10"
            OrderNumber = "WO-2026-W45-03"
            ItemId = "PowerSupply-850W"
            ItemName = "Modular Power Unit 850W"
            WorkCenterId = "AssemblyLine-1"
            OperationStep = "Transformer Winding & Board Mounting"
            PlannedStart = baseDate.AddDays 7.0
            PlannedEnd = baseDate.AddDays 9.0
            StartDayIndex = 7
            DurationDays = 2
            Quantity = 100.0m
            RunHours = 6.0m
            SetupHours = 1.0m
            PrecedingOperationId = None
            SucceedingOperationId = Some "OP-PSU-903-20"
            CampaignId = "BATCH-PSU-903"
            Status = "Scheduled"
            Feasibility = ScheduleFeasibilityStatus.FullyFeasible
            PeggedCustomer = "NordicMfg"
            InputMaterials =
                [
                    {
                        ComponentItemId = "StorageController"
                        RequiredQuantity = 100.0m
                        AvailableQuantity = 400.0m
                        UnitOfMeasure = "EA"
                        IsAvailable = true
                        LeadTimeNotice = "Staged in Hub"
                    }
                ]
        }
        {
            OperationId = "OP-PSU-903-20"
            OrderNumber = "WO-2026-W45-03"
            ItemId = "PowerSupply-850W"
            ItemName = "Modular Power Unit 850W"
            WorkCenterId = "TestingCell-1"
            OperationStep = "Dielectric Insulation & Safety Stress Test"
            PlannedStart = baseDate.AddDays 9.0
            PlannedEnd = baseDate.AddDays 10.0
            StartDayIndex = 9
            DurationDays = 1
            Quantity = 100.0m
            RunHours = 4.0m
            SetupHours = 0.5m
            PrecedingOperationId = Some "OP-PSU-903-10"
            SucceedingOperationId = Some "OP-PSU-903-30"
            CampaignId = "BATCH-PSU-903"
            Status = "Scheduled"
            Feasibility = ScheduleFeasibilityStatus.FullyFeasible
            PeggedCustomer = "NordicMfg"
            InputMaterials = []
        }
        {
            OperationId = "OP-PSU-903-30"
            OrderNumber = "WO-2026-W45-03"
            ItemId = "PowerSupply-850W"
            ItemName = "Modular Power Unit 850W"
            WorkCenterId = "PackagingLine-1"
            OperationStep = "Anti-Static Wrapping & Shipping Pack"
            PlannedStart = baseDate.AddDays 11.0
            PlannedEnd = baseDate.AddDays 13.0
            StartDayIndex = 11
            DurationDays = 2
            Quantity = 100.0m
            RunHours = 5.0m
            SetupHours = 1.0m
            PrecedingOperationId = Some "OP-PSU-903-20"
            SucceedingOperationId = None
            CampaignId = "BATCH-PSU-903"
            Status = "NearCapacity"
            Feasibility = ScheduleFeasibilityStatus.ConditionallyFeasible
            PeggedCustomer = "NordicMfg"
            InputMaterials = []
        }
    ]

let private tasksFromOperations (resId: string) (operations: ProductionOperation list) : WorkCenterTask list =
    operations
    |> List.filter(fun op -> op.WorkCenterId = resId)
    |> List.map(fun op ->
        let isOverload = op.Status = "BottleneckConstrained"

        {
            OrderId = op.OperationId
            Item = sprintf "%s (%s)" op.OrderNumber op.ItemId
            StartDay = op.StartDayIndex
            DurationDays = op.DurationDays
            PlannedHours = op.RunHours + op.SetupHours
            ProgressPct = if op.Status = "InProduction" then 45.0 else 0.0
            IsOverload = isOverload
            StatusBadge = op.Status
            OperationId = op.OperationId
            OrderNumber = op.OrderNumber
        })

let private cleanResourceId (raw: string) : string =
    if String.IsNullOrWhiteSpace raw then
        "AssemblyLine-1"
    else
        let s = raw.Trim()

        let s =
            if s.StartsWith("PlanningScopeId", StringComparison.OrdinalIgnoreCase) then
                s.Substring(15).Trim().Trim('"', '\'')
            else
                s

        let s = s.Trim('"', '\'')

        if s.StartsWith("PS-", StringComparison.OrdinalIgnoreCase) then
            "AssemblyLine-1"
        else
            s

let private resourceGroupOf (resId: string) : string * string =
    let upper = resId.ToUpperInvariant()

    if upper.Contains("ASSEMBLY") || upper.Contains("ASSY") then
        "Final Assembly Lines", "build"
    elif upper.Contains("PACKAG") || upper.Contains("PACK") then
        "Packaging & Finishing Line", "inventory_2"
    elif upper.Contains("MACHIN") || upper.Contains("CNC") || upper.Contains("SMT") then
        "Machining & Precision Cells", "precision_manufacturing"
    elif upper.Contains("TEST") || upper.Contains("QA") || upper.Contains("CELL") then
        "Quality & Testing Cells", "flaky"
    else
        "Core Operations & Work Centers", "settings"

type ResourceGroupSchedule =
    {
        GroupId: string
        GroupName: string
        Icon: string
        TotalLoadHours: decimal
        TotalAvailableHours: decimal
        UtilizationPct: decimal
        HasBottleneck: bool
        Resources: WorkCenterSchedule list
    }

let private groupSchedules (schedules: WorkCenterSchedule list) : ResourceGroupSchedule list =
    schedules
    |> List.groupBy(fun s -> resourceGroupOf s.ResourceId)
    |> List.map(fun ((grpName, icon), wcs) ->
        let totalLoad = wcs |> List.sumBy(fun w -> w.LoadHours)
        let totalAvail = wcs |> List.sumBy(fun w -> w.AvailableHours)
        let utilPct = if totalAvail > 0m then (totalLoad / totalAvail) * 100.0m else 0.0m

        let hasBottleneck =
            wcs
            |> List.exists(fun w ->
                w.Bottleneck = BottleneckAssessmentStatus.CurrentBottleneck
                || w.Status = CapacityUtilizationStatus.Overloaded)

        {
            GroupId = grpName.Replace(" ", "-").ToLowerInvariant()
            GroupName = grpName
            Icon = icon
            TotalLoadHours = totalLoad
            TotalAvailableHours = totalAvail
            UtilizationPct = utilPct
            HasBottleneck = hasBottleneck
            Resources = wcs
        })

let private parseRowToSchedule (operations: ProductionOperation list) (row: UniversalRow) : WorkCenterSchedule =
    let getCellText col =
        match Map.tryFind col row.Cells with
        | Some(TextValue t) -> t
        | Some(EnumValue e) -> e
        | _ -> ""

    let getCellNumber col defVal =
        match Map.tryFind col row.Cells with
        | Some(NumberValue n) -> n
        | _ -> defVal

    let resId =
        let id = getCellText "PhysicalResourceId"
        cleanResourceId(if String.IsNullOrWhiteSpace id then row.Key else id)

    let availHours = getCellNumber "AvailableCapacityHours" 168.0m
    let loadHours = getCellNumber "CurrentLoadHours" 0.0m

    let utilPct =
        let u = getCellNumber "CurrentUtilizationPercentage" 0.0m

        if u > 0.0m then u
        elif availHours > 0.0m then (loadHours / availHours) * 100.0m
        else 0.0m

    let status =
        match getCellText "UtilizationStatus" with
        | "Optimal" -> CapacityUtilizationStatus.Optimal
        | "NearCapacity" -> CapacityUtilizationStatus.NearCapacity
        | "Overloaded" -> CapacityUtilizationStatus.Overloaded
        | "Underutilized" -> CapacityUtilizationStatus.Underutilized
        | _ ->
            if utilPct > 100.0m then CapacityUtilizationStatus.Overloaded
            elif utilPct >= 85.0m then CapacityUtilizationStatus.NearCapacity
            elif utilPct < 50.0m then CapacityUtilizationStatus.Underutilized
            else CapacityUtilizationStatus.Optimal

    let constraintStatus =
        match getCellText "ConstraintStatus" with
        | "ActiveConstraint" -> CapacityConstraintStatus.ActiveConstraint
        | "NearConstraint" -> CapacityConstraintStatus.NearConstraint
        | _ ->
            if utilPct >= 100.0m then CapacityConstraintStatus.ActiveConstraint
            elif utilPct >= 85.0m then CapacityConstraintStatus.NearConstraint
            else CapacityConstraintStatus.NonConstraint

    let bottleneck =
        match getCellText "BottleneckAssessment" with
        | "CurrentBottleneck" -> BottleneckAssessmentStatus.CurrentBottleneck
        | "PotentialBottleneck" -> BottleneckAssessmentStatus.PotentialBottleneck
        | _ ->
            if utilPct > 100.0m then BottleneckAssessmentStatus.CurrentBottleneck
            elif utilPct >= 90.0m then BottleneckAssessmentStatus.PotentialBottleneck
            else BottleneckAssessmentStatus.NotABottleneck

    let overloadRisk =
        match getCellText "OverloadRisk" with
        | "Critical" -> CapacityRiskLevel.Critical
        | "High" -> CapacityRiskLevel.High
        | "Medium" -> CapacityRiskLevel.Medium
        | "Low" -> CapacityRiskLevel.Low
        | _ ->
            if utilPct > 110.0m then CapacityRiskLevel.Critical
            elif utilPct > 100.0m then CapacityRiskLevel.High
            elif utilPct >= 90.0m then CapacityRiskLevel.Medium
            else CapacityRiskLevel.Low

    let env = defaultEnvelope availHours
    let tasks = tasksFromOperations resId operations

    {
        ResourceId = resId
        DisplayName = sprintf "Work Center %s" resId
        AvailableHours = availHours
        LoadHours = loadHours
        UtilizationPct = utilPct
        Status = status
        Constraint = constraintStatus
        Bottleneck = bottleneck
        OverloadRisk = overloadRisk
        Envelope = env
        Tasks = tasks
    }

let private horizonDays = 18
let private days = [ 0 .. horizonDays - 1 ]

let private statusColor (status: CapacityUtilizationStatus) =
    match status with
    | CapacityUtilizationStatus.Optimal -> "var(--rz-success)"
    | CapacityUtilizationStatus.NearCapacity -> "var(--rz-warning)"
    | CapacityUtilizationStatus.Overloaded -> "var(--rz-danger)"
    | CapacityUtilizationStatus.Underutilized -> "var(--rz-info)"

let private statusBadgeStyle (status: CapacityUtilizationStatus) =
    match status with
    | CapacityUtilizationStatus.Optimal ->
        "color: var(--rz-success); background: var(--rz-success-lighter); border: 1px solid var(--rz-success-light);"
    | CapacityUtilizationStatus.NearCapacity ->
        "color: var(--rz-warning-dark); background: var(--rz-warning-lighter); border: 1px solid var(--rz-warning-light);"
    | CapacityUtilizationStatus.Overloaded ->
        "color: var(--rz-danger); background: var(--rz-danger-lighter); border: 1px solid var(--rz-danger-light);"
    | CapacityUtilizationStatus.Underutilized ->
        "color: var(--rz-info); background: var(--rz-info-lighter); border: 1px solid var(--rz-info-light);"

let renderOrderPerspectiveBar
    (operations: ProductionOperation list)
    (selectedOrderId: string option)
    (onSelectOrder: string -> unit)
    (onClearOrder: unit -> unit)
    : Node =
    let orders =
        operations |> List.map(fun op -> op.OrderNumber, op.ItemId, op.Quantity, op.PeggedCustomer) |> List.distinct

    div {
        attr.style
            "display: flex; align-items: center; justify-content: space-between; padding: 8px 12px; background: rgba(var(--rz-primary-rgb), 0.05); border: 1px solid rgba(var(--rz-primary-rgb), 0.2); border-radius: 6px; margin-bottom: 10px; flex-wrap: wrap; gap: 8px;"

        div {
            attr.style "display: flex; align-items: center; gap: 8px; flex-wrap: wrap;"

            span {
                attr.``class`` "rzi"
                attr.style "font-size: 16px; color: var(--rz-primary);"
                "account_tree"
            }

            span {
                attr.style "font-weight: 700; font-size: 12px; color: var(--rz-text-color);"
                "Order Perspective & Routing Precedence:"
            }

            for (ordNr, item, qty, cust) in orders do
                let isOrdSelected = selectedOrderId = Some ordNr

                let btnStyle =
                    if isOrdSelected then
                        "padding: 3px 10px; border-radius: 12px; font-size: 11px; font-weight: 700; background: var(--rz-primary); color: white; border: 1px solid var(--rz-primary); cursor: pointer;"
                    else
                        "padding: 3px 10px; border-radius: 12px; font-size: 11px; font-weight: 600; background: var(--rz-base-background-color); color: var(--rz-text-color); border: 1px solid var(--rz-border-color); cursor: pointer;"

                button {
                    attr.style btnStyle
                    on.click(fun _ -> onSelectOrder ordNr)
                    sprintf "%s · %s (%.0f EA · %s)" ordNr item qty cust
                }

            if selectedOrderId.IsSome then
                button {
                    attr.style
                        "cursor: pointer; background: transparent; border: none; color: var(--rz-danger); font-size: 11px; text-decoration: underline; padding: 2px 6px;"

                    on.click(fun _ -> onClearOrder())
                    "Clear Order Focus"
                }
        }

        match selectedOrderId with
        | Some ordId ->
            let ordOps =
                operations |> List.filter(fun o -> o.OrderNumber = ordId) |> List.sortBy(fun o -> o.StartDayIndex)

            div {
                attr.style "display: flex; align-items: center; gap: 6px; font-size: 11px;"

                span {
                    attr.style "color: var(--rz-text-secondary-color); font-weight: 600;"
                    "Routing Precedence Flow:"
                }

                for i = 0 to ordOps.Length - 1 do
                    let op = ordOps.[i]
                    let isBottleneck = op.Status = "BottleneckConstrained"
                    let badgeBg = if isBottleneck then "var(--rz-danger)" else "var(--rz-primary)"

                    span {
                        attr.style(
                            sprintf
                                "padding: 2px 8px; border-radius: 4px; background: %s; color: white; font-weight: 700; font-size: 10.5px;"
                                badgeBg
                        )

                        sprintf "%s @ %s (%.1fh)" op.OperationStep op.WorkCenterId (op.RunHours + op.SetupHours)
                    }

                    if i < ordOps.Length - 1 then
                        span {
                            attr.style "color: var(--rz-primary); font-weight: 800; font-size: 13px;"
                            "➔"
                        }
            }
        | None -> ()
    }

let renderGanttTimeline
    (schedules: WorkCenterSchedule list)
    (operations: ProductionOperation list)
    (activeFilter: StudioFilter)
    (selectedOrderId: string option)
    (collapsedGroups: Set<string>)
    (onToggleGroup: string -> unit)
    (onSelectResource: string -> unit)
    (onSelectGroup: string -> unit)
    (onSelectCell: string -> int -> unit)
    (onSelectOperation: string -> unit)
    : Node =
    if schedules.IsEmpty then
        div {
            attr.style
                "display: flex; flex-direction: column; align-items: center; justify-content: center; height: 320px; color: var(--rz-text-secondary-color); font-size: 13px; gap: 8px;"

            span {
                attr.``class`` "rzi"
                attr.style "font-size: 32px; color: var(--rz-text-disabled-color);"
                "view_timeline"
            }

            "No active capacity positions available. Ingest telemetry or run assessment to populate schedule."
        }
    else
        let baseDate = DateTime.UtcNow.Date
        let grouped = groupSchedules schedules

        div {
            attr.style "display: flex; flex-direction: column; gap: 8px; width: 100%;"

            // Timeline Header Days
            div {
                attr.style
                    "display: flex; align-items: center; border-bottom: 2px solid var(--rz-border-color); padding-bottom: 6px;"

                div {
                    attr.style
                        "width: 270px; min-width: 270px; font-weight: 700; font-size: 12px; color: var(--rz-text-color); display: flex; align-items: center; gap: 6px; padding-left: 6px;"

                    span {
                        attr.``class`` "rzi"
                        attr.style "font-size: 16px; color: var(--rz-primary);"
                        "account_tree"
                    }

                    "Work Center Hierarchy & Timeline"
                }

                div {
                    attr.style
                        "flex: 1; display: grid; grid-template-columns: repeat(18, 1fr); gap: 2px; text-align: center;"

                    for dayIdx in days do
                        let targetDate = baseDate.AddDays(float dayIdx)

                        let isWeekend =
                            targetDate.DayOfWeek = DayOfWeek.Saturday || targetDate.DayOfWeek = DayOfWeek.Sunday

                        let isCurrent = dayIdx = 0

                        div {
                            attr.style(
                                if isCurrent then
                                    "padding: 3px 0; font-size: 10.5px; font-weight: 800; border-radius: 4px; background: rgba(var(--rz-primary-rgb), 0.15); color: var(--rz-primary); border: 1px solid var(--rz-primary);"
                                elif isWeekend then
                                    "padding: 3px 0; font-size: 10.5px; font-weight: 500; border-radius: 4px; background: rgba(0,0,0,0.03); color: var(--rz-text-secondary-color);"
                                else
                                    "padding: 3px 0; font-size: 10.5px; font-weight: 600; color: var(--rz-text-color);"
                            )

                            targetDate.ToString("MMM dd")
                        }
                }
            }

            // Hierarchical Swimlanes: Resource Group -> Physical Resource
            div {
                attr.style "display: flex; flex-direction: column; gap: 6px;"

                for grp in grouped do
                    let isGroupCollapsed = collapsedGroups.Contains grp.GroupId

                    let isGroupActive =
                        match activeFilter with
                        | ByGroup gId when gId = grp.GroupId -> true
                        | _ -> false

                    // 1. Resource Group Header Row
                    div {
                        attr.style(
                            "display: flex; align-items: center; justify-content: space-between; padding: 4px 10px; border-left: 3px solid var(--rz-primary); border-radius: 4px; cursor: pointer; user-select: none; transition: background 0.15s ease; "
                            + (if isGroupActive then
                                   "background: rgba(var(--rz-primary-rgb), 0.18); border: 1px solid var(--rz-primary);"
                               else
                                   "background: rgba(var(--rz-primary-rgb), 0.05);")
                        )

                        div {
                            attr.style "display: flex; align-items: center; gap: 8px;"
                            on.click(fun _ -> onSelectGroup grp.GroupId)

                            span {
                                attr.style
                                    "font-size: 11px; font-weight: 800; color: var(--rz-primary); width: 12px; display: inline-block; cursor: pointer;"

                                on.click(fun e -> onToggleGroup grp.GroupId)
                                if isGroupCollapsed then "▶" else "▼"
                            }

                            span {
                                attr.``class`` "rzi"
                                attr.style "font-size: 15px; color: var(--rz-primary);"
                                grp.Icon
                            }

                            span {
                                attr.style "font-weight: 700; font-size: 12.5px; color: var(--rz-text-color);"
                                sprintf "%s (%d Work Centers)" grp.GroupName grp.Resources.Length
                            }

                            if grp.HasBottleneck then
                                span {
                                    attr.style
                                        "padding: 1px 6px; border-radius: 3px; font-size: 9.5px; font-weight: 700; background: var(--rz-danger-lighter); color: var(--rz-danger); border: 1px solid var(--rz-danger-light);"

                                    "⚠ GROUP BOTTLENECK"
                                }

                            if isGroupActive then
                                span {
                                    attr.style
                                        "padding: 1px 6px; border-radius: 3px; font-size: 9.5px; font-weight: 700; background: var(--rz-primary); color: white;"

                                    "✓ Group Focused"
                                }
                        }

                        div {
                            attr.style "display: flex; align-items: center; gap: 10px; font-size: 11px;"

                            span {
                                attr.style "color: var(--rz-text-secondary-color);"
                                sprintf "Group Load: %.0fh / %.0fh" grp.TotalLoadHours grp.TotalAvailableHours
                            }

                            span {
                                let badgeColor =
                                    if grp.UtilizationPct > 100.0m then "var(--rz-danger)"
                                    elif grp.UtilizationPct >= 85.0m then "var(--rz-warning-dark)"
                                    else "var(--rz-success)"

                                let badgeBg =
                                    if grp.UtilizationPct > 100.0m then "var(--rz-danger-lighter)"
                                    elif grp.UtilizationPct >= 85.0m then "var(--rz-warning-lighter)"
                                    else "var(--rz-success-lighter)"

                                attr.style(
                                    sprintf
                                        "font-size: 10.5px; font-weight: 700; padding: 2px 7px; border-radius: 10px; color: %s; background: %s;"
                                        badgeColor
                                        badgeBg
                                )

                                sprintf "%.1f%% Util" grp.UtilizationPct
                            }
                        }
                    }

                    // 2. Child Physical Resources
                    if not isGroupCollapsed then
                        for wc in grp.Resources do
                            let isResourceActive =
                                match activeFilter with
                                | ByResource rId when rId = wc.ResourceId -> true
                                | _ -> false

                            div {
                                attr.style(
                                    "display: flex; align-items: stretch; border: 1px solid var(--rz-border-color); border-radius: 6px; margin-bottom: 2px; transition: all 0.15s ease; "
                                    + (if isResourceActive then
                                           "background: rgba(var(--rz-primary-rgb), 0.08); border: 2px solid var(--rz-primary); box-shadow: 0 0 0 1px var(--rz-primary);"
                                       else
                                           "background: var(--rz-base-background-color);")
                                )

                                // Work Center Metadata Card
                                div {
                                    attr.style
                                        "width: 270px; min-width: 270px; display: flex; flex-direction: column; justify-content: center; padding: 4px 10px 4px 22px; border-right: 1px solid var(--rz-border-color); box-sizing: border-box; cursor: pointer;"

                                    on.click(fun _ -> onSelectResource wc.ResourceId)

                                    div {
                                        attr.style
                                            "display: flex; align-items: center; justify-content: space-between; gap: 4px;"

                                        div {
                                            attr.style "display: flex; align-items: center; gap: 6px; overflow: hidden;"

                                            span {
                                                let dotClr = statusColor wc.Status

                                                attr.style(
                                                    sprintf
                                                        "width: 8px; height: 8px; border-radius: 50%%; background: %s; display: inline-block; flex-shrink: 0;"
                                                        dotClr
                                                )
                                            }

                                            span {
                                                attr.style
                                                    "font-weight: 700; font-size: 12px; color: var(--rz-text-color); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;"

                                                wc.ResourceId
                                            }
                                        }

                                        div {
                                            attr.style "display: flex; align-items: center; gap: 4px; flex-shrink: 0;"

                                            if wc.Bottleneck = BottleneckAssessmentStatus.CurrentBottleneck then
                                                span {
                                                    attr.style
                                                        "color: var(--rz-danger); font-size: 9px; font-weight: 800; background: var(--rz-danger-lighter); padding: 1px 4px; border-radius: 2px;"

                                                    "BOTTLENECK"
                                                }

                                            span {
                                                let badgeStyle = statusBadgeStyle wc.Status

                                                attr.style(
                                                    sprintf
                                                        "font-size: 10px; font-weight: 700; padding: 1px 5px; border-radius: 3px; %s"
                                                        badgeStyle
                                                )

                                                sprintf "%.1f%%" wc.UtilizationPct
                                            }
                                        }
                                    }

                                    div {
                                        attr.style
                                            "display: flex; justify-content: space-between; font-size: 10.5px; color: var(--rz-text-secondary-color); margin-top: 1px;"

                                        span { sprintf "Load: %.0fh / %.0fh" wc.LoadHours wc.AvailableHours }

                                        span {
                                            attr.style(
                                                if isResourceActive then
                                                    "color: var(--rz-primary); font-weight: 600; font-size: 9.5px;"
                                                else
                                                    "font-size: 9.5px;"
                                            )

                                            if isResourceActive then "✓ Focused" else "Click to focus"
                                        }
                                    }

                                    div {
                                        attr.style
                                            "width: 100%; height: 3px; background: var(--rz-secondary-lighter); border-radius: 2px; overflow: hidden; margin-top: 2px;"

                                        div {
                                            let fillWidth = min 100.0 (float wc.UtilizationPct)
                                            let clr = statusColor wc.Status

                                            attr.style(
                                                sprintf "width: %.1f%%; height: 100%%; background: %s;" fillWidth clr
                                            )
                                        }
                                    }
                                }

                                // Interactive Timeline Lane (18 Days Grid with Cell Utilization Badges & Operation Bars)
                                div {
                                    attr.style
                                        "flex: 1; position: relative; min-height: 44px; display: flex; align-items: center; padding-left: 2px;"

                                    // Day Cell Buckets (Interactive Click Target + Heat Indicators)
                                    div {
                                        attr.style
                                            "position: absolute; inset: 0; display: grid; grid-template-columns: repeat(18, 1fr); gap: 2px;"

                                        let dailyCapacity = max 1.0m (wc.AvailableHours / decimal horizonDays)

                                        for dayIdx in days do
                                            let isCellSelected =
                                                match activeFilter with
                                                | ByCell(rId, dIdx) when rId = wc.ResourceId && dIdx = dayIdx -> true
                                                | _ -> false

                                            let dayLoad =
                                                operations
                                                |> List.filter(fun op ->
                                                    op.WorkCenterId = wc.ResourceId
                                                    && dayIdx >= op.StartDayIndex
                                                    && dayIdx < op.StartDayIndex + op.DurationDays)
                                                |> List.sumBy(fun op ->
                                                    (op.RunHours + op.SetupHours) / decimal op.DurationDays)

                                            let dayUtilPct =
                                                if dailyCapacity > 0.0m then
                                                    (dayLoad / dailyCapacity) * 100.0m
                                                else
                                                    0.0m

                                            let cellBg =
                                                if isCellSelected then "rgba(var(--rz-primary-rgb), 0.25)"
                                                elif dayUtilPct > 100.0m then "rgba(220, 53, 69, 0.12)"
                                                elif dayUtilPct >= 85.0m then "rgba(255, 193, 7, 0.15)"
                                                elif dayUtilPct > 0.0m then "rgba(40, 167, 69, 0.08)"
                                                else "rgba(0,0,0,0.01)"

                                            let borderStyle =
                                                if isCellSelected then
                                                    "2px solid var(--rz-primary)"
                                                else
                                                    "1px dashed rgba(0,0,0,0.06)"

                                            div {
                                                attr.style(
                                                    sprintf
                                                        "display: flex; flex-direction: column; align-items: center; justify-content: flex-start; padding-top: 2px; cursor: pointer; transition: all 0.15s ease; background: %s; border-right: %s;"
                                                        cellBg
                                                        borderStyle
                                                )

                                                attr.title(
                                                    sprintf
                                                        "%s on Day %d: %.1fh load (%.1f%% util). Click to filter operations."
                                                        wc.ResourceId
                                                        dayIdx
                                                        dayLoad
                                                        dayUtilPct
                                                )

                                                on.click(fun _ -> onSelectCell wc.ResourceId dayIdx)

                                                if dayUtilPct > 0.0m then
                                                    span {
                                                        let utilClr =
                                                            if dayUtilPct > 100.0m then "var(--rz-danger)"
                                                            elif dayUtilPct >= 85.0m then "var(--rz-warning-dark)"
                                                            else "var(--rz-success)"

                                                        attr.style(
                                                            sprintf
                                                                "font-size: 8.5px; font-weight: 700; color: %s;"
                                                                utilClr
                                                        )

                                                        sprintf "%.0f%%" dayUtilPct
                                                    }
                                            }
                                    }

                                    // Operational Task Bars (Anchored over Timeline Grid)
                                    for task in wc.Tasks do
                                        let leftPct = (float task.StartDay / float horizonDays) * 100.0
                                        let widthPct = (float task.DurationDays / float horizonDays) * 100.0
                                        let isTaskOverload = task.IsOverload

                                        let isOrderFocused =
                                            match selectedOrderId with
                                            | Some ordNr when ordNr = task.OrderNumber -> true
                                            | Some _ -> false
                                            | None -> true

                                        let barBg =
                                            if isTaskOverload then
                                                "repeating-linear-gradient(45deg, var(--rz-danger), var(--rz-danger) 6px, #b02a37 6px, #b02a37 12px)"
                                            elif task.StatusBadge = "NearCapacity" then
                                                "var(--rz-warning)"
                                            else
                                                "var(--rz-primary)"

                                        let barColor =
                                            if task.StatusBadge = "NearCapacity" && not isTaskOverload then
                                                "var(--rz-warning-dark)"
                                            else
                                                "white"

                                        let focusStyle =
                                            if not isOrderFocused then
                                                "opacity: 0.25; filter: grayscale(80%);"
                                            elif selectedOrderId.IsSome then
                                                "box-shadow: 0 0 8px var(--rz-primary); border: 2px solid white; z-index: 5;"
                                            else
                                                ""

                                        div {
                                            attr.style(
                                                sprintf
                                                    "position: absolute; left: %.2f%%; width: %.2f%%; height: 24px; background: %s; border-radius: 4px; color: %s; display: flex; align-items: center; padding: 0 6px; box-shadow: 0 1px 3px rgba(0,0,0,0.15); cursor: pointer; overflow: hidden; box-sizing: border-box; z-index: 3; font-size: 10.5px; font-weight: 600; white-space: nowrap; text-overflow: ellipsis; %s"
                                                    leftPct
                                                    widthPct
                                                    barBg
                                                    barColor
                                                    focusStyle
                                            )

                                            attr.title(
                                                sprintf
                                                    "Operation: %s · %s · Planned: %.1fh · Duration: %d days · Status: %s. Click for details."
                                                    task.OrderId
                                                    task.Item
                                                    task.PlannedHours
                                                    task.DurationDays
                                                    task.StatusBadge
                                            )

                                            on.click(fun _ -> onSelectOperation task.OperationId)

                                            span {
                                                attr.style
                                                    "overflow: hidden; text-overflow: ellipsis; white-space: nowrap;"

                                                sprintf "%s · %.1fh" task.OrderId task.PlannedHours
                                            }
                                        }
                                }
                            }
            }
        }

let renderDailyWorkloadHistogram (schedules: WorkCenterSchedule list) (operations: ProductionOperation list) : Node =
    let baseDate = DateTime.UtcNow.Date

    div {
        attr.style
            "margin-top: 10px; padding: 10px; background: rgba(0,0,0,0.02); border: 1px solid var(--rz-border-color); border-radius: 6px;"

        div {
            attr.style "display: flex; align-items: center; justify-content: space-between; margin-bottom: 6px;"

            span {
                attr.style "font-weight: 700; font-size: 11.5px; color: var(--rz-text-color);"
                "Daily Multi-Resource Workload Histogram (Planned Load vs Fleet Safe Capacity)"
            }

            div {
                attr.style
                    "display: flex; align-items: center; gap: 12px; font-size: 10.5px; color: var(--rz-text-secondary-color);"

                span {
                    attr.style "display: flex; align-items: center; gap: 4px;"

                    span {
                        attr.style
                            "display: inline-block; width: 10px; height: 10px; border-radius: 2px; background: var(--rz-success);"
                    }

                    "Optimal Load (<85%)"
                }

                span {
                    attr.style "display: flex; align-items: center; gap: 4px;"

                    span {
                        attr.style
                            "display: inline-block; width: 10px; height: 10px; border-radius: 2px; background: var(--rz-danger);"
                    }

                    "Bottleneck Spike (>100%)"
                }
            }
        }

        div {
            attr.style
                "display: grid; grid-template-columns: repeat(18, 1fr); gap: 4px; height: 42px; align-items: flex-end;"

            let fleetDailyCapacity =
                let totalAvail = schedules |> List.sumBy(fun wc -> wc.AvailableHours)
                max 24.0m (totalAvail / decimal horizonDays)

            for dayIdx in days do
                let targetDate = baseDate.AddDays(float dayIdx)

                let loadOnDay =
                    operations
                    |> List.filter(fun op -> dayIdx >= op.StartDayIndex && dayIdx < op.StartDayIndex + op.DurationDays)
                    |> List.sumBy(fun op -> (op.RunHours + op.SetupHours) / decimal op.DurationDays)

                let fillPct = min 100.0 (float(loadOnDay / fleetDailyCapacity * 100.0m))
                let isSpike = loadOnDay > fleetDailyCapacity

                div {
                    attr.style
                        "display: flex; flex-direction: column; align-items: center; height: 100%; justify-content: flex-end;"

                    div {
                        let bg = if isSpike then "var(--rz-danger)" else "var(--rz-primary)"
                        let dateStr = targetDate.ToString("MMM dd")

                        attr.style(
                            sprintf
                                "width: 100%%; height: %.0f%%; background: %s; border-radius: 2px 2px 0 0; transition: height 0.3s ease;"
                                fillPct
                                bg
                        )

                        attr.title(
                            sprintf "%s: %.1fh Load / %.0fh Fleet Daily Safe Shift" dateStr loadOnDay fleetDailyCapacity
                        )
                    }
                }
        }
    }

let renderActionBar
    (activeFilter: StudioFilter)
    (onClearFilter: unit -> unit)
    (onAddShift: unit -> unit)
    (onMaintenance: unit -> unit)
    (onReallocate: unit -> unit)
    (onExplain: unit -> unit)
    : Node =
    div {
        attr.style
            "display: flex; align-items: center; justify-content: space-between; padding: 10px 0 6px 0; border-top: 1px solid var(--rz-border-color); margin-top: 8px; flex-wrap: wrap; gap: 8px;"

        // Left: Filter Status Tag
        div {
            attr.style "display: flex; align-items: center; gap: 8px;"

            match activeFilter with
            | AllOperations ->
                span {
                    attr.style "font-size: 11px; font-weight: 600; color: var(--rz-text-secondary-color);"
                    "Showing all operations across entire fleet"
                }
            | ByResource rId ->
                div {
                    attr.style
                        "display: flex; align-items: center; gap: 6px; padding: 2px 8px; border-radius: 12px; background: rgba(var(--rz-primary-rgb), 0.12); border: 1px solid var(--rz-primary); font-size: 11px; font-weight: 700; color: var(--rz-primary);"

                    span { sprintf "Filtered by Machine: %s" rId }

                    button {
                        attr.style
                            "cursor: pointer; background: transparent; border: none; color: var(--rz-primary); font-size: 11px; padding: 0;"

                        on.click(fun _ -> onClearFilter())
                        "✕"
                    }
                }
            | ByGroup gId ->
                div {
                    attr.style
                        "display: flex; align-items: center; gap: 6px; padding: 2px 8px; border-radius: 12px; background: rgba(var(--rz-primary-rgb), 0.12); border: 1px solid var(--rz-primary); font-size: 11px; font-weight: 700; color: var(--rz-primary);"

                    span { sprintf "Filtered by Group: %s" gId }

                    button {
                        attr.style
                            "cursor: pointer; background: transparent; border: none; color: var(--rz-primary); font-size: 11px; padding: 0;"

                        on.click(fun _ -> onClearFilter())
                        "✕"
                    }
                }
            | ByCell(rId, dIdx) ->
                div {
                    attr.style
                        "display: flex; align-items: center; gap: 6px; padding: 2px 8px; border-radius: 12px; background: rgba(var(--rz-primary-rgb), 0.12); border: 1px solid var(--rz-primary); font-size: 11px; font-weight: 700; color: var(--rz-primary);"

                    span { sprintf "Filtered by Bucket: %s on Day %d" rId dIdx }

                    button {
                        attr.style
                            "cursor: pointer; background: transparent; border: none; color: var(--rz-primary); font-size: 11px; padding: 0;"

                        on.click(fun _ -> onClearFilter())
                        "✕"
                    }
                }
            | ByOrder ordNr ->
                div {
                    attr.style
                        "display: flex; align-items: center; gap: 6px; padding: 2px 8px; border-radius: 12px; background: rgba(var(--rz-primary-rgb), 0.12); border: 1px solid var(--rz-primary); font-size: 11px; font-weight: 700; color: var(--rz-primary);"

                    span { sprintf "Filtered by Order: %s" ordNr }

                    button {
                        attr.style
                            "cursor: pointer; background: transparent; border: none; color: var(--rz-primary); font-size: 11px; padding: 0;"

                        on.click(fun _ -> onClearFilter())
                        "✕"
                    }
                }
        }

        // Right: Fast Action Buttons
        div {
            attr.style "display: flex; align-items: center; gap: 6px;"

            Rz.button(
                "Authorize Shift (+8h)",
                onClick = (fun _ -> onAddShift()),
                icon = "more_time",
                style = ButtonStyle.Primary
            )

            Rz.button(
                "Schedule Maintenance",
                onClick = (fun _ -> onMaintenance()),
                icon = "build",
                style = ButtonStyle.Light
            )

            Rz.button(
                "Reallocate Workload",
                onClick = (fun _ -> onReallocate()),
                icon = "alt_route",
                style = ButtonStyle.Light
            )

            Rz.button(
                "Explain Bottleneck",
                onClick = (fun _ -> onExplain()),
                icon = "auto_awesome",
                style = ButtonStyle.Info
            )
        }
    }

let renderOperationsDataGrid
    (operations: ProductionOperation list)
    (selectedOpId: string option)
    (onSelectOp: string -> unit)
    : Node =
    div {
        attr.style
            "border: 1px solid var(--rz-border-color); border-radius: 6px; overflow: hidden; background: var(--rz-base-background-color); margin-top: 6px;"

        table {
            attr.style "width: 100%; border-collapse: collapse; font-size: 11.5px;"

            thead {
                attr.style "background: rgba(0,0,0,0.03); border-bottom: 2px solid var(--rz-border-color);"

                tr {
                    th {
                        attr.style "padding: 8px 10px; text-align: left; font-weight: 700; color: var(--rz-text-color);"
                        "OPERATION ID"
                    }

                    th {
                        attr.style "padding: 8px 10px; text-align: left; font-weight: 700; color: var(--rz-text-color);"
                        "WORK ORDER"
                    }

                    th {
                        attr.style "padding: 8px 10px; text-align: left; font-weight: 700; color: var(--rz-text-color);"
                        "PRODUCT / SKU"
                    }

                    th {
                        attr.style "padding: 8px 10px; text-align: left; font-weight: 700; color: var(--rz-text-color);"
                        "WORK CENTER"
                    }

                    th {
                        attr.style "padding: 8px 10px; text-align: left; font-weight: 700; color: var(--rz-text-color);"
                        "OPERATION STEP"
                    }

                    th {
                        attr.style
                            "padding: 8px 10px; text-align: center; font-weight: 700; color: var(--rz-text-color);"

                        "START - END"
                    }

                    th {
                        attr.style
                            "padding: 8px 10px; text-align: right; font-weight: 700; color: var(--rz-text-color);"

                        "QUANTITY"
                    }

                    th {
                        attr.style
                            "padding: 8px 10px; text-align: right; font-weight: 700; color: var(--rz-text-color);"

                        "RUN / SETUP"
                    }

                    th {
                        attr.style
                            "padding: 8px 10px; text-align: center; font-weight: 700; color: var(--rz-text-color);"

                        "ROUTING FLOW"
                    }

                    th {
                        attr.style
                            "padding: 8px 10px; text-align: center; font-weight: 700; color: var(--rz-text-color);"

                        "FEASIBILITY"
                    }

                    th {
                        attr.style "padding: 8px 10px; text-align: left; font-weight: 700; color: var(--rz-text-color);"
                        "CUSTOMER PEG"
                    }
                }
            }

            tbody {
                if operations.IsEmpty then
                    tr {
                        td {
                            attr.colspan 11
                            attr.style "padding: 24px; text-align: center; color: var(--rz-text-secondary-color);"
                            "No scheduled operations match the current filter criteria."
                        }
                    }
                else
                    for op in operations do
                        let isSelected = selectedOpId = Some op.OperationId

                        let rowBg =
                            if isSelected then
                                "background: rgba(var(--rz-primary-rgb), 0.12); font-weight: 600;"
                            elif op.Status = "BottleneckConstrained" then
                                "background: rgba(220, 53, 69, 0.04);"
                            else
                                "background: transparent;"

                        tr {
                            attr.style(
                                sprintf
                                    "cursor: pointer; border-bottom: 1px solid var(--rz-border-color); transition: background 0.15s ease; %s"
                                    rowBg
                            )

                            on.click(fun _ -> onSelectOp op.OperationId)

                            td {
                                attr.style "padding: 7px 10px; font-weight: 700; color: var(--rz-primary);"
                                op.OperationId
                            }

                            td {
                                attr.style "padding: 7px 10px;"
                                op.OrderNumber
                            }

                            td {
                                attr.style "padding: 7px 10px;"

                                span {
                                    attr.style "font-weight: 600;"
                                    op.ItemId
                                }
                            }

                            td {
                                attr.style "padding: 7px 10px;"

                                span {
                                    attr.style
                                        "padding: 1px 6px; border-radius: 3px; background: rgba(0,0,0,0.05); font-weight: 600;"

                                    op.WorkCenterId
                                }
                            }

                            td {
                                attr.style "padding: 7px 10px;"
                                op.OperationStep
                            }

                            td {
                                attr.style
                                    "padding: 7px 10px; text-align: center; font-size: 10.5px; color: var(--rz-text-secondary-color);"

                                sprintf
                                    "%s - %s (%dd)"
                                    (op.PlannedStart.ToString("MMM dd"))
                                    (op.PlannedEnd.ToString("MMM dd"))
                                    op.DurationDays
                            }

                            td {
                                attr.style "padding: 7px 10px; text-align: right; font-weight: 600;"
                                sprintf "%.0f EA" op.Quantity
                            }

                            td {
                                attr.style "padding: 7px 10px; text-align: right;"
                                sprintf "%.1fh / %.1fh" op.RunHours op.SetupHours
                            }

                            td {
                                attr.style "padding: 7px 10px; text-align: center;"

                                match op.PrecedingOperationId, op.SucceedingOperationId with
                                | None, Some succ ->
                                    span {
                                        attr.style "font-size: 10.5px; color: var(--rz-primary);"
                                        sprintf "Start ➔ %s" succ
                                    }
                                | Some prec, Some succ ->
                                    span {
                                        attr.style "font-size: 10.5px; color: var(--rz-primary);"
                                        sprintf "%s ➔ %s" prec succ
                                    }
                                | Some prec, None ->
                                    span {
                                        attr.style "font-size: 10.5px; color: var(--rz-success);"
                                        sprintf "%s ➔ Complete" prec
                                    }
                                | None, None ->
                                    span {
                                        attr.style "font-size: 10.5px; color: var(--rz-text-secondary-color);"
                                        "Standalone"
                                    }
                            }

                            td {
                                attr.style "padding: 7px 10px; text-align: center;"

                                let badgeColor, badgeBg, text =
                                    match op.Feasibility with
                                    | ScheduleFeasibilityStatus.FullyFeasible ->
                                        "var(--rz-success)", "var(--rz-success-lighter)", "Feasible"
                                    | ScheduleFeasibilityStatus.ConditionallyFeasible ->
                                        "var(--rz-warning-dark)", "var(--rz-warning-lighter)", "Near Limit"
                                    | ScheduleFeasibilityStatus.Infeasible ->
                                        "var(--rz-danger)", "var(--rz-danger-lighter)", "Bottleneck Delayed"

                                span {
                                    attr.style(
                                        sprintf
                                            "padding: 2px 7px; border-radius: 10px; font-size: 10px; font-weight: 700; color: %s; background: %s;"
                                            badgeColor
                                            badgeBg
                                    )

                                    text
                                }
                            }

                            td {
                                attr.style "padding: 7px 10px;"

                                span {
                                    attr.style "font-weight: 600; color: var(--rz-primary);"
                                    op.PeggedCustomer
                                }
                            }
                        }
            }
        }
    }

let renderOperationDetailsDrawer
    (op: ProductionOperation)
    (activeTab: OperationDetailTab)
    (onSelectTab: OperationDetailTab -> unit)
    (onClose: unit -> unit)
    (onAddShift: unit -> unit)
    (onReallocate: unit -> unit)
    (onExplain: unit -> unit)
    : Node =
    div {
        attr.style
            "border: 1px solid var(--rz-primary); border-radius: 8px; background: var(--rz-base-background-color); margin-top: 10px; box-shadow: 0 4px 12px rgba(0,0,0,0.08); overflow: hidden;"

        // Header
        div {
            attr.style
                "display: flex; align-items: center; justify-content: space-between; padding: 10px 14px; background: rgba(var(--rz-primary-rgb), 0.08); border-bottom: 1px solid var(--rz-border-color);"

            div {
                attr.style "display: flex; align-items: center; gap: 8px;"

                span {
                    attr.``class`` "rzi"
                    attr.style "color: var(--rz-primary); font-size: 18px;"
                    "manufacturing"
                }

                span {
                    attr.style "font-weight: 800; font-size: 13px; color: var(--rz-text-color);"
                    sprintf "Operation Details: %s — %s (%s)" op.OperationId op.OperationStep op.ItemId
                }
            }

            button {
                attr.style
                    "cursor: pointer; background: transparent; border: none; font-size: 16px; color: var(--rz-text-secondary-color); font-weight: 700;"

                on.click(fun _ -> onClose())
                "✕"
            }
        }

        let tabBtn (title: string) (icon: string) (isSelected: bool) (t: OperationDetailTab) =
            let style =
                if isSelected then
                    "padding: 4px 12px; border-radius: 4px; font-size: 11px; font-weight: 700; background: var(--rz-primary); color: white; border: none; cursor: pointer; display: flex; align-items: center; gap: 6px;"
                else
                    "padding: 4px 12px; border-radius: 4px; font-size: 11px; font-weight: 600; background: transparent; color: var(--rz-text-color); border: none; cursor: pointer; display: flex; align-items: center; gap: 6px;"

            button {
                attr.style style
                on.click(fun _ -> onSelectTab t)

                span {
                    attr.``class`` "rzi"
                    attr.style "font-size: 14px;"
                    icon
                }

                title
            }

        // Tab Selector (Quintiq Pattern: Input Materials, Resources, Campaigns, AI Copilot)
        div {
            attr.style
                "display: flex; align-items: center; gap: 4px; padding: 6px 14px; border-bottom: 1px solid var(--rz-border-color); background: rgba(0,0,0,0.01);"

            tabBtn "Input Materials (BOM Readiness)" "inventory_2" (activeTab = InputMaterialsTab) InputMaterialsTab
            tabBtn "Resource & Tooling Specs" "precision_manufacturing" (activeTab = ResourceSpecsTab) ResourceSpecsTab
            tabBtn "Campaign & Setup Matrix" "tune" (activeTab = CampaignSetupTab) CampaignSetupTab
            tabBtn "AI Decision Copilot" "auto_awesome" (activeTab = AiCopilotTab) AiCopilotTab
        }

        // Tab Body
        div {
            attr.style "padding: 14px;"

            match activeTab with
            | InputMaterialsTab ->
                div {
                    attr.style "display: flex; flex-direction: column; gap: 8px;"

                    if op.InputMaterials.IsEmpty then
                        div {
                            attr.style "padding: 12px; font-size: 11.5px; color: var(--rz-text-secondary-color);"
                            "No component consumption required for this intermediate processing step."
                        }
                    else
                        table {
                            attr.style "width: 100%; border-collapse: collapse; font-size: 11.5px;"

                            thead {
                                attr.style
                                    "background: rgba(0,0,0,0.02); border-bottom: 1px solid var(--rz-border-color);"

                                tr {
                                    th {
                                        attr.style "padding: 6px 8px; text-align: left;"
                                        "COMPONENT SKU"
                                    }

                                    th {
                                        attr.style "padding: 6px 8px; text-align: right;"
                                        "REQUIRED QTY"
                                    }

                                    th {
                                        attr.style "padding: 6px 8px; text-align: right;"
                                        "ON-HAND / ALLOCATED"
                                    }

                                    th {
                                        attr.style "padding: 6px 8px; text-align: center;"
                                        "STATUS"
                                    }

                                    th {
                                        attr.style "padding: 6px 8px; text-align: left;"
                                        "PROVENANCE NOTICE"
                                    }
                                }
                            }

                            tbody {
                                for mat in op.InputMaterials do
                                    tr {
                                        attr.style "border-bottom: 1px solid var(--rz-border-color);"

                                        td {
                                            attr.style "padding: 6px 8px; font-weight: 600;"
                                            mat.ComponentItemId
                                        }

                                        td {
                                            attr.style "padding: 6px 8px; text-align: right;"
                                            sprintf "%.0f %s" mat.RequiredQuantity mat.UnitOfMeasure
                                        }

                                        td {
                                            attr.style "padding: 6px 8px; text-align: right;"
                                            sprintf "%.0f %s" mat.AvailableQuantity mat.UnitOfMeasure
                                        }

                                        td {
                                            attr.style "padding: 6px 8px; text-align: center;"

                                            span {
                                                attr.style
                                                    "padding: 2px 7px; border-radius: 10px; font-size: 9.5px; font-weight: 700; color: var(--rz-success); background: var(--rz-success-lighter);"

                                                "Ready in Stock"
                                            }
                                        }

                                        td {
                                            attr.style
                                                "padding: 6px 8px; color: var(--rz-text-secondary-color); font-size: 10.5px;"

                                            mat.LeadTimeNotice
                                        }
                                    }
                            }
                        }
                }

            | ResourceSpecsTab ->
                div {
                    attr.style "display: grid; grid-template-columns: repeat(3, 1fr); gap: 12px; font-size: 11.5px;"

                    div {
                        attr.style "padding: 10px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                        div {
                            attr.style "color: var(--rz-text-secondary-color); font-size: 10.5px;"
                            "Primary Assigned Work Center"
                        }

                        div {
                            attr.style
                                "font-weight: 700; font-size: 13px; color: var(--rz-text-color); margin-top: 2px;"

                            op.WorkCenterId
                        }
                    }

                    div {
                        attr.style "padding: 10px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                        div {
                            attr.style "color: var(--rz-text-secondary-color); font-size: 10.5px;"
                            "Nominal Process Speed"
                        }

                        div {
                            attr.style
                                "font-weight: 700; font-size: 13px; color: var(--rz-text-color); margin-top: 2px;"

                            "25.0 units / hour"
                        }
                    }

                    div {
                        attr.style "padding: 10px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                        div {
                            attr.style "color: var(--rz-text-secondary-color); font-size: 10.5px;"
                            "Shift Allocation & Crew"
                        }

                        div {
                            attr.style
                                "font-weight: 700; font-size: 13px; color: var(--rz-text-color); margin-top: 2px;"

                            "Shift 1 (08:00 - 16:30, Certified Crew)"
                        }
                    }
                }

            | CampaignSetupTab ->
                div {
                    attr.style "display: grid; grid-template-columns: repeat(3, 1fr); gap: 12px; font-size: 11.5px;"

                    div {
                        attr.style "padding: 10px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                        div {
                            attr.style "color: var(--rz-text-secondary-color); font-size: 10.5px;"
                            "Campaign Lot Identifier"
                        }

                        div {
                            attr.style
                                "font-weight: 700; font-size: 13px; color: var(--rz-text-color); margin-top: 2px;"

                            op.CampaignId
                        }
                    }

                    div {
                        attr.style "padding: 10px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                        div {
                            attr.style "color: var(--rz-text-secondary-color); font-size: 10.5px;"
                            "Sequence Changeover Type"
                        }

                        div {
                            attr.style
                                "font-weight: 700; font-size: 13px; color: var(--rz-text-color); margin-top: 2px;"

                            "ProductFamilyChange (1.5h Setup)"
                        }
                    }

                    div {
                        attr.style "padding: 10px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                        div {
                            attr.style "color: var(--rz-text-secondary-color); font-size: 10.5px;"
                            "Deep Cleaning / Washdown"
                        }

                        div {
                            attr.style
                                "font-weight: 700; font-size: 13px; color: var(--rz-text-color); margin-top: 2px;"

                            "Standard Dry Wipe (15m Included)"
                        }
                    }
                }

            | AiCopilotTab ->
                div {
                    attr.style "display: flex; flex-direction: column; gap: 10px;"

                    if op.Status = "BottleneckConstrained" then
                        div {
                            attr.style
                                "padding: 12px; background: rgba(220, 53, 69, 0.08); border: 1px solid var(--rz-danger); border-radius: 6px;"

                            div {
                                attr.style
                                    "font-weight: 700; color: var(--rz-danger); font-size: 12px; margin-bottom: 4px;"

                                "⚠ Active Bottleneck Conflict on PackagingLine-1"
                            }

                            div {
                                attr.style "font-size: 11.5px; color: var(--rz-text-color); line-height: 1.4;"
                                "Workload spike of 180.0h exceeds fleet threshold 168.0h (+12.0h over-capacity) due to overlapping packaging runs of Drive-1TB and Battery-Pro. High probability of 3-day delivery breach for TitanCloud and GlobalLogistics."
                            }

                            div {
                                attr.style "display: flex; align-items: center; gap: 8px; margin-top: 10px;"

                                Rz.button(
                                    "Authorize Overtime Shift (+8h)",
                                    onClick = (fun _ -> onAddShift()),
                                    icon = "more_time",
                                    style = ButtonStyle.Danger
                                )

                                Rz.button(
                                    "Offload to Secondary Station (-16.7h)",
                                    onClick = (fun _ -> onReallocate()),
                                    icon = "alt_route",
                                    style = ButtonStyle.Warning
                                )

                                Rz.button(
                                    "Explain Bottleneck (AI Reasoning)",
                                    onClick = (fun _ -> onExplain()),
                                    icon = "auto_awesome",
                                    style = ButtonStyle.Light
                                )
                            }
                        }
                    else
                        div {
                            attr.style
                                "padding: 12px; background: rgba(40, 167, 69, 0.08); border: 1px solid var(--rz-success); border-radius: 6px;"

                            div {
                                attr.style
                                    "font-weight: 700; color: var(--rz-success); font-size: 12px; margin-bottom: 4px;"

                                "✓ Finite Feasibility Confirmed"
                            }

                            div {
                                attr.style "font-size: 11.5px; color: var(--rz-text-color);"
                                "All upstream BOM components are verified on-hand. Machine capacity, tooling, and labor shifts are fully satisfied without queue delays."
                            }
                        }
                }
        }
    }

let renderOperatingEnvelopes (schedules: WorkCenterSchedule list) : Node =
    if schedules.IsEmpty then
        div {
            attr.style
                "display: flex; flex-direction: column; align-items: center; justify-content: center; height: 320px; color: var(--rz-text-secondary-color); font-size: 13px; gap: 8px;"

            span {
                attr.``class`` "rzi"
                attr.style "font-size: 32px; color: var(--rz-text-disabled-color);"
                "bar_chart"
            }

            "No active capacity positions available. Ingest telemetry or run assessment to populate envelopes."
        }
    else
        div {
            attr.style
                "display: grid; grid-template-columns: repeat(auto-fit, minmax(360px, 1fr)); gap: 16px; padding: 8px 0;"

            for wc in schedules do
                div {
                    attr.style
                        """
                        background: var(--rz-base-background-color);
                        border: 1px solid var(--rz-border-color);
                        border-radius: 8px;
                        padding: 16px;
                        display: flex;
                        flex-direction: column;
                        gap: 12px;
                        box-shadow: 0 2px 6px rgba(0,0,0,0.03);
                        """

                    div {
                        attr.style
                            "display: flex; align-items: center; justify-content: space-between; border-bottom: 1px solid var(--rz-border-color); padding-bottom: 8px;"

                        div {
                            span {
                                attr.style "font-weight: 700; font-size: 14px; color: var(--rz-text-color);"
                                wc.ResourceId
                            }

                            div {
                                attr.style "font-size: 11px; color: var(--rz-text-secondary-color);"
                                wc.DisplayName
                            }
                        }

                        span {
                            let bStyle = statusBadgeStyle wc.Status

                            attr.style(
                                sprintf
                                    "font-size: 11px; font-weight: 700; padding: 2px 8px; border-radius: 4px; %s"
                                    bStyle
                            )

                            string wc.Status
                        }
                    }

                    div {
                        attr.style "display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px; text-align: center;"

                        div {
                            attr.style "padding: 8px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                            div {
                                attr.style "font-size: 10px; color: var(--rz-text-secondary-color);"
                                "Target Upper"
                            }

                            div {
                                attr.style "font-size: 13px; font-weight: 700; color: var(--rz-text-color);"
                                sprintf "%.0fh" wc.Envelope.TargetUpperHours
                            }
                        }

                        div {
                            attr.style "padding: 8px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                            div {
                                attr.style "font-size: 10px; color: var(--rz-text-secondary-color);"
                                "Max Planned"
                            }

                            div {
                                attr.style "font-size: 13px; font-weight: 700; color: var(--rz-text-color);"
                                sprintf "%.0fh" wc.Envelope.MaxPlannedHours
                            }
                        }

                        div {
                            attr.style "padding: 8px; background: rgba(0,0,0,0.02); border-radius: 6px;"

                            div {
                                attr.style "font-size: 10px; color: var(--rz-text-secondary-color);"
                                "Absolute Cap"
                            }

                            div {
                                attr.style "font-size: 13px; font-weight: 700; color: var(--rz-text-color);"
                                sprintf "%.0fh" wc.Envelope.AbsoluteCapacityHours
                            }
                        }
                    }

                    div {
                        attr.style "display: flex; flex-direction: column; gap: 4px; margin-top: 4px;"

                        div {
                            attr.style "display: flex; justify-content: space-between; font-size: 11px;"

                            span {
                                attr.style "color: var(--rz-text-secondary-color);"
                                "Current Scheduled Load"
                            }

                            span {
                                let clr = statusColor wc.Status
                                attr.style(sprintf "font-weight: 700; color: %s;" clr)
                                sprintf "%.1fh (%.1f%%)" wc.LoadHours wc.UtilizationPct
                            }
                        }

                        div {
                            attr.style
                                "width: 100%; height: 22px; background: var(--rz-secondary-lighter); border-radius: 4px; position: relative; overflow: hidden; border: 1px solid var(--rz-border-color);"

                            let safeCap = max 1.0m wc.Envelope.AbsoluteCapacityHours
                            let targetPct = (float(wc.Envelope.TargetUpperHours / safeCap)) * 100.0

                            div {
                                attr.style(
                                    sprintf
                                        "position: absolute; left: %.1f%%; top: 0; bottom: 0; width: 2px; background: var(--rz-warning); z-index: 2;"
                                        targetPct
                                )

                                attr.title(sprintf "Target Upper Buffer: %.0fh" wc.Envelope.TargetUpperHours)
                            }

                            let maxPlannedPct = (float(wc.Envelope.MaxPlannedHours / safeCap)) * 100.0

                            div {
                                attr.style(
                                    sprintf
                                        "position: absolute; left: %.1f%%; top: 0; bottom: 0; width: 2px; background: var(--rz-danger); z-index: 2;"
                                        maxPlannedPct
                                )

                                attr.title(sprintf "Max Planned Capacity: %.0fh" wc.Envelope.MaxPlannedHours)
                            }

                            let loadFillPct = min 100.0 ((float(wc.LoadHours / safeCap)) * 100.0)

                            div {
                                let clr = statusColor wc.Status

                                attr.style(
                                    sprintf
                                        "height: 100%%; width: %.1f%%; background: %s; opacity: 0.85; transition: width 0.3s ease;"
                                        loadFillPct
                                        clr
                                )
                            }
                        }
                    }
                }
        }

let render (ctx: ComponentRenderContext) (dispatch: ComponentEvent -> unit) : Node =
    let activeTab =
        match ctx.Configuration.Parameters |> Map.tryFind "ActiveStudioTab" with
        | Some(StringValue "Envelopes") -> OperatingEnvelopes
        | Some(StringValue "Table") -> PositionTable
        | _ -> GanttTimeline

    let baseDate = DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero)

    let allOperations = buildDefaultOperations baseDate

    let filterKind =
        match ctx.Configuration.Parameters |> Map.tryFind "FilterKind" with
        | Some(StringValue "Resource") -> "Resource"
        | Some(StringValue "Group") -> "Group"
        | Some(StringValue "Cell") -> "Cell"
        | Some(StringValue "Order") -> "Order"
        | _ -> "All"

    let filterVal =
        match ctx.Configuration.Parameters |> Map.tryFind "FilterValue" with
        | Some(StringValue v) -> v
        | _ -> ""

    let activeFilter =
        match filterKind with
        | "Resource" when not(String.IsNullOrWhiteSpace filterVal) -> ByResource filterVal
        | "Group" when not(String.IsNullOrWhiteSpace filterVal) -> ByGroup filterVal
        | "Cell" when not(String.IsNullOrWhiteSpace filterVal) && filterVal.Contains("#") ->
            let parts = filterVal.Split('#')
            let res = parts.[0]
            let day = if parts.Length > 1 then Int32.Parse parts.[1] else 0
            ByCell(res, day)
        | "Order" when not(String.IsNullOrWhiteSpace filterVal) -> ByOrder filterVal
        | _ -> AllOperations

    let selectedOrderId =
        match ctx.Configuration.Parameters |> Map.tryFind "SelectedOrderId" with
        | Some(StringValue o) when not(String.IsNullOrWhiteSpace o) -> Some o
        | _ -> None

    let selectedOpId =
        match ctx.Configuration.Parameters |> Map.tryFind "SelectedOperationId" with
        | Some(StringValue op) when not(String.IsNullOrWhiteSpace op) -> Some op
        | _ -> None

    let activeDetailTab =
        match ctx.Configuration.Parameters |> Map.tryFind "ActiveDetailTab" with
        | Some(StringValue "Resources") -> ResourceSpecsTab
        | Some(StringValue "Campaign") -> CampaignSetupTab
        | Some(StringValue "AiCopilot") -> AiCopilotTab
        | _ -> InputMaterialsTab

    let collapsedGroupsStr =
        match ctx.Configuration.Parameters |> Map.tryFind "CollapsedGroups" with
        | Some(StringValue s) -> s
        | _ -> ""

    let collapsedGroups =
        if String.IsNullOrWhiteSpace collapsedGroupsStr then
            Set.empty
        else
            collapsedGroupsStr.Split(';', StringSplitOptions.RemoveEmptyEntries) |> Set.ofArray

    let onToggleGroup (groupId: string) =
        let newSet =
            if collapsedGroups.Contains groupId then
                collapsedGroups.Remove groupId
            else
                collapsedGroups.Add groupId

        let updatedStr = String.Join(";", newSet)
        let updatedParams = ctx.Configuration.Parameters |> Map.add "CollapsedGroups" (StringValue updatedStr)

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

    let onSelectResource (resId: string) =
        let nextFilterKind, nextFilterVal =
            match activeFilter with
            | ByResource cur when cur = resId -> "All", ""
            | _ -> "Resource", resId

        let updatedParams =
            ctx.Configuration.Parameters
            |> Map.add "FilterKind" (StringValue nextFilterKind)
            |> Map.add "FilterValue" (StringValue nextFilterVal)

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

        dispatch(SelectionChanged(if nextFilterKind = "Resource" then Some resId else None))

    let onSelectGroup (grpId: string) =
        let nextFilterKind, nextFilterVal =
            match activeFilter with
            | ByGroup cur when cur = grpId -> "All", ""
            | _ -> "Group", grpId

        let updatedParams =
            ctx.Configuration.Parameters
            |> Map.add "FilterKind" (StringValue nextFilterKind)
            |> Map.add "FilterValue" (StringValue nextFilterVal)

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

    let onSelectCell (resId: string) (dayIdx: int) =
        let cellKey = sprintf "%s#%d" resId dayIdx

        let nextFilterKind, nextFilterVal =
            match activeFilter with
            | ByCell(curRes, curDay) when curRes = resId && curDay = dayIdx -> "All", ""
            | _ -> "Cell", cellKey

        let updatedParams =
            ctx.Configuration.Parameters
            |> Map.add "FilterKind" (StringValue nextFilterKind)
            |> Map.add "FilterValue" (StringValue nextFilterVal)

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

        dispatch(SelectionChanged(if nextFilterKind = "Cell" then Some resId else None))

    let onSelectOrder (ordNr: string) =
        let isSame = selectedOrderId = Some ordNr
        let nextOrd = if isSame then None else Some ordNr

        let updatedParams =
            ctx.Configuration.Parameters
            |> (fun m ->
                if isSame then
                    m
                    |> Map.remove "SelectedOrderId"
                    |> Map.add "FilterKind" (StringValue "All")
                    |> Map.remove "FilterValue"
                else
                    m
                    |> Map.add "SelectedOrderId" (StringValue ordNr)
                    |> Map.add "FilterKind" (StringValue "Order")
                    |> Map.add "FilterValue" (StringValue ordNr))

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

    let onClearOrder () =
        let updatedParams =
            ctx.Configuration.Parameters
            |> Map.remove "SelectedOrderId"
            |> Map.add "FilterKind" (StringValue "All")
            |> Map.remove "FilterValue"

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

    let onClearFilter () =
        let updatedParams =
            ctx.Configuration.Parameters
            |> Map.add "FilterKind" (StringValue "All")
            |> Map.remove "FilterValue"
            |> Map.remove "SelectedOrderId"

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

        dispatch(SelectionChanged None)

    let onSelectOperation (opId: string) =
        let nextOp = if selectedOpId = Some opId then "" else opId
        let updatedParams = ctx.Configuration.Parameters |> Map.add "SelectedOperationId" (StringValue nextOp)

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

    let onSelectDetailTab (t: OperationDetailTab) =
        let tabStr =
            match t with
            | InputMaterialsTab -> "Materials"
            | ResourceSpecsTab -> "Resources"
            | CampaignSetupTab -> "Campaign"
            | AiCopilotTab -> "AiCopilot"

        let updatedParams = ctx.Configuration.Parameters |> Map.add "ActiveDetailTab" (StringValue tabStr)

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

    let onCloseDetailDrawer () =
        let updatedParams = ctx.Configuration.Parameters |> Map.remove "SelectedOperationId"

        dispatch(
            ConfigurationChangeRequested
                { ctx.Configuration with
                    Parameters = updatedParams
                }
        )

    let schedules: WorkCenterSchedule list =
        match ctx.Data with
        | Tabular rows -> rows |> List.map(parseRowToSchedule allOperations)
        | _ -> []

    // Filter operations according to 3-Way Cross Filter
    let filteredOperations =
        match activeFilter with
        | AllOperations -> allOperations
        | ByResource resId -> allOperations |> List.filter(fun o -> o.WorkCenterId = resId)
        | ByGroup grpId ->
            let matchedWcs =
                schedules
                |> List.filter(fun w ->
                    let gName, _ = resourceGroupOf w.ResourceId
                    let gId = gName.Replace(" ", "-").ToLowerInvariant()
                    gId = grpId)
                |> List.map(fun w -> w.ResourceId)
                |> Set.ofList

            allOperations |> List.filter(fun o -> matchedWcs.Contains o.WorkCenterId)
        | ByCell(resId, dayIdx) ->
            allOperations
            |> List.filter(fun o ->
                o.WorkCenterId = resId && dayIdx >= o.StartDayIndex && dayIdx < o.StartDayIndex + o.DurationDays)
        | ByOrder ordNr -> allOperations |> List.filter(fun o -> o.OrderNumber = ordNr)

    let selectedOperationOpt =
        match selectedOpId with
        | Some opId -> allOperations |> List.tryFind(fun o -> o.OperationId = opId)
        | None -> None

    let targetResourceKey =
        match activeFilter with
        | ByResource rId -> Some rId
        | ByCell(rId, _) -> Some rId
        | _ -> schedules |> List.tryHead |> Option.map(fun w -> w.ResourceId)

    let onExecuteAction (actionId: ActionDefId) =
        match targetResourceKey with
        | Some rKey -> dispatch(ActionRequested(actionId, [ rKey ], NoPayload))
        | None -> ()

    let bottleneckList =
        schedules
        |> List.filter(fun s ->
            s.Bottleneck = BottleneckAssessmentStatus.CurrentBottleneck
            || s.Status = CapacityUtilizationStatus.Overloaded)

    let bottleneckSummary =
        match bottleneckList with
        | [] -> "No Active Bottlenecks"
        | [ b ] -> sprintf "1 Bottleneck Active: %s (%.1f%%)" b.ResourceId b.UtilizationPct
        | head :: _ ->
            sprintf "%d Bottlenecks Active (e.g. %s: %.1f%%)" bottleneckList.Length head.ResourceId head.UtilizationPct

    let avgFleetUtil =
        if schedules.IsEmpty then
            0.0m
        else
            (schedules |> List.sumBy(fun s -> s.UtilizationPct)) / decimal schedules.Length

    div {
        attr.style
            """
            display: flex;
            flex-direction: column;
            height: 100%;
            width: 100%;
            background: var(--rz-base-background-color);
            border: 1px solid var(--rz-border-color);
            border-radius: 8px;
            padding: 12px 16px;
            box-sizing: border-box;
            overflow-y: auto;
            """

        // Top Studio Toolbar & KPI Metrics
        div {
            attr.style
                "display: flex; align-items: center; justify-content: space-between; border-bottom: 1px solid var(--rz-border-color); padding-bottom: 10px; margin-bottom: 10px; flex-wrap: wrap; gap: 8px;"

            // Left: Title & Fleet Summary
            div {
                attr.style "display: flex; align-items: center; gap: 8px;"

                span {
                    attr.``class`` "rzi"
                    attr.style "font-size: 1.4rem; color: var(--rz-primary);"
                    "view_timeline"
                }

                div {
                    div {
                        attr.style "font-weight: 700; font-size: 15px; color: var(--rz-text-color);"
                        "Capacity Planning Studio — Gantt & Operations Workbench"
                    }

                    div {
                        attr.style "font-size: 11px; color: var(--rz-text-secondary-color);"

                        sprintf
                            "Active Fleet: %d Work Centers · 3 Work Orders · 9 Planned Operations · Scope: PS-GLOBAL-SUPPLY-CHAIN"
                            schedules.Length
                    }
                }
            }

            // Middle: Fleet KPI Badges
            div {
                attr.style "display: flex; align-items: center; gap: 8px; flex-wrap: wrap;"

                span {
                    let hasBottleneck = not bottleneckList.IsEmpty
                    let badgeColor = if hasBottleneck then "var(--rz-danger)" else "var(--rz-success)"
                    let badgeBg = if hasBottleneck then "rgba(220, 53, 69, 0.12)" else "rgba(40, 167, 69, 0.12)"
                    let badgeBorder = if hasBottleneck then "rgba(220, 53, 69, 0.3)" else "rgba(40, 167, 69, 0.3)"

                    attr.style(
                        sprintf
                            "padding: 3px 8px; border-radius: 12px; font-size: 11px; font-weight: 600; background: %s; color: %s; border: 1px solid %s;"
                            badgeBg
                            badgeColor
                            badgeBorder
                    )

                    bottleneckSummary
                }

                span {
                    let utilColor =
                        if avgFleetUtil > 100.0m then "var(--rz-danger)"
                        elif avgFleetUtil >= 85.0m then "var(--rz-warning-dark)"
                        else "var(--rz-success)"

                    let utilBg =
                        if avgFleetUtil > 100.0m then "rgba(220, 53, 69, 0.12)"
                        elif avgFleetUtil >= 85.0m then "rgba(255, 193, 7, 0.15)"
                        else "rgba(40, 167, 69, 0.12)"

                    let utilBorder =
                        if avgFleetUtil > 100.0m then "rgba(220, 53, 69, 0.3)"
                        elif avgFleetUtil >= 85.0m then "rgba(255, 193, 7, 0.4)"
                        else "rgba(40, 167, 69, 0.3)"

                    attr.style(
                        sprintf
                            "padding: 3px 8px; border-radius: 12px; font-size: 11px; font-weight: 600; background: %s; color: %s; border: 1px solid %s;"
                            utilBg
                            utilColor
                            utilBorder
                    )

                    sprintf "Fleet Utilization: %.1f%%" avgFleetUtil
                }
            }

            // Right: Studio Tab Buttons & Refresh
            div {
                attr.style "display: flex; align-items: center; gap: 6px;"

                Rz.button(
                    "Gantt & Operations",
                    onClick =
                        (fun _ ->
                            let updated =
                                { ctx.Configuration with
                                    Parameters =
                                        ctx.Configuration.Parameters |> Map.add "ActiveStudioTab" (StringValue "Gantt")
                                }

                            dispatch(ConfigurationChangeRequested updated)),
                    style = (if activeTab = GanttTimeline then ButtonStyle.Primary else ButtonStyle.Light),
                    icon = "view_timeline"
                )

                Rz.button(
                    "Operating Envelopes",
                    onClick =
                        (fun _ ->
                            let updated =
                                { ctx.Configuration with
                                    Parameters =
                                        ctx.Configuration.Parameters
                                        |> Map.add "ActiveStudioTab" (StringValue "Envelopes")
                                }

                            dispatch(ConfigurationChangeRequested updated)),
                    style =
                        (if activeTab = OperatingEnvelopes then
                             ButtonStyle.Primary
                         else
                             ButtonStyle.Light),
                    icon = "bar_chart"
                )

                Rz.button(
                    "Position Grid",
                    onClick =
                        (fun _ ->
                            let updated =
                                { ctx.Configuration with
                                    Parameters =
                                        ctx.Configuration.Parameters |> Map.add "ActiveStudioTab" (StringValue "Table")
                                }

                            dispatch(ConfigurationChangeRequested updated)),
                    style = (if activeTab = PositionTable then ButtonStyle.Primary else ButtonStyle.Light),
                    icon = "table_rows"
                )

                Rz.iconButton("refresh", onClick = (fun _ -> dispatch RefreshRequested), tooltip = "Refresh telemetry")
            }
        }

        // Main Studio Body
        div {
            attr.style "flex: 1; min-height: 0; display: flex; flex-direction: column;"

            match activeTab with
            | GanttTimeline ->
                div {
                    attr.style "display: flex; flex-direction: column; gap: 8px;"

                    // 1. Order Perspective & Routing Precedence Strip
                    renderOrderPerspectiveBar allOperations selectedOrderId onSelectOrder onClearOrder

                    // 2. Resource Hierarchy & Gantt Timeline (Machines on Top)
                    renderGanttTimeline
                        schedules
                        allOperations
                        activeFilter
                        selectedOrderId
                        collapsedGroups
                        onToggleGroup
                        onSelectResource
                        onSelectGroup
                        onSelectCell
                        onSelectOperation

                    // 3. Multi-Resource Daily Workload Histogram
                    renderDailyWorkloadHistogram schedules allOperations

                    // 4. Action Toolbar & Active Filter Indicator
                    renderActionBar
                        activeFilter
                        onClearFilter
                        (fun () -> onExecuteAction CapacityGrid.CapacityActions.addShift.Id)
                        (fun () -> onExecuteAction CapacityGrid.CapacityActions.maintenance.Id)
                        (fun () -> onExecuteAction CapacityGrid.CapacityActions.reallocate.Id)
                        (fun () -> onExecuteAction CapacityGrid.CapacityActions.explainBottleneck.Id)

                    // 5. Operations & Production Orders Data Grid (Operations on Bottom)
                    renderOperationsDataGrid filteredOperations selectedOpId onSelectOperation

                    // 6. Quintiq-Style Operation Details Inspector (BOM, Resources, Campaigns, AI Copilot)
                    match selectedOperationOpt with
                    | Some op ->
                        renderOperationDetailsDrawer
                            op
                            activeDetailTab
                            onSelectDetailTab
                            onCloseDetailDrawer
                            (fun () -> onExecuteAction CapacityGrid.CapacityActions.addShift.Id)
                            (fun () -> onExecuteAction CapacityGrid.CapacityActions.reallocate.Id)
                            (fun () -> onExecuteAction CapacityGrid.CapacityActions.explainBottleneck.Id)
                    | None -> ()
                }

            | OperatingEnvelopes -> renderOperatingEnvelopes schedules
            | PositionTable -> UniversalEnterpriseGrid.render ctx dispatch
        }
    }

let runtime: ComponentRuntime = { Render = render }

let registration: ComponentRegistration =
    {
        Definition = definition
        Schema = CapacityGrid.schema
        Runtime = runtime
    }
