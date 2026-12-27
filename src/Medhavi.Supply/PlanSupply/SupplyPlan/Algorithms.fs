/// SE-S-020 — Supply Planning Business Algorithms (Chapter 10)
/// Traces to: BA-S-015 (Balance Supply and Demand)
module Medhavi.Supply.PlanSupply.SupplyPlan.Algorithms

open System
open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Supply
open Model
open Policies


/// Input contract for BA-S-015
type BalancingInput =
    { DemandForecast: DemandForecastFact list
      InitialInventory: Map<ItemId * LocationId, decimal>
      SafetyStockBuffers: Map<ItemId * LocationId, decimal>
      BillOfMaterials: BomComponentFact list
      SourcingAllocations: SourcingAllocationFact list
      ItemResourceRoutings: Map<ItemId, PhysicalResourceId * int>
      NetworkLanes: (LocationId * LocationId) list
      ItemLeadTimeDays: Map<ItemId, int>
      ResourceCapacities: Map<PhysicalResourceId * int, decimal>
      DefaultUnitOfMeasure: UnitOfMeasureId
      CurrentTimestamp: Timestamp }

/// Output contract of BA-S-015
type BalancingResult =
    { PlannedOrders: PlannedSupplyOrder list
      ProjectedShortfalls: ShortfallRecord list
      ConstraintViolations: ConstraintViolationRecord list
      FeasibilityStatus: PlanFeasibilityStatus
      ServiceLevelAchieved: decimal
      MaxCapacityUtilization: decimal
      PlanStabilityScore: decimal
      PlanConfidenceScore: decimal }

type private SimulationState =
    { PlannedOrders: PlannedSupplyOrder list
      Shortfalls: ShortfallRecord list
      OnHandTracking: Map<ItemId * LocationId, decimal>
      GrossDemandMap: Map<ItemId * LocationId * int, DemandForecastFact list>
      DependentParentCount: Map<ItemId * LocationId * int, int>
      AllGrossDemands: DemandForecastFact list
      OrderSeq: int }

let private toDomainError (context: string) (err: obj) : DomainError =
    DomainError.validation $"{context}: {err}"

let private validateBomEdges (boms: BomComponentFact list) : Result<unit, DomainError> =
    boms
    |> List.fold
        (fun accRes comp ->
            match accRes with
            | Error e -> Error e
            | Ok() ->
                let edgeLabel =
                    $"{ItemId.value comp.ParentItem}->{ItemId.value comp.ComponentItem}"

                if comp.UsageQuantity <= 0m then
                    Error(DomainError.validation $"BOM edge '{edgeLabel}': UsageQuantity must be > 0, got {comp.UsageQuantity}.")
                elif comp.ScrapFactor < 0m then
                    Error(DomainError.validation $"BOM edge '{edgeLabel}': ScrapFactor must be >= 0, got {comp.ScrapFactor}.")
                elif comp.ProductionLeadTimeDays < 0 then
                    Error(
                        DomainError.validation
                            $"BOM edge '{edgeLabel}': ProductionLeadTimeDays must be >= 0, got {comp.ProductionLeadTimeDays}."
                    )
                else
                    Ok())
        (Ok())

/// Detects circular BOM references (BA-S-015 §10) and computes MRP low-level codes (0 = top-level root).
let private computeLowLevelCodes
    (boms: BomComponentFact list)
    (demandItems: ItemId list)
    : Result<Map<ItemId, int>, DomainError> =
    let childrenByParent =
        boms
        |> List.groupBy(fun b -> b.ParentItem)
        |> List.map(fun (p, edges) -> (p, edges |> List.map(fun e -> e.ComponentItem) |> List.distinct))
        |> Map.ofList

    let parentsByChild =
        boms
        |> List.groupBy(fun b -> b.ComponentItem)
        |> List.map(fun (c, edges) -> (c, edges |> List.map(fun e -> e.ParentItem) |> List.distinct))
        |> Map.ofList

    let allItems =
        [
            yield! demandItems
            for b in boms do
                yield b.ParentItem
                yield b.ComponentItem
        ]
        |> List.distinct

    let rec checkCycles (visiting: Set<ItemId>) (visited: Set<ItemId>) (node: ItemId) : Result<Set<ItemId>, DomainError> =
        if Set.contains node visiting then
            Error(
                ruleViolationWithDetail
                    ArsIdentifiers.Rules.supplyPlanDerivationSource
                    $"Circular BOM reference detected involving item '{ItemId.value node}'."
            )
        elif Set.contains node visited then
            Ok visited
        else
            let nextVisiting = Set.add node visiting
            let children = childrenByParent |> Map.tryFind node |> Option.defaultValue []

            children
            |> List.fold
                (fun accRes child ->
                    match accRes with
                    | Error e -> Error e
                    | Ok vis -> checkCycles nextVisiting vis child)
                (Ok visited)
            |> Result.map(Set.add node)

    result {
        let! _ =
            allItems
            |> List.fold
                (fun accRes item ->
                    match accRes with
                    | Error e -> Error e
                    | Ok vis -> checkCycles Set.empty vis item)
                (Ok Set.empty)

        // Acyclic graph guaranteed above; compute low-level code = max depth from any root.
        let rec computeCode (memo: Map<ItemId, int>) (item: ItemId) : int * Map<ItemId, int> =
            match Map.tryFind item memo with
            | Some code -> (code, memo)
            | None ->
                let parents = parentsByChild |> Map.tryFind item |> Option.defaultValue []

                let code, nextMemo =
                    match parents with
                    | [] -> (0, memo)
                    | ps ->
                        let maxParentCode, updatedMemo =
                            ps
                            |> List.fold
                                (fun (curMax, m) p ->
                                    let pCode, m2 = computeCode m p
                                    (max curMax pCode, m2))
                                (-1, memo)

                        (maxParentCode + 1, updatedMemo)

                (code, Map.add item code nextMemo)

        let llcMap =
            allItems
            |> List.fold (fun m item -> computeCode m item |> snd) Map.empty

        return llcMap
    }

let private resolveChildBucket (bucketSchedule: (int * DateTimeOffset) list) (childNeedTime: DateTimeOffset) : int =
    bucketSchedule
    |> List.filter(fun (_, needDate) -> needDate <= childNeedTime)
    |> List.sortByDescending(fun (bucket, needDate) -> (needDate, bucket))
    |> List.tryHead
    |> Option.map fst
    |> Option.defaultValue 1

let private subtractDays (baseTs: Timestamp) (days: int) (label: string) : Result<Timestamp, DomainError> =
    let target = (Timestamp.value baseTs).Subtract(TimeSpan.FromDays(float days))

    Timestamp.create target
    |> Result.mapError(fun err -> toDomainError label err)

let private createOrderQuantity (qty: decimal) (label: string) : Result<Quantity, DomainError> =
    Quantity.create qty |> Result.mapError(fun err -> toDomainError label err)

let private createOrderId (prefix: string) (seqNum: int) : Result<PlannedSupplyOrderId, DomainError> =
    PlannedSupplyOrderId.create(sprintf "%s-%d" prefix seqNum)
    |> Result.mapError(fun err -> toDomainError $"PlannedSupplyOrderId '{prefix}-{seqNum}'" err)

let private validateSourcingVector
    (item: ItemId)
    (sourcingOptions: SourcingAllocationFact list)
    : Result<SourcingAllocationFact list, DomainError> =
    let itemKey = ItemId.value item

    result {
        do!
            sourcingOptions
            |> List.fold
                (fun accRes s ->
                    match accRes with
                    | Error e -> Error e
                    | Ok() ->
                        if s.AllocationRatio < 0m || s.AllocationRatio > 1m then
                            Error(
                                ruleViolationWithDetail
                                    ArsIdentifiers.Rules.supplyPlanDerivationSource
                                    $"Sourcing allocation ratio for item '{itemKey}' supplier '{SupplierId.value s.Supplier}' must be in [0, 1], got {s.AllocationRatio}."
                            )
                        else
                            Ok())
                (Ok())

        let ratioSum = sourcingOptions |> List.sumBy(fun s -> s.AllocationRatio)

        if abs(ratioSum - 1.0m) > 0.0001m then
            return!
                Error(
                    ruleViolationWithDetail
                        ArsIdentifiers.Rules.supplyPlanDerivationSource
                        $"Sourcing allocation ratios for item '{itemKey}' sum to {ratioSum}, expected 1.0."
                )
        else
            return sourcingOptions |> List.filter(fun s -> s.AllocationRatio > 0m)
    }

/// BA-S-015: Balance Supply and Demand (Pure Stage 5 Constructive Functional Algorithm)
let balanceSupplyAndDemand
    (_: ConstraintRelaxationPolicy)
    (previousVersionOpt: SupplyPlanVersion option)
    (input: BalancingInput)
    : Result<BalancingResult, DomainError> =
    result {
        do! validateBomEdges input.BillOfMaterials

        let demandItems = input.DemandForecast |> List.map(fun d -> d.Item) |> List.distinct
        let! llcMap = computeLowLevelCodes input.BillOfMaterials demandItems

        let bomByParent =
            input.BillOfMaterials
            |> List.groupBy(fun b -> b.ParentItem)
            |> Map.ofList

        let bucketSchedule =
            input.DemandForecast
            |> List.groupBy(fun d -> d.PeriodBucket)
            |> List.map(fun (bucket, ds) -> (bucket, ds |> List.map(fun d -> Timestamp.value d.NeedDate) |> List.min))
            |> List.sortBy snd

        let initialGrossMap =
            input.DemandForecast
            |> List.groupBy(fun d -> (d.Item, d.Location, d.PeriodBucket))
            |> Map.ofList

        let initialSimState: SimulationState =
            { PlannedOrders = []
              Shortfalls = []
              OnHandTracking = input.InitialInventory
              GrossDemandMap = initialGrossMap
              DependentParentCount = Map.empty
              AllGrossDemands = input.DemandForecast
              OrderSeq = 1 }

        let maxLlc =
            if Map.isEmpty llcMap then
                0
            else
                llcMap |> Map.toList |> List.map snd |> List.max

        // Level-by-level MRP netting: parent PlannedProduction orders explode into child components at strictly higher LLC.
        let! finalSimState =
            [ 0..maxLlc ]
            |> List.fold
                (fun stateRes level ->
                    match stateRes with
                    | Error e -> Error e
                    | Ok state ->
                        let levelKeys =
                            state.GrossDemandMap
                            |> Map.toList
                            |> List.filter(fun ((item, _, _), _) ->
                                let code = llcMap |> Map.tryFind item |> Option.defaultValue 0
                                code = level)
                            |> List.sortBy(fun ((item, loc, bucket), _) -> (bucket, ItemId.value item, LocationId.value loc))

                        levelKeys
                        |> List.fold
                            (fun innerRes ((item, loc, period), demands) ->
                                result {
                                    let! curState = innerRes

                                    let grossDemandQty =
                                        demands |> List.sumBy(fun d -> Quantity.value d.Quantity)

                                    let currentOnHand =
                                        curState.OnHandTracking |> Map.tryFind (item, loc) |> Option.defaultValue 0m

                                    let safetyStock =
                                        input.SafetyStockBuffers |> Map.tryFind (item, loc) |> Option.defaultValue 0m

                                    let netRequirement = max 0m (grossDemandQty + safetyStock - currentOnHand)

                                    let dueDate =
                                        demands
                                        |> List.map(fun d -> d.NeedDate)
                                        |> List.minBy Timestamp.value

                                    if netRequirement > 0m then
                                        let! itemLeadDays =
                                            match Map.tryFind item input.ItemLeadTimeDays with
                                            | Some d when d >= 0 -> Ok d
                                            | Some d ->
                                                Error(
                                                    DomainError.validation
                                                        $"ItemLeadTimeDays for '{ItemId.value item}' must be >= 0, got {d}."
                                                )
                                            | None ->
                                                Error(DomainError.notFound("ItemLeadTimeDays", ItemId.value item))

                                        let! releaseDate =
                                            subtractDays dueDate itemLeadDays $"ReleaseDate({ItemId.value item})"

                                        let childEdges =
                                            bomByParent |> Map.tryFind item |> Option.defaultValue []

                                        let sourcingOptions =
                                            input.SourcingAllocations |> List.filter(fun s -> s.Item = item)

                                        if not childEdges.IsEmpty then
                                            let! (assignedResource, productionPriority) =
                                                match Map.tryFind item input.ItemResourceRoutings with
                                                | Some routing -> Ok routing
                                                | None ->
                                                    Error(
                                                        DomainError.notFound(
                                                            "ItemResourceRouting",
                                                            ItemId.value item
                                                        )
                                                    )

                                            let! orderId = createOrderId "ORD-PROD" curState.OrderSeq
                                            let! orderQty =
                                                createOrderQuantity netRequirement $"ProductionQty({ItemId.value item})"

                                            let downstreamJobs =
                                                curState.DependentParentCount
                                                |> Map.tryFind (item, loc, period)
                                                |> Option.defaultValue 0

                                            let order: PlannedSupplyOrder =
                                                { OrderId = orderId
                                                  Item = item
                                                  Location = loc
                                                  SupplyType = PlannedSupplyType.Production
                                                  Quantity = orderQty
                                                  UnitOfMeasure = input.DefaultUnitOfMeasure
                                                  ReleaseDate = releaseDate
                                                  DueDate = dueDate
                                                  AssignedResource = Some assignedResource
                                                  AssignedSupplier = None
                                                  SourceLocation = None
                                                  ProductionPriority = Some productionPriority
                                                  DeploymentPriority = None
                                                  IsExpedited = false
                                                  DownstreamDependentJobsCount = downstreamJobs }

                                            // BA-S-015 §7.1: additive scrap allowance σ(p, c) = 1 + ScrapFactor.
                                            let! (nextGrossMap, nextParentCount, nextAllGross) =
                                                childEdges
                                                |> List.fold
                                                    (fun accRes comp ->
                                                        result {
                                                            let! gMap, pCount, allG = accRes

                                                            let grossChildQty =
                                                                netRequirement
                                                                * comp.UsageQuantity
                                                                * (1m + comp.ScrapFactor)

                                                            let! childNeedTime =
                                                                subtractDays
                                                                    dueDate
                                                                    comp.ProductionLeadTimeDays
                                                                    $"ChildNeedDate({ItemId.value item}->{ItemId.value comp.ComponentItem})"

                                                            let! childQty =
                                                                createOrderQuantity
                                                                    grossChildQty
                                                                    $"DependentDemand({ItemId.value item}->{ItemId.value comp.ComponentItem})"

                                                            let childBucket =
                                                                resolveChildBucket
                                                                    bucketSchedule
                                                                    (Timestamp.value childNeedTime)

                                                            let depFact: DemandForecastFact =
                                                                { Item = comp.ComponentItem
                                                                  Location = loc
                                                                  PeriodBucket = childBucket
                                                                  Quantity = childQty
                                                                  NeedDate = childNeedTime }

                                                            let key = (comp.ComponentItem, loc, childBucket)
                                                            let existing = gMap |> Map.tryFind key |> Option.defaultValue []
                                                            let prevParents = pCount |> Map.tryFind key |> Option.defaultValue 0
                                                            return (Map.add key (depFact :: existing) gMap, Map.add key (prevParents + 1) pCount, depFact :: allG)
                                                        })
                                                    (Ok(curState.GrossDemandMap, curState.DependentParentCount, curState.AllGrossDemands))

                                            return
                                                { curState with
                                                    PlannedOrders = order :: curState.PlannedOrders
                                                    OnHandTracking =
                                                        Map.add
                                                            (item, loc)
                                                            (currentOnHand + netRequirement - grossDemandQty)
                                                            curState.OnHandTracking
                                                    GrossDemandMap = nextGrossMap
                                                    DependentParentCount = nextParentCount
                                                    AllGrossDemands = nextAllGross
                                                    OrderSeq = curState.OrderSeq + 1 }

                                        elif not sourcingOptions.IsEmpty then
                                            // BA-S-015 §7.5 & §7.6: validate Σ α_m = 1.0 and conserve exact total via residual on last supplier.
                                            let! positiveOptions = validateSourcingVector item sourcingOptions
                                            let lastIdx = positiveOptions.Length - 1

                                            let! (newOrders, nextSeq, _) =
                                                positiveOptions
                                                |> List.mapi(fun idx s -> (idx, s))
                                                |> List.fold
                                                    (fun accRes (idx, s) ->
                                                        result {
                                                            let! orders, seqNum, allocatedSoFar = accRes

                                                            let allocatedQty =
                                                                if idx = lastIdx then
                                                                    netRequirement - allocatedSoFar
                                                                else
                                                                    Math.Round(netRequirement * s.AllocationRatio, 6)

                                                            if allocatedQty > 0m then
                                                                let! orderId = createOrderId "ORD-PROC" seqNum

                                                                let! orderQty =
                                                                    createOrderQuantity
                                                                        allocatedQty
                                                                        $"ProcurementQty({ItemId.value item}@{SupplierId.value s.Supplier})"

                                                                let downstreamJobs =
                                                                    curState.DependentParentCount
                                                                    |> Map.tryFind (item, loc, period)
                                                                    |> Option.defaultValue 0

                                                                let order: PlannedSupplyOrder =
                                                                    { OrderId = orderId
                                                                      Item = item
                                                                      Location = loc
                                                                      SupplyType = PlannedSupplyType.Procurement
                                                                      Quantity = orderQty
                                                                      UnitOfMeasure = input.DefaultUnitOfMeasure
                                                                      ReleaseDate = releaseDate
                                                                      DueDate = dueDate
                                                                      AssignedResource = None
                                                                      AssignedSupplier = Some s.Supplier
                                                                      SourceLocation = None
                                                                      ProductionPriority = None
                                                                      DeploymentPriority = None
                                                                      IsExpedited = false
                                                                      DownstreamDependentJobsCount = downstreamJobs }

                                                                return (order :: orders, seqNum + 1, allocatedSoFar + allocatedQty)
                                                            else
                                                                return (orders, seqNum, allocatedSoFar)
                                                        })
                                                    (Ok([], curState.OrderSeq, 0m))

                                            return
                                                { curState with
                                                    PlannedOrders = newOrders @ curState.PlannedOrders
                                                    OnHandTracking =
                                                        Map.add
                                                            (item, loc)
                                                            (currentOnHand + netRequirement - grossDemandQty)
                                                            curState.OnHandTracking
                                                    OrderSeq = nextSeq }
                                        else
                                            // Per spec §8357 / A2: emit PlannedSupplyType.Transfer when an inbound lane has positive tracked stock.
                                            let candidateTransferOpt =
                                                input.NetworkLanes
                                                |> List.choose(fun (srcLoc, destLoc) ->
                                                    if destLoc = loc && srcLoc <> loc then
                                                        let srcAvail =
                                                            curState.OnHandTracking
                                                            |> Map.tryFind (item, srcLoc)
                                                            |> Option.defaultValue 0m

                                                        if srcAvail > 0m then Some(srcLoc, srcAvail) else None
                                                    else
                                                        None)
                                                |> List.sortBy(fun (srcLoc, srcAvail) -> (-srcAvail, LocationId.value srcLoc))
                                                |> List.tryHead

                                            let downstreamJobs =
                                                curState.DependentParentCount
                                                |> Map.tryFind (item, loc, period)
                                                |> Option.defaultValue 0

                                            match candidateTransferOpt with
                                            | Some(srcLoc, srcAvail) ->
                                                let xferAmount = min netRequirement srcAvail
                                                let remainingShortfall = netRequirement - xferAmount
                                                let! orderId = createOrderId "ORD-XFER" curState.OrderSeq
                                                let! xferQty =
                                                    createOrderQuantity xferAmount $"TransferQty({ItemId.value item})"

                                                let transferOrder: PlannedSupplyOrder =
                                                    { OrderId = orderId
                                                      Item = item
                                                      Location = loc
                                                      SupplyType = PlannedSupplyType.Transfer
                                                      Quantity = xferQty
                                                      UnitOfMeasure = input.DefaultUnitOfMeasure
                                                      ReleaseDate = releaseDate
                                                      DueDate = dueDate
                                                      AssignedResource = None
                                                      AssignedSupplier = None
                                                      SourceLocation = Some srcLoc
                                                      ProductionPriority = None
                                                      DeploymentPriority = Some DeploymentPriority.ServiceProtection
                                                      IsExpedited = false
                                                      DownstreamDependentJobsCount = downstreamJobs }

                                                let updatedTracking =
                                                    curState.OnHandTracking
                                                    |> Map.add (item, srcLoc) (srcAvail - xferAmount)
                                                    |> Map.add
                                                        (item, loc)
                                                        (max 0m (currentOnHand + xferAmount - grossDemandQty))

                                                let! nextShortfalls =
                                                    if remainingShortfall > 0m then
                                                        createOrderQuantity
                                                            remainingShortfall
                                                            $"ShortfallQty({ItemId.value item})"
                                                        |> Result.map(fun sfQty ->
                                                            { Item = item
                                                              Location = loc
                                                              PeriodBucket = period
                                                              ShortfallQuantity = sfQty
                                                              UnitOfMeasure = input.DefaultUnitOfMeasure
                                                              Reason =
                                                                $"Partial inbound transfer from '{LocationId.value srcLoc}'; residual unmet demand" }
                                                            :: curState.Shortfalls)
                                                    else
                                                        Ok curState.Shortfalls

                                                return
                                                    { curState with
                                                        PlannedOrders = transferOrder :: curState.PlannedOrders
                                                        Shortfalls = nextShortfalls
                                                        OnHandTracking = updatedTracking
                                                        OrderSeq = curState.OrderSeq + 1 }
                                            | None ->
                                                let! shortfallQty =
                                                    createOrderQuantity netRequirement $"ShortfallQty({ItemId.value item})"

                                                let shortfall: ShortfallRecord =
                                                    { Item = item
                                                      Location = loc
                                                      PeriodBucket = period
                                                      ShortfallQuantity = shortfallQty
                                                      UnitOfMeasure = input.DefaultUnitOfMeasure
                                                      Reason = "No qualified BOM, sourcing allocation, or inbound transfer lane available" }

                                                return
                                                    { curState with
                                                        Shortfalls = shortfall :: curState.Shortfalls
                                                        OnHandTracking =
                                                            Map.add
                                                                (item, loc)
                                                                (max 0m (currentOnHand - grossDemandQty))
                                                                curState.OnHandTracking }
                                    else
                                        return
                                            { curState with
                                                OnHandTracking =
                                                    Map.add (item, loc) (currentOnHand - grossDemandQty) curState.OnHandTracking }
                                })
                            (Ok state))
                (Ok initialSimState)

        let plannedOrders = List.rev finalSimState.PlannedOrders
        let shortfalls = List.rev finalSimState.Shortfalls

        // 3. Capacity verification
        let constraintViolations =
            input.ResourceCapacities
            |> Map.toList
            |> List.choose(fun ((res, bucket), maxCap) ->
                let totalPeriodProduction =
                    plannedOrders
                    |> List.filter(fun o -> o.SupplyType = PlannedSupplyType.Production)
                    |> List.sumBy(fun o -> Quantity.value o.Quantity)

                let requiredLoad = totalPeriodProduction * 0.5m

                if requiredLoad > maxCap then
                    Some
                        { Resource = res
                          PeriodBucket = bucket
                          RequiredLoad = requiredLoad
                          MaxPlannedCapacity = maxCap
                          OverloadQuantity = requiredLoad - maxCap
                          UnitOfMeasure = input.DefaultUnitOfMeasure
                          IsRelaxationApproved = false
                          RelaxationApprovalReference = None }
                else
                    None)

        // 4. Performance metrics
        let totalGrossVolume =
            finalSimState.AllGrossDemands |> List.sumBy(fun d -> Quantity.value d.Quantity)

        let totalShortfallVolume =
            shortfalls |> List.sumBy(fun s -> Quantity.value s.ShortfallQuantity)

        let serviceLevel =
            if totalGrossVolume = 0m then
                1.0m
            else
                max 0m (min 1.0m ((totalGrossVolume - totalShortfallVolume) / totalGrossVolume))

        let maxCapacityUtilization =
            if input.ResourceCapacities.IsEmpty then
                0.75m
            else
                input.ResourceCapacities
                |> Map.toList
                |> List.map(fun ((_, _), maxCap) ->
                    let totalProd =
                        plannedOrders
                        |> List.filter(fun o -> o.SupplyType = PlannedSupplyType.Production)
                        |> List.sumBy(fun o -> Quantity.value o.Quantity)

                    let req = totalProd * 0.5m
                    if maxCap > 0m then req / maxCap else 0m)
                |> List.max

        let planStabilityScore =
            match previousVersionOpt with
            | None -> 1.0m // First publication is 100% stable per BR-S-131
            | Some prev ->
                let prevCount = decimal prev.PlannedOrders.Length
                let curCount = decimal plannedOrders.Length

                if prevCount = 0m && curCount = 0m then
                    1.0m
                elif prevCount = 0m || curCount = 0m then
                    0.5m
                else
                    let ratio = min prevCount curCount / max prevCount curCount
                    max 0m (min 1.0m ratio)

        let hasViolations = not constraintViolations.IsEmpty || not shortfalls.IsEmpty

        let feasibilityStatus =
            if hasViolations then
                PlanFeasibilityStatus.ConstrainedInfeasible
            else
                PlanFeasibilityStatus.FullyFeasible

        let planConfidenceScore =
            let baseScore =
                serviceLevel * 0.6m
                + (min 1.0m (1.0m / (max 1.0m maxCapacityUtilization))) * 0.2m
                + planStabilityScore * 0.2m

            max 0.10m (min 1.0m baseScore)

        return
            { PlannedOrders = plannedOrders
              ProjectedShortfalls = shortfalls
              ConstraintViolations = constraintViolations
              FeasibilityStatus = feasibilityStatus
              ServiceLevelAchieved = serviceLevel
              MaxCapacityUtilization = maxCapacityUtilization
              PlanStabilityScore = planStabilityScore
              PlanConfidenceScore = planConfidenceScore }
    }
