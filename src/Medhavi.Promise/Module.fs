/// Opaque Bounded-Context Hosting Boundary for Medhavi.Promise and exposes flat Medhavi.Contracts.PromiseModuleApi via HostedModule.
module Medhavi.Promise.Module

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Promise
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Promise

type PromiseConfig =
    {
        OperationalParametersDocumentKey: string
        DefaultPlanningScopeId: string
    }

type private RawPromiseBomEdgeOpParams =
    {
        ParentItem: string
        ComponentItem: string
        ScrapFactor: decimal
        PromiseLeadTimeDays: int
    }

type private RawPromiseLaneOpParams =
    {
        LaneId: string
        FulfillmentMode: string
        TransitLeadTimeDays: int
        FreightCostPerUnit: decimal
        CarbonEmissionsKgPerUnit: decimal
    }

type private RawPromiseOperationalParameters =
    {
        BomEdges: RawPromiseBomEdgeOpParams list
        Lanes: RawPromiseLaneOpParams list
    }

type private ValidatedPromiseLaneOpParams =
    {
        LaneId: string
        FulfillmentMode: FulfillmentMode
        TransitLeadTimeDays: int
        FreightCostPerUnit: decimal
        CarbonEmissionsKgPerUnit: decimal
    }

type private ValidatedPromiseOperationalParameters =
    {
        BomEdges: Map<string * string, RawPromiseBomEdgeOpParams>
        Lanes: Map<string, ValidatedPromiseLaneOpParams>
    }

let private parseExactFulfillmentMode (laneId: string) (raw: string) : Result<FulfillmentMode, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "WarehouseGroundFreight" -> Ok FulfillmentMode.WarehouseGroundFreight
    | "WarehouseAirExpress" -> Ok FulfillmentMode.WarehouseAirExpress
    | "FactoryDirectDispatch" -> Ok FulfillmentMode.FactoryDirectDispatch
    | "SupplierDropShipment" -> Ok FulfillmentMode.SupplierDropShipment
    | other -> Error $"Lane '{laneId}': unrecognized FulfillmentMode '{other}'."

let private validatePromiseOperationalParameters
    (doc: RawPromiseOperationalParameters)
    : Result<ValidatedPromiseOperationalParameters, string list> =
    let checkListNonNull label (xs: 'a list) = if isNull(box xs) then [ $"{label} section is missing or null." ] else []

    let nullErrors = checkListNonNull "BomEdges" doc.BomEdges @ checkListNonNull "Lanes" doc.Lanes

    if not(List.isEmpty nullErrors) then
        Error nullErrors
    else
        let dupErrors label (keys: string list) =
            keys
            |> List.countBy id
            |> List.choose(fun (k, count) ->
                if count > 1 then
                    Some $"Duplicate {label} key '{k}' ({count} occurrences)."
                else
                    None)

        let nonBlank label value = if String.IsNullOrWhiteSpace value then [ $"{label} cannot be empty." ] else []

        let nonNegDec label value = if value < 0m then [ $"{label} must be >= 0, got {value}." ] else []

        let nonNegInt label value = if value < 0 then [ $"{label} must be >= 0, got {value}." ] else []

        let bomErrors =
            dupErrors "BomEdges" (doc.BomEdges |> List.map(fun b -> $"{b.ParentItem}->{b.ComponentItem}"))
            @ (doc.BomEdges
               |> List.collect(fun b ->
                   let p = $"BomEdge '{b.ParentItem}->{b.ComponentItem}'"

                   nonBlank "BomEdge.ParentItem" b.ParentItem
                   @ nonBlank "BomEdge.ComponentItem" b.ComponentItem
                   @ nonNegDec $"{p}.ScrapFactor" b.ScrapFactor
                   @ nonNegInt $"{p}.PromiseLeadTimeDays" b.PromiseLeadTimeDays))

        let lanePairResults =
            doc.Lanes
            |> List.map(fun ln ->
                let p = $"Lane '{ln.LaneId}'"

                let fieldErrs =
                    nonBlank "Lane.LaneId" ln.LaneId
                    @ nonNegInt $"{p}.TransitLeadTimeDays" ln.TransitLeadTimeDays
                    @ nonNegDec $"{p}.FreightCostPerUnit" ln.FreightCostPerUnit
                    @ nonNegDec $"{p}.CarbonEmissionsKgPerUnit" ln.CarbonEmissionsKgPerUnit

                match parseExactFulfillmentMode ln.LaneId ln.FulfillmentMode, fieldErrs with
                | Ok mode, [] ->
                    Ok(
                        ln.LaneId,
                        {
                            LaneId = ln.LaneId
                            FulfillmentMode = mode
                            TransitLeadTimeDays = ln.TransitLeadTimeDays
                            FreightCostPerUnit = ln.FreightCostPerUnit
                            CarbonEmissionsKgPerUnit = ln.CarbonEmissionsKgPerUnit
                        }
                    )
                | Ok _, errs -> Error errs
                | Error modeErr, errs -> Error(modeErr :: errs))

        let laneErrors =
            dupErrors "Lanes" (doc.Lanes |> List.map(fun l -> l.LaneId))
            @ (lanePairResults
               |> List.collect(function
                   | Error errs -> errs
                   | Ok _ -> []))

        let allErrors = bomErrors @ laneErrors

        if not(List.isEmpty allErrors) then
            Error allErrors
        else
            let validLanes =
                lanePairResults
                |> List.choose(function
                    | Ok pair -> Some pair
                    | Error _ -> None)
                |> Map.ofList

            Ok
                {
                    BomEdges = doc.BomEdges |> List.map(fun b -> ((b.ParentItem, b.ComponentItem), b)) |> Map.ofList
                    Lanes = validLanes
                }

type private PromiseMdMsg =
    | PrMdSet of MasterDataCatalogPublishedNotification
    | PrMdTryGet of AsyncReplyChannel<MasterDataCatalogPublishedNotification option>
    | PrMdStop of AsyncReplyChannel<unit>

type private NetworkCapacityState =
    {
        Positions: Map<string, CapacityPositionChangedNotification>
        SeenEventIds: Set<string>
        PoisonError: ApplicationError option
        Hydrated: bool
    }

type private NetworkCapacityMsg =
    | NetCapSet of string * CapacityPositionChangedNotification
    | NetCapPoison of ApplicationError
    | NetCapMarkHydrated
    | NetCapGetState of AsyncReplyChannel<NetworkCapacityState>
    | NetCapStop of AsyncReplyChannel<unit>

let private createLocalNetworkCapacityReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<CapacityPositionChangedNotification>
    let bnId = ArsIdentifiers.ExternalNotifications.capacityPositionAssessmentChanged.Id
    let streamName = $"category-{bnId}"

    let agent =
        MailboxProcessor<NetworkCapacityMsg>.Start(fun inbox ->
            let rec loop (state: NetworkCapacityState) =
                async {
                    match! inbox.Receive() with
                    | NetCapStop ch ->
                        ch.Reply()
                        return ()
                    | NetCapMarkHydrated -> return! loop { state with Hydrated = true }
                    | NetCapPoison err ->
                        let nextPoison =
                            match state.PoisonError with
                            | Some _ -> state.PoisonError
                            | None -> Some err

                        return! loop { state with PoisonError = nextPoison }
                    | NetCapGetState ch ->
                        ch.Reply state
                        return! loop state
                    | NetCapSet(eventId, notif) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let nextPositions =
                                match Map.tryFind notif.PhysicalResourceId state.Positions with
                                | Some prev when prev.Timestamp > notif.Timestamp -> state.Positions
                                | _ -> Map.add notif.PhysicalResourceId notif state.Positions

                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            return!
                                loop
                                    { state with
                                        Positions = nextPositions
                                        SeenEventIds = nextSeen
                                    }
                }

            loop
                {
                    Positions = Map.empty
                    SeenEventIds = Set.empty
                    PoisonError = None
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = bnId then
            match codec.Decode env.Envelope.DataJson with
            | Ok notif ->
                agent.Post(NetCapSet(EventId.toString env.Envelope.EventId, notif))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization $"BN-S-030 event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(NetCapPoison appErr)
                Error appErr
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Promise.NetworkCapacity"
            (SubscriptionMode.Stream streamName)
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply NetCapStop |> Async.StartAsTask)

    fun (resourceId: PhysicalResourceId) (startTs: Timestamp) (endTs: Timestamp) ->
        taskResult {
            let! (state: NetworkCapacityState) =
                agent.PostAndAsyncReply NetCapGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

            let! (effectiveState: NetworkCapacityState) =
                match state.PoisonError with
                | Some err -> TaskResult.fail err
                | None when state.Hydrated -> TaskResult.return' state
                | None ->
                    taskResult {
                        let! (events: EnvelopedEvent list) =
                            platform.EventTransport.ReadStream streamName None None CancellationToken.None
                            |> TaskResult.mapError ApplicationError.Infrastructure

                        do!
                            events
                            |> List.fold
                                (fun acc ev ->
                                    match acc with
                                    | Error e -> Error e
                                    | Ok() -> applyEnv ev)
                                (Ok())
                            |> TaskResult.ofResult

                        agent.Post NetCapMarkHydrated

                        let! refreshed =
                            agent.PostAndAsyncReply NetCapGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

                        match refreshed.PoisonError with
                        | Some err -> return! TaskResult.fail err
                        | None -> return refreshed
                    }

            let resKey = PhysicalResourceId.value resourceId
            let winStart = Timestamp.value startTs
            let winEnd = Timestamp.value endTs

            match Map.tryFind resKey effectiveState.Positions with
            | Some pos when pos.IsActive ->
                let! (slots: CapacitySlotFact list) =
                    pos.Buckets
                    |> List.filter(fun b -> b.EndTime > winStart && b.StartTime <= winEnd)
                    |> List.fold
                        (fun accRes b ->
                            match accRes with
                            | Error e -> Error e
                            | Ok acc ->
                                match Timestamp.create b.StartTime, Timestamp.create b.EndTime with
                                | Ok shiftTs, Ok shiftEndTs ->
                                    Ok(
                                        {
                                            Resource = resourceId
                                            ShiftDate = shiftTs
                                            ShiftEndDate = shiftEndTs
                                            TotalPlannedCapacityHours = b.TotalPlannedCapacityHours
                                            AlreadyReservedHours = b.AlreadyReservedHours
                                            AvailableCapacityHours = b.AvailableCapacityHours
                                        }
                                        :: acc
                                    )
                                | Error e, _
                                | _, Error e ->
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.Serialization
                                                $"BN-S-030 invalid bucket timestamp for '{resKey}': {e}"
                                        )
                                    ))
                        (Ok [])
                    |> Result.map List.rev
                    |> TaskResult.ofResult

                return slots
            | _ -> return []
        }

type private DisruptionSignalState =
    {
        Signals: Map<string, SupplyChangeAssessmentUpdatedNotification>
        SeenEventIds: Set<string>
        PoisonError: ApplicationError option
        Hydrated: bool
    }

type private DisruptionSignalMsg =
    | DisSigSet of string * string * SupplyChangeAssessmentUpdatedNotification
    | DisSigPoison of ApplicationError
    | DisSigMarkHydrated
    | DisSigGetState of AsyncReplyChannel<DisruptionSignalState>
    | DisSigStop of AsyncReplyChannel<unit>

let private tryMapDisruptionType (entityType: string) (changeType: string) : PromiseDisruptionType option =
    match changeType with
    | "QuantityIncrease"
    | "DeliveryExpedite"
    | "CapacityIncrease"
    | "PriceChange"
    | "RegulatoryChange" -> None
    | "CapacityReduction" -> Some PromiseDisruptionType.WorkCenterCapacityBreakdown
    | "QuantityReduction"
    | "DeliveryDelay"
    | "Disruption"
    | "QualityIssue" ->
        match entityType with
        | "PhysicalResource" -> Some PromiseDisruptionType.WorkCenterCapacityBreakdown
        | "TransportationLane" -> Some PromiseDisruptionType.LogisticsTransitBottleneck
        | _ -> Some PromiseDisruptionType.InboundSupplyShortfall
    | _ -> None

let private mapDisruptionSeverity (changeState: string) (materiality: string) : PromiseRiskTier =
    match changeState, materiality with
    | "Confirmed", "MaterialToPlanning" -> PromiseRiskTier.Critical
    | "Corroborated", "MaterialToPlanning" -> PromiseRiskTier.High
    | "Observed", "MaterialToPlanning" -> PromiseRiskTier.Medium
    | _ -> PromiseRiskTier.Low

let private createLocalDisruptionSignalReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<SupplyChangeAssessmentUpdatedNotification>
    let bnId = ArsIdentifiers.ExternalNotifications.supplyChangeAssessmentUpdated.Id
    let streamName = $"category-{bnId}"

    let agent =
        MailboxProcessor<DisruptionSignalMsg>.Start(fun inbox ->
            let rec loop (state: DisruptionSignalState) =
                async {
                    match! inbox.Receive() with
                    | DisSigStop ch ->
                        ch.Reply()
                        return ()
                    | DisSigMarkHydrated -> return! loop { state with Hydrated = true }
                    | DisSigPoison err ->
                        let nextPoison =
                            match state.PoisonError with
                            | Some _ -> state.PoisonError
                            | None -> Some err

                        return! loop { state with PoisonError = nextPoison }
                    | DisSigGetState ch ->
                        ch.Reply state
                        return! loop state
                    | DisSigSet(eventId, aggId, notif) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let nextSignals =
                                match Map.tryFind aggId state.Signals with
                                | Some prev when prev.Timestamp > notif.Timestamp -> state.Signals
                                | _ -> Map.add aggId notif state.Signals

                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            return!
                                loop
                                    { state with
                                        Signals = nextSignals
                                        SeenEventIds = nextSeen
                                    }
                }

            loop
                {
                    Signals = Map.empty
                    SeenEventIds = Set.empty
                    PoisonError = None
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = bnId then
            match codec.Decode env.Envelope.DataJson with
            | Ok notif ->
                agent.Post(DisSigSet(EventId.toString env.Envelope.EventId, env.Envelope.AggregateId, notif))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization $"BN-S-080 event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(DisSigPoison appErr)
                Error appErr
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Promise.DisruptionSignals"
            (SubscriptionMode.Stream streamName)
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply DisSigStop |> Async.StartAsTask)

    fun (scopeId: PlanningScopeId) ->
        taskResult {
            let! (state: DisruptionSignalState) =
                agent.PostAndAsyncReply DisSigGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

            let! (effectiveState: DisruptionSignalState) =
                match state.PoisonError with
                | Some err -> TaskResult.fail err
                | None when state.Hydrated -> TaskResult.return' state
                | None ->
                    taskResult {
                        let! (events: EnvelopedEvent list) =
                            platform.EventTransport.ReadStream streamName None None CancellationToken.None
                            |> TaskResult.mapError ApplicationError.Infrastructure

                        do!
                            events
                            |> List.fold
                                (fun acc ev ->
                                    match acc with
                                    | Error e -> Error e
                                    | Ok() -> applyEnv ev)
                                (Ok())
                            |> TaskResult.ofResult

                        agent.Post DisSigMarkHydrated

                        let! refreshed =
                            agent.PostAndAsyncReply DisSigGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

                        match refreshed.PoisonError with
                        | Some err -> return! TaskResult.fail err
                        | None -> return refreshed
                    }

            let! (signals: SupplyDisruptionSignalFact list) =
                effectiveState.Signals
                |> Map.toList
                |> List.choose(fun (aggId, n) ->
                    if n.PlanningScopeId = scopeId && n.IsActive && n.ChangeState <> "Resolved" then
                        tryMapDisruptionType n.SupplyEntityType n.ChangeType
                        |> Option.map(fun disType -> (aggId, n, disType))
                    else
                        None)
                |> List.fold
                    (fun accRes (aggId, n, disType) ->
                        match accRes with
                        | Error e -> Error e
                        | Ok acc ->
                            let affectedItemRes =
                                if n.SupplyEntityType = "Item" then
                                    ItemId.create n.SupplyEntityIdentifier |> Result.map Some |> Result.mapError string
                                else
                                    Ok None

                            let affectedLocRes =
                                if n.SupplyEntityType = "Location" then
                                    LocationId.create n.SupplyEntityIdentifier
                                    |> Result.map Some
                                    |> Result.mapError string
                                else
                                    Ok None

                            match affectedItemRes, affectedLocRes, Timestamp.create n.DetectionTime with
                            | Ok itemOpt, Ok locOpt, Ok detTs ->
                                Ok(
                                    {
                                        SignalId = aggId
                                        DisruptionType = disType
                                        AffectedItem = itemOpt
                                        AffectedLocation = locOpt
                                        EstimatedDelayDays = n.DaysVariance
                                        Severity = mapDisruptionSeverity n.ChangeState n.Materiality
                                        DetectedAt = detTs
                                    }
                                    :: acc
                                )
                            | Error e, _, _
                            | _, Error e, _ ->
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization $"BN-S-080 invalid entity ID for '{aggId}': {e}"
                                    )
                                )
                            | _, _, Error e ->
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization $"BN-S-080 invalid DetectionTime for '{aggId}': {e}"
                                    )
                                ))
                    (Ok [])
                |> Result.map List.rev
                |> TaskResult.ofResult

            return signals
        }

type private NetworkInventoryState =
    {
        Positions: Map<string * string, InventoryPositionAssessmentChangedNotification>
        SeenEventIds: Set<string>
        PoisonError: ApplicationError option
        Hydrated: bool
    }

type private NetworkInventoryMsg =
    | NetInvSet of string * InventoryPositionAssessmentChangedNotification
    | NetInvPoison of ApplicationError
    | NetInvMarkHydrated
    | NetInvGetState of AsyncReplyChannel<NetworkInventoryState>
    | NetInvStop of AsyncReplyChannel<unit>

let private createLocalNetworkInventoryReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<InventoryPositionAssessmentChangedNotification>
    let bnId = ArsIdentifiers.ExternalNotifications.inventoryPositionAssessmentChanged.Id
    let streamName = $"category-{bnId}"

    let agent =
        MailboxProcessor<NetworkInventoryMsg>.Start(fun inbox ->
            let rec loop (state: NetworkInventoryState) =
                async {
                    match! inbox.Receive() with
                    | NetInvStop ch ->
                        ch.Reply()
                        return ()
                    | NetInvMarkHydrated -> return! loop { state with Hydrated = true }
                    | NetInvPoison err ->
                        let nextPoison =
                            match state.PoisonError with
                            | Some _ -> state.PoisonError
                            | None -> Some err

                        return! loop { state with PoisonError = nextPoison }
                    | NetInvGetState ch ->
                        ch.Reply state
                        return! loop state
                    | NetInvSet(eventId, notif) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let key = (notif.ItemId, notif.LocationId)

                            let nextPositions =
                                match Map.tryFind key state.Positions with
                                | Some prev when prev.ChangeTimestamp > notif.ChangeTimestamp -> state.Positions
                                | _ -> Map.add key notif state.Positions

                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            return!
                                loop
                                    { state with
                                        Positions = nextPositions
                                        SeenEventIds = nextSeen
                                    }
                }

            loop
                {
                    Positions = Map.empty
                    SeenEventIds = Set.empty
                    PoisonError = None
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = bnId then
            match codec.Decode env.Envelope.DataJson with
            | Ok notif ->
                agent.Post(NetInvSet(EventId.toString env.Envelope.EventId, notif))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization $"BN-S-020 event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(NetInvPoison appErr)
                Error appErr
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Promise.NetworkInventory"
            (SubscriptionMode.Stream streamName)
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply NetInvStop |> Async.StartAsTask)

    fun (itemId: ItemId) ->
        taskResult {
            let! (state: NetworkInventoryState) =
                agent.PostAndAsyncReply NetInvGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

            let! (effectiveState: NetworkInventoryState) =
                match state.PoisonError with
                | Some err -> TaskResult.fail err
                | None when state.Hydrated -> TaskResult.return' state
                | None ->
                    taskResult {
                        let! (events: EnvelopedEvent list) =
                            platform.EventTransport.ReadStream streamName None None CancellationToken.None
                            |> TaskResult.mapError ApplicationError.Infrastructure

                        do!
                            events
                            |> List.fold
                                (fun acc ev ->
                                    match acc with
                                    | Error e -> Error e
                                    | Ok() -> applyEnv ev)
                                (Ok())
                            |> TaskResult.ofResult

                        agent.Post NetInvMarkHydrated

                        let! refreshed =
                            agent.PostAndAsyncReply NetInvGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

                        match refreshed.PoisonError with
                        | Some err -> return! TaskResult.fail err
                        | None -> return refreshed
                    }

            let itemKey = ItemId.value itemId

            let! (facts: NetworkInventoryFact list) =
                effectiveState.Positions
                |> Map.toList
                |> List.choose(fun (_, p) -> if p.ItemId = itemKey && p.IsActive then Some p else None)
                |> List.fold
                    (fun accRes p ->
                        match accRes with
                        | Error e -> Error e
                        | Ok acc ->
                            match LocationId.create p.LocationId, Quantity.create p.AvailableQuantity with
                            | Ok locId, Ok availQty ->
                                Ok(
                                    {
                                        Location = locId
                                        Item = itemId
                                        AvailableQuantity = availQty
                                        // SE-S-030 aggregates per (Item, Location); batch/lot breakdown is unavailable here.
                                        BatchOrLotNumber = None
                                    }
                                    :: acc
                                )
                            | Error e, _
                            | _, Error e ->
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"BN-S-020 invalid position for '{p.ItemId}@{p.LocationId}': {e}"
                                    )
                                ))
                    (Ok [])
                |> Result.map List.rev
                |> TaskResult.ofResult

            return facts
        }

type private ItemPriorityState =
    {
        Priorities: Map<string, PlanningPriorityChangedNotification>
        AbcSegments: Map<string, PlanningClassificationChangedNotification>
        XyzSegments: Map<string, PlanningClassificationChangedNotification>
        SeenEventIds: Set<string>
        PoisonError: ApplicationError option
        Hydrated: bool
    }

type private ItemPriorityMsg =
    | IpSetPriority of string * PlanningPriorityChangedNotification
    | IpSetClassification of string * PlanningClassificationChangedNotification
    | IpPoison of ApplicationError
    | IpMarkHydrated
    | IpGetState of AsyncReplyChannel<ItemPriorityState>
    | IpStop of AsyncReplyChannel<unit>

let private createLocalItemPriorityReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let priorityCodec = Medhavi.Foundation.Codec.json<PlanningPriorityChangedNotification>
    let classCodec = Medhavi.Foundation.Codec.json<PlanningClassificationChangedNotification>

    let initialState =
        {
            Priorities = Map.empty
            AbcSegments = Map.empty
            XyzSegments = Map.empty
            SeenEventIds = Set.empty
            PoisonError = None
            Hydrated = false
        }

    let agent =
        MailboxProcessor<ItemPriorityMsg>.Start(fun inbox ->
            let rec loop (state: ItemPriorityState) =
                async {
                    match! inbox.Receive() with
                    | IpStop ch ->
                        ch.Reply()
                        return ()
                    | IpMarkHydrated -> return! loop { state with Hydrated = true }
                    | IpPoison err ->
                        let nextPoison =
                            match state.PoisonError with
                            | Some _ -> state.PoisonError
                            | None -> Some err

                        return! loop { state with PoisonError = nextPoison }
                    | IpGetState ch ->
                        ch.Reply state
                        return! loop state
                    | IpSetPriority(eventId, notif) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            if notif.EntityType <> "Item" then
                                return! loop { state with SeenEventIds = nextSeen }
                            else
                                let nextPriorities =
                                    match Map.tryFind notif.EntityId state.Priorities with
                                    | Some prev when prev.Timestamp > notif.Timestamp -> state.Priorities
                                    | _ -> Map.add notif.EntityId notif state.Priorities

                                return!
                                    loop
                                        { state with
                                            Priorities = nextPriorities
                                            SeenEventIds = nextSeen
                                        }
                    | IpSetClassification(eventId, notif) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            if notif.EntityType <> "Item" then
                                return! loop { state with SeenEventIds = nextSeen }
                            elif notif.ClassificationType = "ABC" then
                                let nextAbc =
                                    match Map.tryFind notif.EntityId state.AbcSegments with
                                    | Some prev when prev.Timestamp > notif.Timestamp -> state.AbcSegments
                                    | _ -> Map.add notif.EntityId notif state.AbcSegments

                                return!
                                    loop
                                        { state with
                                            AbcSegments = nextAbc
                                            SeenEventIds = nextSeen
                                        }
                            elif notif.ClassificationType = "XYZ" then
                                let nextXyz =
                                    match Map.tryFind notif.EntityId state.XyzSegments with
                                    | Some prev when prev.Timestamp > notif.Timestamp -> state.XyzSegments
                                    | _ -> Map.add notif.EntityId notif state.XyzSegments

                                return!
                                    loop
                                        { state with
                                            XyzSegments = nextXyz
                                            SeenEventIds = nextSeen
                                        }
                            else
                                return! loop { state with SeenEventIds = nextSeen }
                }

            loop initialState)

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = ArsIdentifiers.ExternalNotifications.planningPriorityChanged.Id then
            match priorityCodec.Decode env.Envelope.DataJson with
            | Ok notif ->
                agent.Post(IpSetPriority(EventId.toString env.Envelope.EventId, notif))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization $"BN-D-020 event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(IpPoison appErr)
                Error appErr
        elif env.Envelope.EventType = ArsIdentifiers.ExternalNotifications.planningClassificationChanged.Id then
            match classCodec.Decode env.Envelope.DataJson with
            | Ok notif ->
                agent.Post(IpSetClassification(EventId.toString env.Envelope.EventId, notif))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization $"BN-D-017 event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(IpPoison appErr)
                Error appErr
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription "Promise.ItemPlanningPriority" SubscriptionMode.All (fun env ->
            Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply IpStop |> Async.StartAsTask)

    fun (itemId: ItemId) ->
        taskResult {
            let! (state: ItemPriorityState) =
                agent.PostAndAsyncReply IpGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

            let! (effectiveState: ItemPriorityState) =
                match state.PoisonError with
                | Some err -> TaskResult.fail err
                | None when state.Hydrated -> TaskResult.return' state
                | None ->
                    taskResult {
                        let! (events: EnvelopedEvent list) =
                            platform.EventTransport.ReadAll None None CancellationToken.None
                            |> TaskResult.mapError ApplicationError.Infrastructure

                        do!
                            events
                            |> List.fold
                                (fun acc ev ->
                                    match acc with
                                    | Error e -> Error e
                                    | Ok() -> applyEnv ev)
                                (Ok())
                            |> TaskResult.ofResult

                        agent.Post IpMarkHydrated

                        let! refreshed =
                            agent.PostAndAsyncReply IpGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

                        match refreshed.PoisonError with
                        | Some err -> return! TaskResult.fail err
                        | None -> return refreshed
                    }

            let key = ItemId.value itemId

            return
                Map.tryFind key effectiveState.Priorities
                |> Option.map(fun p ->
                    {
                        Item = itemId
                        PriorityTier = p.NewPriority
                        PriorityScore = p.PriorityScore
                        AbcSegment =
                            Map.tryFind key effectiveState.AbcSegments |> Option.map(fun c -> c.NewClassification)
                        XyzSegment =
                            Map.tryFind key effectiveState.XyzSegments |> Option.map(fun c -> c.NewClassification)
                    })
        }

let private createLocalMasterDataReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>

    let agent =
        MailboxProcessor<PromiseMdMsg>.Start(fun inbox ->
            let rec loop (current: MasterDataCatalogPublishedNotification option) =
                async {
                    match! inbox.Receive() with
                    | PrMdStop ch ->
                        ch.Reply()
                        return ()
                    | PrMdSet snap ->
                        let next =
                            match current with
                            | Some prev when prev.CatalogVersion > snap.CatalogVersion -> current
                            | _ -> Some snap

                        return! loop next
                    | PrMdTryGet ch ->
                        ch.Reply current
                        return! loop current
                }

            loop None)

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = MasterDataNotificationContracts.catalogPublished.NotificationId then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(PrMdSet snap)
                Ok()
            | Error err -> Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BN-M-001: {err}"))
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Promise.MasterDataSnapshot"
            (SubscriptionMode.Stream "category-MasterDataCatalogSnapshot")
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply PrMdStop |> Async.StartAsTask)

    fun () ->
        task {
            match! agent.PostAndAsyncReply PrMdTryGet |> Async.StartAsTask with
            | Some snap -> return Ok(Some snap)
            | None ->
                match!
                    platform.EventTransport.ReadStream
                        "category-MasterDataCatalogSnapshot"
                        None
                        None
                        CancellationToken.None
                    |> TaskResult.mapError ApplicationError.Infrastructure
                with
                | Error err -> return Error err
                | Ok events ->
                    let applyRes =
                        events
                        |> List.fold
                            (fun acc ev ->
                                match acc with
                                | Error e -> Error e
                                | Ok() -> applyEnv ev)
                            (Ok())

                    match applyRes with
                    | Error err -> return Error err
                    | Ok() ->
                        let! snapOpt = agent.PostAndAsyncReply PrMdTryGet |> Async.StartAsTask
                        return Ok snapOpt
        }

let private adaptQuery<'Entity, 'DomainId, 'Err>
    (parseId: string -> Result<'DomainId, 'Err>)
    (q: QueryService<'Entity, 'DomainId>)
    : Medhavi.Contracts.QueryService<'Entity, string> =
    {
        GetAll = q.GetAll
        GetById =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.GetById id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(ApiError.validation $"Invalid identifier '{rawId}': {err}")
        Exists =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.Exists id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(ApiError.validation $"Invalid identifier '{rawId}': {err}")
        Filter = q.Filter
        SubscribeApiEvents = q.SubscribeApiEvents
    }

let bootstrap
    (config: PromiseConfig)
    (platform: PlatformEnvironment)
    : TaskResult<HostedModule<PromiseModuleApi>, StartupError> =
    taskResult {
        if String.IsNullOrWhiteSpace config.OperationalParametersDocumentKey then
            return!
                TaskResult.fail(
                    StartupError.InvalidConfiguration("Promise", "OperationalParametersDocumentKey cannot be empty.")
                )

        let opDocKey = config.OperationalParametersDocumentKey.Trim()

        let! (opRawOpt: string option) =
            platform.ReadOnlyDocs.ReadDocument opDocKey CancellationToken.None
            |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure("Promise", pf))

        let! (opRawJson: string) =
            match opRawOpt with
            | Some json -> TaskResult.return' json
            | None ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(
                        "Promise",
                        [ $"Required operational parameters document '{opDocKey}' was not found." ]
                    )
                )

        let! (opParams: ValidatedPromiseOperationalParameters) =
            match Medhavi.Foundation.Codec.json<RawPromiseOperationalParameters>.Decode opRawJson with
            | Error decErr ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData("Promise", [ $"Invalid JSON in '{opDocKey}': {decErr}" ])
                )
            | Ok parsed when isNull(box parsed) ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData("Promise", [ $"Document '{opDocKey}' deserialized to null." ])
                )
            | Ok parsed ->
                match validatePromiseOperationalParameters parsed with
                | Ok validated -> TaskResult.return' validated
                | Error errs -> TaskResult.fail(StartupError.InvalidReferenceData("Promise", errs))

        let! (scopeId: PlanningScopeId) =
            PlanningScopeId.create config.DefaultPlanningScopeId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Promise", $"Invalid DefaultPlanningScopeId: {e}"))
            |> TaskResult.ofResult

        let runtime = ModuleRuntime.createModuleRuntime "Promise" platform
        let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext "Promise"
        let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>
        let getMasterData = createLocalMasterDataReader runtime platform
        let getItemPlanningPriority = createLocalItemPriorityReader runtime platform
        let getNetworkInventoryFacts = createLocalNetworkInventoryReader runtime platform
        let getCapacitySlotFacts = createLocalNetworkCapacityReader runtime platform
        let getActiveDisruptionSignals = createLocalDisruptionSignalReader runtime platform

        let mapAppStartup (_cap: string) (err: ApplicationError) = StartupError.InfrastructureFailure("Promise", err)

        let requireMd () =
            task {
                match! getMasterData() with
                | Error err -> return Error err
                | Ok(Some snap) -> return Ok snap
                | Ok None ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.ExternalService(
                                    "MasterData",
                                    "BN-M-001 catalog snapshot not yet available."
                                )
                            )
                        )
            }

        // Hoist Promise's own CustomerPromiseProfile & OrderCommitment repos above ports so local read ports resolve directly (Q3 Option A).
        let cpRepo =
            ModuleRuntime.createRepo<
                UnderstandOrders.CustomerPromiseProfile.Model.CustomerPromiseProfile,
                CustomerId,
                UnderstandOrders.CustomerPromiseProfile.Model.CustomerProfileEvent
             >
                runtime

        let cpCodec = Medhavi.Foundation.Codec.json<UnderstandOrders.CustomerPromiseProfile.Model.CustomerProfileEvent>

        let cpDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "CustomerPromiseProfile"
                UnderstandOrders.CustomerPromiseProfile.ACL.toArsEventId
                (cpCodec.Encode >> Result.mapError string)
                traceCodec

        let cpProj = ModuleRuntime.createProjectionFactory runtime cpCodec

        let commRepo =
            ModuleRuntime.createRepo<
                EstablishCommitments.OrderCommitment.Model.OrderCommitment,
                OrderCommitmentId,
                EstablishCommitments.OrderCommitment.Model.OrderCommitmentEvent
             >
                runtime

        let commCodec = Medhavi.Foundation.Codec.json<EstablishCommitments.OrderCommitment.Model.OrderCommitmentEvent>

        let commDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "OrderCommitment"
                EstablishCommitments.OrderCommitment.ACL.toArsEventId
                (commCodec.Encode >> Result.mapError string)
                traceCodec

        let commProj = ModuleRuntime.createProjectionFactory runtime commCodec

        let ensureItemInMd (snap: MasterDataCatalogPublishedNotification) (itemKey: string) =
            if snap.Catalog.Items |> List.exists(fun i -> i.Id = itemKey) then
                Ok()
            else
                Error(ApplicationError.Domain(DomainError.notFound("Item", itemKey)))

        let ensureLocationInMd (snap: MasterDataCatalogPublishedNotification) (locKey: string) =
            if snap.Catalog.Locations |> List.exists(fun l -> l.Id = locKey) then
                Ok()
            else
                Error(ApplicationError.Domain(DomainError.notFound("Location", locKey)))

        // Cross-BC ports backed by autonomous local BN-M-001 replicated read model + Promise Tier 3 operational parameters + Promise's own repos.
        let ports: PromisePorts =
            {
                ItemExists =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            return snap.Catalog.Items |> List.exists(fun i -> i.Id = ItemId.value id)
                        }
                LocationExists =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            return snap.Catalog.Locations |> List.exists(fun l -> l.Id = LocationId.value id)
                        }
                CustomerExists =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            return snap.Catalog.Customers |> List.exists(fun c -> c.Id = CustomerId.value id)
                        }
                PlanningScopeExists =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                            return
                                snap.Catalog.PlanningScopes
                                |> List.exists(fun s -> s.Id = PlanningScopeId.value id)
                        }
                PhysicalResourceExists =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            return snap.Catalog.Resources |> List.exists(fun r -> r.Id = PhysicalResourceId.value id)
                        }
                SourceReliability =
                    fun src ->
                        task {
                            match! getMasterData() with
                            | Error err -> return Error err
                            | Ok(Some snap) ->
                                match Map.tryFind src snap.Catalog.SourceReliabilities with
                                | Some score -> return Ok score
                                | None ->
                                    return
                                        Error(ApplicationError.Domain(DomainError.notFound("SourceReliability", src)))
                            | Ok None ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.ExternalService(
                                                "MasterData.BN-M-001",
                                                $"Snapshot unavailable while resolving SourceReliability('{src}')."
                                            )
                                        )
                                    )
                        }
                GetCustomerProfileFact =
                    fun customerId ->
                        cpRepo.Get customerId
                        |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError
                        |> TaskResult.map(
                            Option.map(fun (p: UnderstandOrders.CustomerPromiseProfile.Model.CustomerPromiseProfile) ->
                                {
                                    CustomerId = p.CustomerId
                                    CustomerTier = p.CustomerTier
                                    CreditLimit = p.CreditLimit
                                    CreditHoldActive = p.CreditHoldActive
                                    DefaultSlaDays = p.DefaultSlaDays
                                    AllowSplitShipments = p.AllowSplitShipments
                                    MaxSplitShipmentPackages = p.MaxSplitShipmentPackages
                                    AllowProductSubstitution = p.AllowProductSubstitution
                                    SubstitutionMarginFloorPct = p.SubstitutionMarginFloorPct
                                    DailyPenaltyRatePct = p.DailyPenaltyRatePct
                                    MaxPenaltyCapPct = p.MaxPenaltyCapPct
                                })
                        )
                GetNetworkInventoryFacts = getNetworkInventoryFacts
                GetCapacitySlotFacts = getCapacitySlotFacts
                GetBomComponentFacts =
                    fun itemId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let parentKey = ItemId.value itemId
                            do! ensureItemInMd snap parentKey |> TaskResult.ofResult

                            let activeBoms =
                                snap.Catalog.Boms
                                |> List.filter(fun b -> b.ParentItemId = parentKey && b.State = "Active")

                            match activeBoms with
                            | [] -> return []
                            | _ :: _ :: _ ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.conflict
                                                $"Multiple Active BOM versions found for parent item '{parentKey}'."
                                        )
                                    )
                            | [ bom ] ->
                                let! (facts: BomComponentFact list) =
                                    bom.Lines
                                    |> List.fold
                                        (fun accRes line ->
                                            match accRes with
                                            | Error e -> Error e
                                            | Ok acc ->
                                                match ensureItemInMd snap line.ComponentItemId with
                                                | Error e -> Error e
                                                | Ok() ->
                                                    match ItemId.create line.ComponentItemId with
                                                    | Error e ->
                                                        Error(
                                                            ApplicationError.Infrastructure(
                                                                InfrastructureError.Serialization
                                                                    $"BN-M-001 BOM '{bom.Id}' invalid ComponentItemId '{line.ComponentItemId}': {e}"
                                                            )
                                                        )
                                                    | Ok compId ->
                                                        match
                                                            Map.tryFind
                                                                (parentKey, line.ComponentItemId)
                                                                opParams.BomEdges
                                                        with
                                                        | None ->
                                                            Error(
                                                                ApplicationError.Domain(
                                                                    DomainError.notFound(
                                                                        "PromiseOperationalParameters.BomEdge",
                                                                        $"{parentKey}->{line.ComponentItemId}"
                                                                    )
                                                                )
                                                            )
                                                        | Some edge ->
                                                            Ok(
                                                                {
                                                                    ParentItem = itemId
                                                                    ComponentItem = compId
                                                                    UsageQuantity = line.QuantityPerParent
                                                                    ScrapFactor = edge.ScrapFactor
                                                                    LeadTimeDays = edge.PromiseLeadTimeDays
                                                                }
                                                                :: acc
                                                            ))
                                        (Ok [])
                                    |> Result.map List.rev
                                    |> TaskResult.ofResult

                                return facts
                        }
                GetTransportationLaneFact =
                    fun origin destination ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let originKey = LocationId.value origin
                            let destKey = LocationId.value destination
                            do! ensureLocationInMd snap originKey |> TaskResult.ofResult
                            do! ensureLocationInMd snap destKey |> TaskResult.ofResult

                            let matching =
                                snap.Catalog.TransportationLanes
                                |> List.filter(fun l ->
                                    l.State = "Active" && l.OriginLocationId = originKey && l.DestinationLocationId = destKey)

                            match matching with
                            | [] -> return None
                            | _ :: _ :: _ ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.conflict
                                                $"Multiple Active transportation lanes found from '{originKey}' to '{destKey}'."
                                        )
                                    )
                            | [ lane ] ->
                                match Map.tryFind lane.Id opParams.Lanes with
                                | None ->
                                    return!
                                        TaskResult.fail(
                                            ApplicationError.Domain(
                                                DomainError.notFound("PromiseOperationalParameters.Lane", lane.Id)
                                            )
                                        )
                                | Some opLane ->
                                    return
                                        Some
                                            {
                                                Origin = origin
                                                Destination = destination
                                                FulfillmentMode = opLane.FulfillmentMode
                                                TransitLeadTimeDays = opLane.TransitLeadTimeDays
                                                FreightCostPerUnit = opLane.FreightCostPerUnit
                                                CarbonEmissionsKgPerUnit = opLane.CarbonEmissionsKgPerUnit
                                            }
                        }
                GetItemCostFact =
                    fun itemId ->
                        taskResult {
                            let! snap = requireMd()

                            return
                                snap.Catalog.Items
                                |> List.tryFind(fun i -> i.Id = ItemId.value itemId)
                                |> Option.map(fun i ->
                                    {
                                        Item = itemId
                                        StandardCogs = i.StandardCogs
                                        ListPrice = i.ListPrice
                                    })
                        }
                GetActiveDisruptionSignals = getActiveDisruptionSignals
                GetItemPlanningPriority = getItemPlanningPriority
                GetCommitmentSummary =
                    fun commitmentId ->
                        commRepo.Get commitmentId
                        |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError
                        |> TaskResult.bind(function
                            | None -> TaskResult.return' None
                            | Some(c: EstablishCommitments.OrderCommitment.Model.OrderCommitment) ->
                                match
                                    c.Revisions |> List.tryFind(fun r -> r.RevisionIndex = c.CurrentRevisionIndex)
                                with
                                | Some rev ->
                                    TaskResult.return'(
                                        Some
                                            {
                                                CommitmentId = c.CommitmentId
                                                CommittedDeliveryDate = rev.CommittedDeliveryDate
                                                DestinationLocation = c.DestinationLocation
                                                OriginLocations =
                                                    rev.SourcingLegs
                                                    |> List.map(fun l -> l.OriginLocation)
                                                    |> List.distinct
                                            }
                                    )
                                | None ->
                                    TaskResult.fail(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.Serialization
                                                $"OrderCommitment '{OrderCommitmentId.value c.CommitmentId}' missing revision index {c.CurrentRevisionIndex}."
                                        )
                                    ))
            }

        // 1. Understand Orders (CA-P-001)
        let obRepo =
            ModuleRuntime.createRepo<
                UnderstandOrders.OrderBookSnapshot.Model.OrderBookSnapshot,
                OrderBookSnapshotId,
                UnderstandOrders.OrderBookSnapshot.Model.OrderBookEvent
             >
                runtime

        let obCodec = Medhavi.Foundation.Codec.json<UnderstandOrders.OrderBookSnapshot.Model.OrderBookEvent>

        let obDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "OrderBookSnapshot"
                UnderstandOrders.OrderBookSnapshot.ACL.toArsEventId
                (obCodec.Encode >> Result.mapError string)
                traceCodec

        let obProj = ModuleRuntime.createProjectionFactory runtime obCodec

        let! (understandCtx: UnderstandOrders.Context) =
            UnderstandOrders.Context.create
                obRepo
                obDeps
                obProj
                UnderstandOrders.OrderBookSnapshot.Policies.OrderValidationPolicy.defaultPolicy
                UnderstandOrders.OrderBookSnapshot.Policies.OrderLifecyclePolicy.defaultPolicy
                cpRepo
                cpDeps
                cpProj
                UnderstandOrders.CustomerPromiseProfile.Policies.CustomerProfilePolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "UnderstandOrders")

        runtime.RegisterStop(fun _ -> task { understandCtx.Dispose() })

        // 2. Allocate Supply (CA-P-002)
        let alRepo =
            ModuleRuntime.createRepo<
                AllocateSupply.AllocationPool.Model.AllocationPool,
                AllocationPoolId,
                AllocateSupply.AllocationPool.Model.AllocationPoolEvent
             >
                runtime

        let alCodec = Medhavi.Foundation.Codec.json<AllocateSupply.AllocationPool.Model.AllocationPoolEvent>

        let alDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "AllocationPool"
                AllocateSupply.AllocationPool.ACL.toArsEventId
                (alCodec.Encode >> Result.mapError string)
                traceCodec

        let alProj = ModuleRuntime.createProjectionFactory runtime alCodec

        let! (allocCtx: AllocateSupply.Context) =
            AllocateSupply.Context.create
                alRepo
                alDeps
                alProj
                AllocateSupply.AllocationPool.Policies.defaultAllocationGovernancePolicy
                AllocateSupply.AllocationPool.Policies.defaultChannelOverdrawPolicy
                AllocateSupply.AllocationPool.Policies.defaultDynamicPriorityPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "AllocateSupply")

        runtime.RegisterStop(fun _ -> task { allocCtx.Dispose() })

        // 3. Reserve Inventory (CA-P-003)
        let resRepo =
            ModuleRuntime.createRepo<
                ReserveInventory.TemporaryReservation.Model.TemporaryReservation,
                TemporaryReservationId,
                ReserveInventory.TemporaryReservation.Model.TemporaryReservationEvent
             >
                runtime

        let resCodec =
            Medhavi.Foundation.Codec.json<ReserveInventory.TemporaryReservation.Model.TemporaryReservationEvent>

        let resDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "TemporaryReservation"
                ReserveInventory.TemporaryReservation.ACL.toArsEventId
                (resCodec.Encode >> Result.mapError string)
                traceCodec

        let resProj = ModuleRuntime.createProjectionFactory runtime resCodec

        let! (resCtx: ReserveInventory.Context) =
            ReserveInventory.Context.create
                resRepo
                resDeps
                resProj
                ReserveInventory.TemporaryReservation.Policies.defaultTemporaryReservationPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "ReserveInventory")

        runtime.RegisterStop(fun _ -> task { resCtx.Dispose() })

        // 4. Evaluate ATP (CA-P-004)
        let atpCodec = Medhavi.Foundation.Codec.json<EvaluateATP.Model.PromiseEvaluationEvent>

        let atpDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "EvaluateATP"
                EvaluateATP.ACL.toArsEventId
                (atpCodec.Encode >> Result.mapError string)
                traceCodec

        let! (atpCtx: EvaluateATP.Context) =
            EvaluateATP.Context.create
                atpDeps
                EvaluateATP.Policies.defaultMultiOptionPolicy
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "EvaluateATP")

        runtime.RegisterStop(fun _ -> task { atpCtx.Dispose() })

        // 5. Evaluate CTP (CA-P-005)
        let ctpCodec = Medhavi.Foundation.Codec.json<EvaluateCTP.Model.CTPEvent>

        let ctpDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "EvaluateCTP"
                EvaluateCTP.ACL.toArsEventId
                (ctpCodec.Encode >> Result.mapError string)
                traceCodec

        let! (ctpCtx: EvaluateCTP.Context) =
            EvaluateCTP.Context.create
                ctpDeps
                EvaluateCTP.Policies.defaultCTPPolicy
                EvaluateATP.Policies.defaultMultiOptionPolicy
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "EvaluateCTP")

        runtime.RegisterStop(fun _ -> task { ctpCtx.Dispose() })

        // 6. Establish Commitments (CA-P-006) — commRepo hoisted above ports for GetCommitmentSummary local fact read.
        let explRepo =
            ModuleRuntime.createRepo<
                EstablishCommitments.PromiseExplanation.Model.PromiseExplanation,
                PromiseExplanationId,
                EstablishCommitments.PromiseExplanation.Model.PromiseExplanationEvent
             >
                runtime

        let explCodec =
            Medhavi.Foundation.Codec.json<EstablishCommitments.PromiseExplanation.Model.PromiseExplanationEvent>

        let explDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseExplanation"
                EstablishCommitments.PromiseExplanation.ACL.toArsEventId
                (explCodec.Encode >> Result.mapError string)
                traceCodec

        let explProj = ModuleRuntime.createProjectionFactory runtime explCodec

        let! (commCtx: EstablishCommitments.Context) =
            EstablishCommitments.Context.create
                commRepo
                commDeps
                commProj
                EstablishCommitments.OrderCommitment.Policies.defaultCommitmentPolicy
                explRepo
                explDeps
                explProj
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "EstablishCommitments")

        runtime.RegisterStop(fun _ -> task { commCtx.Dispose() })

        // 7. Assess Promise Risk (CA-P-007) — decoupled from EstablishCommitments repo (uses PromisePorts).
        let riskRepo =
            ModuleRuntime.createRepo<
                AssessPromiseRisk.PromiseRiskAssessment.Model.PromiseRiskAssessment,
                PromiseRiskAssessmentId,
                AssessPromiseRisk.PromiseRiskAssessment.Model.PromiseRiskEvent
             >
                runtime

        let riskCodec = Medhavi.Foundation.Codec.json<AssessPromiseRisk.PromiseRiskAssessment.Model.PromiseRiskEvent>

        let riskDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseRiskAssessment"
                AssessPromiseRisk.PromiseRiskAssessment.ACL.toArsEventId
                (riskCodec.Encode >> Result.mapError string)
                traceCodec

        let riskProj = ModuleRuntime.createProjectionFactory runtime riskCodec

        let! (riskCtx: AssessPromiseRisk.Context) =
            AssessPromiseRisk.Context.create
                riskRepo
                riskDeps
                riskProj
                AssessPromiseRisk.PromiseRiskAssessment.Policies.defaultPolicy
                knowledge
                ports
                scopeId
            |> TaskResult.mapError(mapAppStartup "AssessPromiseRisk")

        runtime.RegisterStop(fun _ -> task { riskCtx.Dispose() })

        // 8. Manage Backorders (CA-P-008)
        let boRepo =
            ModuleRuntime.createRepo<
                ManageBackorders.BackorderRecord.Model.BackorderRecord,
                BackorderId,
                ManageBackorders.BackorderRecord.Model.BackorderEvent
             >
                runtime

        let boCodec = Medhavi.Foundation.Codec.json<ManageBackorders.BackorderRecord.Model.BackorderEvent>

        let boDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "BackorderRecord"
                ManageBackorders.BackorderRecord.ACL.toArsEventId
                (boCodec.Encode >> Result.mapError string)
                traceCodec

        let boProj = ModuleRuntime.createProjectionFactory runtime boCodec

        let! (boCtx: ManageBackorders.Context) =
            ManageBackorders.Context.create
                boRepo
                boDeps
                boProj
                ManageBackorders.BackorderRecord.Policies.defaultPolicy
                knowledge
                ports
                scopeId
            |> TaskResult.mapError(mapAppStartup "ManageBackorders")

        runtime.RegisterStop(fun _ -> task { boCtx.Dispose() })

        // 9. Resolve Exceptions (CA-P-009) — decoupled from EstablishCommitments repo (uses PromisePorts).
        let excRepo =
            ModuleRuntime.createRepo<
                ResolveExceptions.PromiseExceptionAssessment.Model.PromiseExceptionAssessment,
                PromiseExceptionId,
                ResolveExceptions.PromiseExceptionAssessment.Model.PromiseExceptionEvent
             >
                runtime

        let excCodec =
            Medhavi.Foundation.Codec.json<ResolveExceptions.PromiseExceptionAssessment.Model.PromiseExceptionEvent>

        let excDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseExceptionAssessment"
                ResolveExceptions.PromiseExceptionAssessment.ACL.toArsEventId
                (excCodec.Encode >> Result.mapError string)
                traceCodec

        let excProj = ModuleRuntime.createProjectionFactory runtime excCodec

        let! (excCtx: ResolveExceptions.Context) =
            ResolveExceptions.Context.create
                excRepo
                excDeps
                excProj
                ResolveExceptions.PromiseExceptionAssessment.Policies.defaultPolicy
                knowledge
                ports
                scopeId
            |> TaskResult.mapError(mapAppStartup "ResolveExceptions")

        runtime.RegisterStop(fun _ -> task { excCtx.Dispose() })

        // 10. Measure Performance (CA-P-010)
        let qaRepo =
            ModuleRuntime.createRepo<
                MeasurePerformance.PromiseQualityAssessment.Model.PromiseQualityAssessment,
                PromiseQualityAssessmentId,
                MeasurePerformance.PromiseQualityAssessment.Model.CommitmentQualityEvent
             >
                runtime

        let qaCodec =
            Medhavi.Foundation.Codec.json<MeasurePerformance.PromiseQualityAssessment.Model.CommitmentQualityEvent>

        let qaDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseQualityAssessment"
                MeasurePerformance.PromiseQualityAssessment.ACL.toArsEventId
                (qaCodec.Encode >> Result.mapError string)
                traceCodec

        let qaProj = ModuleRuntime.createProjectionFactory runtime qaCodec

        let! (qaCtx: MeasurePerformance.Context) =
            MeasurePerformance.Context.create
                qaRepo
                qaDeps
                qaProj
                MeasurePerformance.PromiseQualityAssessment.Policies.SlaMeasurementPolicy.defaultPolicy
                knowledge
            |> TaskResult.mapError(mapAppStartup "MeasurePerformance")

        runtime.RegisterStop(fun _ -> task { qaCtx.Dispose() })

        // 11. Learn From Promises (CA-P-011)
        let lnRepo =
            ModuleRuntime.createRepo<
                LearnFromPromises.PromiseCalibrationModel.Model.PromiseCalibrationModel,
                PromiseLearningId,
                LearnFromPromises.PromiseCalibrationModel.Model.PromiseCalibrationEvent
             >
                runtime

        let lnCodec =
            Medhavi.Foundation.Codec.json<LearnFromPromises.PromiseCalibrationModel.Model.PromiseCalibrationEvent>

        let lnDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseCalibrationModel"
                LearnFromPromises.PromiseCalibrationModel.ACL.toArsEventId
                (lnCodec.Encode >> Result.mapError string)
                traceCodec

        let lnProj = ModuleRuntime.createProjectionFactory runtime lnCodec

        let! (lnCtx: LearnFromPromises.Context) =
            LearnFromPromises.Context.create
                lnRepo
                lnDeps
                lnProj
                LearnFromPromises.PromiseCalibrationModel.Policies.PromisingModelCalibrationPolicy.defaultPolicy
                knowledge
            |> TaskResult.mapError(mapAppStartup "LearnFromPromises")

        runtime.RegisterStop(fun _ -> task { lnCtx.Dispose() })

        let evaluateAtp (req: EvaluateATPOptionsReq) : Task<Result<ATPFeasibilityAssessmentDto, ApiError>> =
            taskResult {
                let! assessment = atpCtx.Commands.Evaluate req |> TaskResult.mapError AclHelpers.mapAppErrorToApiError

                return EvaluateATP.Projection.mapAssessmentToDto assessment
            }

        let evaluateCtp (req: EvaluateCTPOptionsReq) : Task<Result<CTPFeasibilityAssessmentDto, ApiError>> =
            taskResult {
                let! assessment = ctpCtx.Commands.Evaluate req |> TaskResult.mapError AclHelpers.mapAppErrorToApiError

                return EvaluateCTP.Projection.mapToDto assessment
            }

        let api: PromiseModuleApi =
            {
                OrderBook = understandCtx.Commands.OrderBook
                CustomerProfiles = understandCtx.Commands.CustomerProfiles
                OrderBookQueries = adaptQuery OrderBookSnapshotId.create understandCtx.OrderBookQueries
                CustomerProfileQueries = adaptQuery CustomerId.create understandCtx.CustomerProfileQueries
                Allocation = allocCtx.Commands.Allocation
                AllocationQueries = adaptQuery AllocationPoolId.create allocCtx.AllocationQueries
                Reservation = resCtx.Commands.Reservations
                ReservationQueries = adaptQuery TemporaryReservationId.create resCtx.ReservationQueries
                Evaluation =
                    {
                        EvaluateATP = evaluateAtp
                        EvaluateCTP = evaluateCtp
                    }
                Commitments = commCtx.Commands.Commitment
                CommitmentQueries = adaptQuery OrderCommitmentId.create commCtx.CommitmentQueries
                Explanation = commCtx.Commands.Explanation
                ExplanationQueries = adaptQuery PromiseExplanationId.create commCtx.ExplanationQueries
                Risk = riskCtx.Commands.Risk
                RiskQueries = adaptQuery PromiseRiskAssessmentId.create riskCtx.RiskQueries
                Backorder = boCtx.Commands.Backorders
                BackorderQueries = adaptQuery BackorderId.create boCtx.BackorderQueries
                ExceptionApi = excCtx.Commands.Exception
                ExceptionQueries = adaptQuery PromiseExceptionId.create excCtx.ExceptionQueries
                Quality = qaCtx.Commands
                QualityQueries = adaptQuery PromiseQualityAssessmentId.create qaCtx.QualityQueries
                Learning = lnCtx.Commands
                LearningQueries = adaptQuery PromiseLearningId.create lnCtx.LearningQueries
            }

        return
            {
                Name = "Promise"
                Api = api
                Start = runtime.Start
                Health = runtime.Health
                Stop = runtime.Stop
            }
    }
