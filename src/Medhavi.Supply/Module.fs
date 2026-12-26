/// Opaque Bounded-Context Hosting Boundary for Medhavi.Supply.
/// Composes all 13 Supply capabilities (CA-S-001..CA-S-013) via Foundation ModuleRuntime,
/// owns BN-S-110 notification dispatch after EV-S-110 and exposes flat Medhavi.Contracts.SupplyModuleApi via HostedModule.
module Medhavi.Supply.Module

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply

type private SupplyMdSnapshotMsg =
    | SupMdSet of MasterDataCatalogPublishedNotification
    | SupMdTryGet of AsyncReplyChannel<MasterDataCatalogPublishedNotification option>
    | SupMdStop of AsyncReplyChannel<unit>

type private SupplyPictureMsg =
    | SupPicSet of EnterprisePicturePublishedNotification
    | SupPicTryGet of PlanningScopeId * AsyncReplyChannel<EnterprisePicturePublishedNotification option>
    | SupPicStop of AsyncReplyChannel<unit>

type private ForecastSnapshotState =
    {
        Snapshots: Map<PlanningScopeId, ForecastPublicationSnapshot>
        Hydrated: bool
    }

type private ForecastSnapshotMsg =
    | FcSnapSet of ForecastPublicationSnapshot
    | FcSnapMarkHydrated
    | FcSnapGetState of AsyncReplyChannel<ForecastSnapshotState>
    | FcSnapStop of AsyncReplyChannel<unit>

let private createLocalForecastSnapshotReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<ForecastPublicationSnapshot>

    let agent =
        MailboxProcessor<ForecastSnapshotMsg>.Start(fun inbox ->
            let rec loop (state: ForecastSnapshotState) =
                async {
                    match! inbox.Receive() with
                    | FcSnapStop ch ->
                        ch.Reply()
                        return ()
                    | FcSnapMarkHydrated -> return! loop { state with Hydrated = true }
                    | FcSnapGetState ch ->
                        ch.Reply state
                        return! loop state
                    | FcSnapSet snap ->
                        let nextSnapshots =
                            match Map.tryFind snap.PlanningScopeId state.Snapshots with
                            | Some prev when
                                prev.PublicationTime > snap.PublicationTime
                                || (prev.PublicationTime = snap.PublicationTime
                                    && prev.VersionNumber > snap.VersionNumber)
                                ->
                                state.Snapshots
                            | _ -> Map.add snap.PlanningScopeId snap state.Snapshots

                        return! loop { state with Snapshots = nextSnapshots }
                }

            loop
                {
                    Snapshots = Map.empty
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = ForecastPublicationSnapshotContract.eventType then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(FcSnapSet snap)
                Ok()
            | Error err ->
                Error(
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization $"ForecastPublicationSnapshot: {err}"
                    )
                )
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Supply.ForecastPublicationSnapshot"
            (SubscriptionMode.Stream ForecastPublicationSnapshotContract.streamName)
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply FcSnapStop |> Async.StartAsTask)

    fun () ->
        taskResult {
            let! (state: ForecastSnapshotState) =
                agent.PostAndAsyncReply FcSnapGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

            let! (effectiveState: ForecastSnapshotState) =
                if state.Hydrated then
                    TaskResult.return' state
                else
                    taskResult {
                        let! (events: EnvelopedEvent list) =
                            platform.EventTransport.ReadStream
                                ForecastPublicationSnapshotContract.streamName
                                None
                                None
                                CancellationToken.None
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

                        agent.Post FcSnapMarkHydrated
                        return! agent.PostAndAsyncReply FcSnapGetState |> Async.StartAsTask |> TaskResult.ofTaskValue
                    }

            return effectiveState.Snapshots
        }

let private computeDailyDemandStatistics
    (seriesLabel: string)
    (lines: ForecastSnapshotLine list)
    : Result<DemandStatisticsFact, ApplicationError> =
    match lines with
    | [] -> Error(ApplicationError.Domain(DomainError.notFound("ForecastPublicationSnapshot.Series", seriesLabel)))
    | xs ->
        let nonDailyOpt =
            xs
            |> List.tryFind(fun l ->
                (Timestamp.value l.BucketEnd) - (Timestamp.value l.BucketStart) <> TimeSpan.FromDays 1.0)

        match nonDailyOpt with
        | Some bad ->
            let spanHours = ((Timestamp.value bad.BucketEnd) - (Timestamp.value bad.BucketStart)).TotalHours

            Error(
                ApplicationError.Infrastructure(
                    InfrastructureError.Serialization
                        $"ForecastPublicationSnapshot series '{seriesLabel}' contains non-daily bucket ({spanHours}h); refusing unnormalized daily DemandStatistics."
                )
            )
        | None ->
            let quantities = xs |> List.map(fun l -> Quantity.value l.Mean)
            let mean = List.average quantities

            let variance =
                quantities
                |> List.averageBy(fun q ->
                    let diff = q - mean
                    diff * diff)

            let stdDev = decimal(Math.Sqrt(float variance))

            Ok
                {
                    AverageDemand = mean
                    DemandStdDev = stdDev
                    ObservationCount = quantities.Length
                }

type private ForecastVersionState =
    {
        Versions: Map<PlanningScopeId, int>
        Hydrated: bool
    }

type private ForecastVersionMsg =
    | FcVerSet of PlanningScopeId * int
    | FcVerMarkHydrated
    | FcVerGetState of AsyncReplyChannel<ForecastVersionState>
    | FcVerStop of AsyncReplyChannel<unit>

let private createLocalForecastVersionReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<ForecastPublishedNotification>

    let agent =
        MailboxProcessor<ForecastVersionMsg>.Start(fun inbox ->
            let rec loop (state: ForecastVersionState) =
                async {
                    match! inbox.Receive() with
                    | FcVerStop ch ->
                        ch.Reply()
                        return ()
                    | FcVerMarkHydrated -> return! loop { state with Hydrated = true }
                    | FcVerGetState ch ->
                        ch.Reply state
                        return! loop state
                    | FcVerSet(scopeId, ver) ->
                        let nextVersions =
                            match Map.tryFind scopeId state.Versions with
                            | Some prev when prev >= ver -> state.Versions
                            | _ -> Map.add scopeId ver state.Versions

                        return! loop { state with Versions = nextVersions }
                }

            loop
                {
                    Versions = Map.empty
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
            match codec.Decode env.Envelope.DataJson with
            | Ok notif ->
                agent.Post(FcVerSet(notif.PlanningScopeId, notif.VersionNumber))
                Ok()
            | Error err -> Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BN-D-011: {err}"))
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription "Supply.ForecastPublishedVersion" SubscriptionMode.All (fun env ->
            Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply FcVerStop |> Async.StartAsTask)

    fun (scopeId: PlanningScopeId) ->
        taskResult {
            let! (state: ForecastVersionState) =
                agent.PostAndAsyncReply FcVerGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

            let! (effectiveState: ForecastVersionState) =
                if state.Hydrated then
                    TaskResult.return' state
                else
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

                        agent.Post FcVerMarkHydrated
                        return! agent.PostAndAsyncReply FcVerGetState |> Async.StartAsTask |> TaskResult.ofTaskValue
                    }

            return Map.tryFind scopeId effectiveState.Versions
        }

let private createLocalMasterDataReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>

    let agent =
        MailboxProcessor<SupplyMdSnapshotMsg>.Start(fun inbox ->
            let rec loop (current: MasterDataCatalogPublishedNotification option) =
                async {
                    match! inbox.Receive() with
                    | SupMdStop ch ->
                        ch.Reply()
                        return ()
                    | SupMdSet snap ->
                        let next =
                            match current with
                            | Some prev when prev.CatalogVersion > snap.CatalogVersion -> current
                            | _ -> Some snap

                        return! loop next
                    | SupMdTryGet ch ->
                        ch.Reply current
                        return! loop current
                }

            loop None)

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = MasterDataNotificationContracts.catalogPublished.NotificationId then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(SupMdSet snap)
                Ok()
            | Error err -> Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BN-M-001: {err}"))
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Supply.MasterDataSnapshot"
            (SubscriptionMode.Stream "category-MasterDataCatalogSnapshot")
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply SupMdStop |> Async.StartAsTask)

    fun () ->
        task {
            match! agent.PostAndAsyncReply SupMdTryGet |> Async.StartAsTask with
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
                        let! snapOpt = agent.PostAndAsyncReply SupMdTryGet |> Async.StartAsTask
                        return Ok snapOpt
        }

let private createLocalPictureReader (runtime: ModuleRuntime.ModuleRuntime) =
    let codec = Medhavi.Foundation.Codec.json<EnterprisePicturePublishedNotification>

    let agent =
        MailboxProcessor<SupplyPictureMsg>.Start(fun inbox ->
            let rec loop (state: Map<PlanningScopeId, EnterprisePicturePublishedNotification>) =
                async {
                    match! inbox.Receive() with
                    | SupPicStop ch ->
                        ch.Reply()
                        return ()
                    | SupPicSet notif ->
                        let next =
                            match Map.tryFind notif.PlanningScopeId state with
                            | Some prev when prev.Version > notif.Version -> state
                            | _ -> Map.add notif.PlanningScopeId notif state

                        return! loop next
                    | SupPicTryGet(scopeId, ch) ->
                        ch.Reply(Map.tryFind scopeId state)
                        return! loop state
                }

            loop Map.empty)

    let _sub =
        runtime.RegisterDeferredSubscription "Supply.EnterprisePictureSnapshot" SubscriptionMode.All (fun env ->
            if env.Envelope.EventType = ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id then
                match codec.Decode env.Envelope.DataJson with
                | Ok notif ->
                    agent.Post(SupPicSet notif)
                    Task.FromResult(Ok())
                | Error err ->
                    Task.FromResult(
                        Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BN-C-001: {err}"))
                    )
            else
                Task.FromResult(Ok()))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply SupPicStop |> Async.StartAsTask)

    fun (scopeId: PlanningScopeId) -> agent.PostAndAsyncReply(fun ch -> SupPicTryGet(scopeId, ch)) |> Async.StartAsTask

type SupplyConfig =
    {
        OperationalParametersDocumentKey: string
        DefaultPlanningScopeId: string
        DefaultHorizonId: string
        DefaultPeriodId: string
        DefaultLocationId: string
        DefaultResourceId: string
        DefaultSupplierId: string
        DefaultItemId: string
        DefaultProcurementReqId: string
        DefaultProcurementPlanId: string
        DefaultCycleId: string
        DefaultPublicationAuthority: string
    }

type private RawSupplyItemOpParams =
    {
        ItemId: string
        LeadTimeDays: int
        LeadTimeStdDevDays: decimal
        SafetyStockQty: decimal
        RemainingLifetimeDemand: decimal
        Moq: decimal
        PackagingMultiple: decimal
        PurchasingLeadTimeDays: decimal
        InboundTransitLeadTimeDays: decimal
        QualityInspectionBufferDays: decimal
        GracePeriodDays: decimal
    }

type private RawSupplyBomEdgeOpParams =
    {
        ParentItem: string
        ComponentItem: string
        ScrapFactor: decimal
        SupplyLeadTimeDays: int
    }

type private RawSupplyLocationOpParams =
    {
        LocationId: string
        DefaultDockCapacityUnits: decimal
        AllocatedDockUnits: decimal
    }

type private RawSupplyResourceOpParams =
    {
        ResourceId: string
        MaxPlannedCapacityHours: decimal
        RatePerHour: decimal
        NominalRunRateUnitsPerHour: decimal
        HasAlternateResource: bool
        IsUniqueCapability: bool
        ShiftId: string
        MaxOvertimeHours: decimal
        DefaultChangeoverHours: decimal
    }

type private RawSupplySupplierOpParams =
    {
        SupplierId: string
        IsApproved: bool
        IsCompliant: bool
        AvailableCapacity: decimal
        PurchasingLeadTimeDays: decimal
        InboundTransitLeadTimeDays: decimal
        HistoricalOTIF: decimal
        HistoricalLeadTimeStdDevDays: decimal
        MeanPromiseDateSlippageDays: decimal
        QualifiedAlternateSuppliersCount: int
        CategoryTotalSpend: decimal
        ContractedVolumeSurgeTolerance: decimal
        QualityAcceptanceRate: decimal
        RevisionsInsideFrozenWindow: int
        AverageAcknowledgementHours: decimal
        AverageCommitmentHours: decimal
        DormancyDays: decimal
        DefaultAllocationRatio: decimal
        Items: string list
    }

type private RawSupplyLaneOpParams =
    {
        LaneId: string
        TransitLeadTimeDays: int
        TransitTimeHours: decimal
        DailyCapacity: decimal
        AllocatedCapacity: decimal
    }

type private RawSupplyOperationalParameters =
    {
        Items: RawSupplyItemOpParams list
        BomEdges: RawSupplyBomEdgeOpParams list
        Locations: RawSupplyLocationOpParams list
        Resources: RawSupplyResourceOpParams list
        Suppliers: RawSupplySupplierOpParams list
        Lanes: RawSupplyLaneOpParams list
    }

type private ValidatedSupplyOperationalParameters =
    {
        Items: Map<string, RawSupplyItemOpParams>
        BomEdges: Map<string * string, RawSupplyBomEdgeOpParams>
        Locations: Map<string, RawSupplyLocationOpParams>
        Resources: Map<string, RawSupplyResourceOpParams>
        Suppliers: RawSupplySupplierOpParams list
        SuppliersById: Map<string, RawSupplySupplierOpParams>
        Lanes: Map<string, RawSupplyLaneOpParams>
    }

let private validateSupplyOperationalParameters
    (doc: RawSupplyOperationalParameters)
    : Result<ValidatedSupplyOperationalParameters, string list> =
    let checkListNonNull label (xs: 'a list) = if isNull(box xs) then [ $"{label} section is missing or null." ] else []

    let nullErrors =
        checkListNonNull "Items" doc.Items
        @ checkListNonNull "BomEdges" doc.BomEdges
        @ checkListNonNull "Locations" doc.Locations
        @ checkListNonNull "Resources" doc.Resources
        @ checkListNonNull "Suppliers" doc.Suppliers
        @ checkListNonNull "Lanes" doc.Lanes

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

        let unitInterval label value =
            if value < 0m || value > 1m then
                [ $"{label} must be in [0, 1], got {value}." ]
            else
                []

        let itemErrors =
            dupErrors "Items" (doc.Items |> List.map(fun i -> i.ItemId))
            @ (doc.Items
               |> List.collect(fun i ->
                   let p = $"Item '{i.ItemId}'"

                   nonBlank "Item.ItemId" i.ItemId
                   @ nonNegInt $"{p}.LeadTimeDays" i.LeadTimeDays
                   @ nonNegDec $"{p}.LeadTimeStdDevDays" i.LeadTimeStdDevDays
                   @ nonNegDec $"{p}.SafetyStockQty" i.SafetyStockQty
                   @ nonNegDec $"{p}.RemainingLifetimeDemand" i.RemainingLifetimeDemand
                   @ nonNegDec $"{p}.Moq" i.Moq
                   @ nonNegDec $"{p}.PackagingMultiple" i.PackagingMultiple
                   @ nonNegDec $"{p}.PurchasingLeadTimeDays" i.PurchasingLeadTimeDays
                   @ nonNegDec $"{p}.InboundTransitLeadTimeDays" i.InboundTransitLeadTimeDays
                   @ nonNegDec $"{p}.QualityInspectionBufferDays" i.QualityInspectionBufferDays
                   @ nonNegDec $"{p}.GracePeriodDays" i.GracePeriodDays))

        let bomErrors =
            dupErrors "BomEdges" (doc.BomEdges |> List.map(fun b -> $"{b.ParentItem}->{b.ComponentItem}"))
            @ (doc.BomEdges
               |> List.collect(fun b ->
                   let p = $"BomEdge '{b.ParentItem}->{b.ComponentItem}'"

                   nonBlank "BomEdge.ParentItem" b.ParentItem
                   @ nonBlank "BomEdge.ComponentItem" b.ComponentItem
                   @ nonNegDec $"{p}.ScrapFactor" b.ScrapFactor
                   @ nonNegInt $"{p}.SupplyLeadTimeDays" b.SupplyLeadTimeDays))

        let locErrors =
            dupErrors "Locations" (doc.Locations |> List.map(fun l -> l.LocationId))
            @ (doc.Locations
               |> List.collect(fun l ->
                   let p = $"Location '{l.LocationId}'"

                   nonBlank "Location.LocationId" l.LocationId
                   @ nonNegDec $"{p}.DefaultDockCapacityUnits" l.DefaultDockCapacityUnits
                   @ nonNegDec $"{p}.AllocatedDockUnits" l.AllocatedDockUnits))

        let resErrors =
            dupErrors "Resources" (doc.Resources |> List.map(fun r -> r.ResourceId))
            @ (doc.Resources
               |> List.collect(fun r ->
                   let p = $"Resource '{r.ResourceId}'"

                   nonBlank "Resource.ResourceId" r.ResourceId
                   @ nonBlank $"{p}.ShiftId" r.ShiftId
                   @ nonNegDec $"{p}.MaxPlannedCapacityHours" r.MaxPlannedCapacityHours
                   @ nonNegDec $"{p}.RatePerHour" r.RatePerHour
                   @ nonNegDec $"{p}.NominalRunRateUnitsPerHour" r.NominalRunRateUnitsPerHour
                   @ nonNegDec $"{p}.MaxOvertimeHours" r.MaxOvertimeHours
                   @ nonNegDec $"{p}.DefaultChangeoverHours" r.DefaultChangeoverHours))

        let supErrors =
            dupErrors "Suppliers" (doc.Suppliers |> List.map(fun s -> s.SupplierId))
            @ (doc.Suppliers
               |> List.collect(fun s ->
                   let p = $"Supplier '{s.SupplierId}'"
                   let itemsNull = checkListNonNull $"{p}.Items" s.Items

                   let itemRefErrors =
                       if not(List.isEmpty itemsNull) then
                           itemsNull
                       else
                           dupErrors $"{p}.Items" s.Items @ (s.Items |> List.collect(nonBlank $"{p}.Items[]"))

                   nonBlank "Supplier.SupplierId" s.SupplierId
                   @ nonNegDec $"{p}.AvailableCapacity" s.AvailableCapacity
                   @ nonNegDec $"{p}.PurchasingLeadTimeDays" s.PurchasingLeadTimeDays
                   @ nonNegDec $"{p}.InboundTransitLeadTimeDays" s.InboundTransitLeadTimeDays
                   @ unitInterval $"{p}.HistoricalOTIF" s.HistoricalOTIF
                   @ nonNegDec $"{p}.HistoricalLeadTimeStdDevDays" s.HistoricalLeadTimeStdDevDays
                   @ nonNegDec $"{p}.MeanPromiseDateSlippageDays" s.MeanPromiseDateSlippageDays
                   @ nonNegInt $"{p}.QualifiedAlternateSuppliersCount" s.QualifiedAlternateSuppliersCount
                   @ nonNegDec $"{p}.CategoryTotalSpend" s.CategoryTotalSpend
                   @ nonNegDec $"{p}.ContractedVolumeSurgeTolerance" s.ContractedVolumeSurgeTolerance
                   @ unitInterval $"{p}.QualityAcceptanceRate" s.QualityAcceptanceRate
                   @ nonNegInt $"{p}.RevisionsInsideFrozenWindow" s.RevisionsInsideFrozenWindow
                   @ nonNegDec $"{p}.AverageAcknowledgementHours" s.AverageAcknowledgementHours
                   @ nonNegDec $"{p}.AverageCommitmentHours" s.AverageCommitmentHours
                   @ nonNegDec $"{p}.DormancyDays" s.DormancyDays
                   @ unitInterval $"{p}.DefaultAllocationRatio" s.DefaultAllocationRatio
                   @ itemRefErrors))

        let laneErrors =
            dupErrors "Lanes" (doc.Lanes |> List.map(fun l -> l.LaneId))
            @ (doc.Lanes
               |> List.collect(fun l ->
                   let p = $"Lane '{l.LaneId}'"

                   nonBlank "Lane.LaneId" l.LaneId
                   @ nonNegInt $"{p}.TransitLeadTimeDays" l.TransitLeadTimeDays
                   @ nonNegDec $"{p}.TransitTimeHours" l.TransitTimeHours
                   @ nonNegDec $"{p}.DailyCapacity" l.DailyCapacity
                   @ nonNegDec $"{p}.AllocatedCapacity" l.AllocatedCapacity))

        let allErrors = itemErrors @ bomErrors @ locErrors @ resErrors @ supErrors @ laneErrors

        if not(List.isEmpty allErrors) then
            Error allErrors
        else
            Ok
                {
                    Items = doc.Items |> List.map(fun i -> (i.ItemId, i)) |> Map.ofList
                    BomEdges = doc.BomEdges |> List.map(fun b -> ((b.ParentItem, b.ComponentItem), b)) |> Map.ofList
                    Locations = doc.Locations |> List.map(fun l -> (l.LocationId, l)) |> Map.ofList
                    Resources = doc.Resources |> List.map(fun r -> (r.ResourceId, r)) |> Map.ofList
                    Suppliers = doc.Suppliers
                    SuppliersById = doc.Suppliers |> List.map(fun s -> (s.SupplierId, s)) |> Map.ofList
                    Lanes = doc.Lanes |> List.map(fun l -> (l.LaneId, l)) |> Map.ofList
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

let private validateNonBlank (fieldName: string) (value: string) : Result<string, StartupError> =
    if String.IsNullOrWhiteSpace value then
        Error(StartupError.InvalidConfiguration("Supply", $"{fieldName} cannot be empty."))
    else
        Ok(value.Trim())

let bootstrap
    (config: SupplyConfig)
    (platform: PlatformEnvironment)
    : TaskResult<HostedModule<SupplyModuleApi>, StartupError> =
    taskResult {
        let! (opDocKey: string) =
            validateNonBlank "OperationalParametersDocumentKey" config.OperationalParametersDocumentKey
            |> TaskResult.ofResult

        let! (opRawOpt: string option) =
            platform.ReadOnlyDocs.ReadDocument opDocKey CancellationToken.None
            |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure("Supply", pf))

        let! (opRawJson: string) =
            match opRawOpt with
            | Some json -> TaskResult.return' json
            | None ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(
                        "Supply",
                        [ $"Required operational parameters document '{opDocKey}' was not found." ]
                    )
                )

        let! (opParams: ValidatedSupplyOperationalParameters) =
            match Medhavi.Foundation.Codec.json<RawSupplyOperationalParameters>.Decode opRawJson with
            | Error decErr ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData("Supply", [ $"Invalid JSON in '{opDocKey}': {decErr}" ])
                )
            | Ok parsed when isNull(box parsed) ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData("Supply", [ $"Document '{opDocKey}' deserialized to null." ])
                )
            | Ok parsed ->
                match validateSupplyOperationalParameters parsed with
                | Ok validated -> TaskResult.return' validated
                | Error errs -> TaskResult.fail(StartupError.InvalidReferenceData("Supply", errs))

        let! (_: PlanningScopeId) =
            PlanningScopeId.create config.DefaultPlanningScopeId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Supply", $"Invalid DefaultPlanningScopeId: {e}"))
            |> TaskResult.ofResult

        let! (_: ForecastHorizonId) =
            ForecastHorizonId.create config.DefaultHorizonId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultHorizonId: {e}"))
            |> TaskResult.ofResult

        let! (_: EvaluationPeriodId) =
            EvaluationPeriodId.create config.DefaultPeriodId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultPeriodId: {e}"))
            |> TaskResult.ofResult

        let! (_: LocationId) =
            LocationId.create config.DefaultLocationId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultLocationId: {e}"))
            |> TaskResult.ofResult

        let! (_: PhysicalResourceId) =
            PhysicalResourceId.create config.DefaultResourceId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultResourceId: {e}"))
            |> TaskResult.ofResult

        let! (_: SupplierId) =
            SupplierId.create config.DefaultSupplierId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultSupplierId: {e}"))
            |> TaskResult.ofResult

        let! (_: ItemId) =
            ItemId.create config.DefaultItemId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultItemId: {e}"))
            |> TaskResult.ofResult

        let! (_: ProcurementRequirementId) =
            ProcurementRequirementId.create config.DefaultProcurementReqId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Supply", $"Invalid DefaultProcurementReqId: {e}"))
            |> TaskResult.ofResult

        let! (_: ProcurementPlanId) =
            ProcurementPlanId.create config.DefaultProcurementPlanId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Supply", $"Invalid DefaultProcurementPlanId: {e}"))
            |> TaskResult.ofResult

        let! (defaultCycleId: string) = validateNonBlank "DefaultCycleId" config.DefaultCycleId |> TaskResult.ofResult

        let! (defaultAuthority: string) =
            validateNonBlank "DefaultPublicationAuthority" config.DefaultPublicationAuthority |> TaskResult.ofResult

        let runtime = ModuleRuntime.createModuleRuntime "Supply" platform
        let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext "Supply"
        let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>
        let getMasterData = createLocalMasterDataReader runtime platform
        let getPicture = createLocalPictureReader runtime
        let getLatestForecastVersion = createLocalForecastVersionReader runtime platform
        let getForecastSnapshots = createLocalForecastSnapshotReader runtime platform

        let mapAppStartup (_cap: string) (err: ApplicationError) = StartupError.InfrastructureFailure("Supply", err)

        let unratifiedPort (portName: string) (blocker: string) : TaskResult<'T, ApplicationError> =
            TaskResult.fail(
                ApplicationError.Infrastructure(
                    InfrastructureError.UnratifiedDependency(
                        portName,
                        $"Requires ratified upstream provider ({blocker}); refusing fabricated default."
                    )
                )
            )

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

        // Supply owns its own aggregate repos; hoisted above ports for local read models (Batch 4, zero circular deps).
        let recRepo =
            ModuleRuntime.createRepo<
                UnderstandSupply.SupplyDataRecord.Model.SupplyDataRecord,
                SupplyDataRecordId,
                UnderstandSupply.SupplyDataRecord.Model.RecordEvent
             >
                runtime

        let undRepo =
            ModuleRuntime.createRepo<
                UnderstandSupply.SupplyUnderstanding.Model.SupplyUnderstanding,
                PlanningScopeId,
                UnderstandSupply.SupplyUnderstanding.Model.SupplyUnderstandingEvent
             >
                runtime

        let planRepo =
            ModuleRuntime.createRepo<
                PlanSupply.SupplyPlan.Model.SupplyPlan,
                SupplyPlanId,
                PlanSupply.SupplyPlan.Model.SupplyPlanEvent
             >
                runtime

        let invPosRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryPosition.Model.InventoryPositionAssessment,
                ItemLocationId,
                ManageInventory.InventoryPosition.Model.InventoryPositionEvent
             >
                runtime

        let supCommitRepo =
            ModuleRuntime.createRepo<
                CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitment,
                SupplierCommitmentId,
                CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentEvent
             >
                runtime

        let schedRepo =
            ModuleRuntime.createRepo<
                ScheduleProduction.ProductionSchedule.Model.ProductionScheduleAggregate,
                string,
                ScheduleProduction.ProductionSchedule.Model.ProductionScheduleEvent
             >
                runtime

        let senseRepo =
            ModuleRuntime.createRepo<
                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate,
                SupplyChangeAssessmentId,
                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeEvent
             >
                runtime

        let excRepo =
            ModuleRuntime.createRepo<
                DetectSupplyExceptions.SupplyExceptionAssessment.Model.SupplyExceptionAssessment,
                SupplyExceptionId,
                DetectSupplyExceptions.SupplyExceptionAssessment.Model.SupplyExceptionEvent
             >
                runtime

        let loadPictureSupplyFacts
            (pic: EnterprisePicturePublishedNotification)
            : TaskResult<SupplyFact list, ApplicationError> =
            taskResult {
                let refIds =
                    (pic.SupplyReferences |> List.map SupplyId.value)
                    @ (pic.InventoryReferences |> List.map InventoryId.toString)
                    |> List.distinct

                let! (factResults: Result<SupplyFact option, ApplicationError> array) =
                    refIds
                    |> List.map(fun rawId ->
                        task {
                            match SupplyDataRecordId.create rawId with
                            | Error e ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.Serialization
                                                $"BN-C-001 referenced invalid SupplyDataRecordId '{rawId}': {e}"
                                        )
                                    )
                            | Ok recId ->
                                match! recRepo.Get recId with
                                | Error repoErr ->
                                    return
                                        Error(
                                            ApplicationError.Infrastructure(
                                                InfrastructureError.Database
                                                    $"SupplyDataRecord.Get('{rawId}'): %A{repoErr}"
                                            )
                                        )
                                | Ok(Some(r: UnderstandSupply.SupplyDataRecord.Model.SupplyDataRecord)) when
                                    r.LifecycleState = UnderstandSupply.SupplyDataRecord.Model.Accepted
                                    ->
                                    return
                                        Ok(
                                            Some
                                                {
                                                    SupplyId = SupplyDataRecordId.value r.RecordId
                                                    Item = r.Item
                                                    Location = r.Location
                                                    Quantity = r.Quantity
                                                    SupplyType = r.SupplyType
                                                    AvailableDate = r.ExpectedDeliveryDate
                                                }
                                        )
                                | Ok _ -> return Ok None
                        })
                    |> Task.WhenAll
                    |> TaskResult.ofTaskValue

                let! (facts: SupplyFact list) =
                    factResults
                    |> Array.fold
                        (fun accRes itemRes ->
                            match accRes, itemRes with
                            | Error e, _ -> Error e
                            | Ok _, Error e -> Error e
                            | Ok acc, Ok(Some f) -> Ok(f :: acc)
                            | Ok acc, Ok None -> Ok acc)
                        (Ok [])
                    |> Result.map List.rev
                    |> TaskResult.ofResult

                return facts
            }

        let ensureItemInMd (snap: MasterDataCatalogPublishedNotification) (itemKey: string) =
            match snap.Catalog.Items |> List.tryFind(fun i -> i.Id = itemKey) with
            | Some item -> Ok item
            | None -> Error(ApplicationError.Domain(DomainError.notFound("Item", itemKey)))

        let ensureLocationInMd (snap: MasterDataCatalogPublishedNotification) (locKey: string) =
            if snap.Catalog.Locations |> List.exists(fun l -> l.Id = locKey) then
                Ok()
            else
                Error(ApplicationError.Domain(DomainError.notFound("Location", locKey)))

        let ensureSupplierInMd (snap: MasterDataCatalogPublishedNotification) (supKey: string) =
            if snap.Catalog.Suppliers |> List.exists(fun s -> s.Id = supKey) then
                Ok()
            else
                Error(ApplicationError.Domain(DomainError.notFound("Supplier", supKey)))

        let ensureResourceInMd (snap: MasterDataCatalogPublishedNotification) (resKey: string) =
            if snap.Catalog.Resources |> List.exists(fun r -> r.Id = resKey) then
                Ok()
            else
                Error(ApplicationError.Domain(DomainError.notFound("PhysicalResource", resKey)))

        let requireOpItem (itemKey: string) =
            match Map.tryFind itemKey opParams.Items with
            | Some item -> Ok item
            | None -> Error(ApplicationError.Domain(DomainError.notFound("SupplyOperationalParameters.Item", itemKey)))

        let requireOpResource (resKey: string) =
            match Map.tryFind resKey opParams.Resources with
            | Some res -> Ok res
            | None ->
                Error(ApplicationError.Domain(DomainError.notFound("SupplyOperationalParameters.Resource", resKey)))

        let requireOpSupplier (supKey: string) =
            match Map.tryFind supKey opParams.SuppliersById with
            | Some sup -> Ok sup
            | None ->
                Error(ApplicationError.Domain(DomainError.notFound("SupplyOperationalParameters.Supplier", supKey)))

        let requireOpLocation (locKey: string) =
            match Map.tryFind locKey opParams.Locations with
            | Some loc -> Ok loc
            | None ->
                Error(ApplicationError.Domain(DomainError.notFound("SupplyOperationalParameters.Location", locKey)))

        // Cross-BC ports backed by autonomous local BN-M-001 & BN-C-001 replicated read models + Supply Tier 3 operational parameters.
        let ports: SupplyPorts =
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
                SupplierExists =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            return snap.Catalog.Suppliers |> List.exists(fun s -> s.Id = SupplierId.value id)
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
                PlanningScopeExists =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                            return
                                snap.Catalog.PlanningScopes
                                |> List.exists(fun s -> s.Id = PlanningScopeId.value id)
                        }
                ForecastHorizonExists = fun _ -> unratifiedPort "ForecastHorizonExists" "O2 MasterData ratification"
                EvaluationPeriodExists = fun _ -> unratifiedPort "EvaluationPeriodExists" "O2 MasterData ratification"
                GetPictureSupplyFacts =
                    fun scopeId ->
                        taskResult {
                            match! getPicture scopeId with
                            | None ->
                                return
                                    {
                                        PictureVersion = 0L
                                        SupplyFacts = []
                                    }
                            | Some pic ->
                                let! (facts: SupplyFact list) = loadPictureSupplyFacts pic

                                return
                                    {
                                        PictureVersion = int64 pic.Version
                                        SupplyFacts = facts
                                    }
                        }
                GetSupplyChangeAssessments =
                    fun _ -> unratifiedPort "GetSupplyChangeAssessments" "SenseSupplyChanges CA-S-009 local read model"
                GetDemandForecast =
                    fun scopeId _horizonId ->
                        // Note: SE-D-003 ForecastPublication does not yet carry ForecastHorizonId (pending S29),
                        // so reads the latest published ForecastPublicationSnapshot for scopeId.
                        taskResult {
                            let! (snapshots: Map<PlanningScopeId, ForecastPublicationSnapshot>) = getForecastSnapshots()

                            match Map.tryFind scopeId snapshots with
                            | None ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.notFound(
                                                "ForecastPublicationSnapshot",
                                                PlanningScopeId.value scopeId
                                            )
                                        )
                                    )
                            | Some snap ->
                                let bucketIndex =
                                    snap.Lines
                                    |> List.map(fun l -> l.BucketStart)
                                    |> List.distinct
                                    |> List.sort
                                    |> List.mapi(fun idx ts -> (ts, idx + 1))
                                    |> Map.ofList

                                let! (facts: DemandForecastFact list) =
                                    snap.Lines
                                    |> List.fold
                                        (fun accRes l ->
                                            match accRes with
                                            | Error e -> Error e
                                            | Ok acc ->
                                                match Map.tryFind l.BucketStart bucketIndex with
                                                | None ->
                                                    Error(
                                                        ApplicationError.Infrastructure(
                                                            InfrastructureError.Serialization
                                                                $"ForecastPublicationSnapshot '{snap.PublicationId}' bucket index lookup failed."
                                                        )
                                                    )
                                                | Some bucketOrd ->
                                                    Ok(
                                                        {
                                                            Item = l.Item
                                                            Location = l.Location
                                                            PeriodBucket = bucketOrd
                                                            Quantity = l.Mean
                                                            NeedDate = l.BucketStart
                                                        }
                                                        :: acc
                                                    ))
                                        (Ok [])
                                    |> Result.map List.rev
                                    |> TaskResult.ofResult

                                return facts
                        }
                GetPlanTriggerVersions =
                    fun scopeId ->
                        taskResult {
                            let! (suOpt: UnderstandSupply.SupplyUnderstanding.Model.SupplyUnderstanding option) =
                                undRepo.Get scopeId
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let! (fcVerOpt: int option) = getLatestForecastVersion scopeId

                            let! (picOpt: EnterprisePicturePublishedNotification option) =
                                getPicture scopeId |> TaskResult.ofTaskValue

                            return
                                {
                                    SupplyUnderstandingVersion =
                                        suOpt |> Option.bind(fun s -> s.CurrentPublishedVersion)
                                    ForecastPublicationVersion = fcVerOpt
                                    EnterprisePictureVersion = picOpt |> Option.map(fun p -> int64 p.Version)
                                }
                        }
                GetBomComponents =
                    fun itemId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let parentKey = ItemId.value itemId
                            let! (_: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap parentKey |> TaskResult.ofResult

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
                                let! (components: BomComponentFact list) =
                                    bom.Lines
                                    |> List.fold
                                        (fun accRes line ->
                                            match accRes with
                                            | Error e -> Error e
                                            | Ok acc ->
                                                match ensureItemInMd snap line.ComponentItemId with
                                                | Error e -> Error e
                                                | Ok _ ->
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
                                                                        "SupplyOperationalParameters.BomEdge",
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
                                                                    ProductionLeadTimeDays = edge.SupplyLeadTimeDays
                                                                }
                                                                :: acc
                                                            ))
                                        (Ok [])
                                    |> Result.map List.rev
                                    |> TaskResult.ofResult

                                return components
                        }
                GetResourceCapacity =
                    fun resourceId _periodBucket ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let resKey = PhysicalResourceId.value resourceId
                            do! ensureResourceInMd snap resKey |> TaskResult.ofResult
                            let! (opRes: RawSupplyResourceOpParams) = requireOpResource resKey |> TaskResult.ofResult
                            return opRes.MaxPlannedCapacityHours
                        }
                GetSourcingAllocations =
                    fun itemId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let itemKey = ItemId.value itemId
                            let! (_: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap itemKey |> TaskResult.ofResult

                            let! (allocs: SourcingAllocationFact list) =
                                opParams.Suppliers
                                |> List.filter(fun s -> s.IsApproved && List.contains itemKey s.Items)
                                |> List.fold
                                    (fun accRes s ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match ensureSupplierInMd snap s.SupplierId with
                                            | Error e -> Error e
                                            | Ok() ->
                                                match SupplierId.create s.SupplierId with
                                                | Error e ->
                                                    Error(
                                                        ApplicationError.Infrastructure(
                                                            InfrastructureError.Serialization
                                                                $"SupplyOperationalParameters invalid SupplierId '{s.SupplierId}': {e}"
                                                        )
                                                    )
                                                | Ok supId ->
                                                    Ok(
                                                        {
                                                            Item = itemId
                                                            Supplier = supId
                                                            AllocationRatio = s.DefaultAllocationRatio
                                                        }
                                                        :: acc
                                                    ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return allocs
                        }
                GetLeadTimeDays =
                    fun itemId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let itemKey = ItemId.value itemId
                            let! (_: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap itemKey |> TaskResult.ofResult
                            let! (opItem: RawSupplyItemOpParams) = requireOpItem itemKey |> TaskResult.ofResult
                            return opItem.LeadTimeDays
                        }
                GetSafetyStockBuffer =
                    fun itemId locationId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let itemKey = ItemId.value itemId
                            let! (_: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap itemKey |> TaskResult.ofResult
                            do! ensureLocationInMd snap (LocationId.value locationId) |> TaskResult.ofResult
                            let! (opItem: RawSupplyItemOpParams) = requireOpItem itemKey |> TaskResult.ofResult
                            return opItem.SafetyStockQty
                        }
                GetItemLocationInventory =
                    fun _ _ -> unratifiedPort "GetItemLocationInventory" "O2 MasterData / Inventory fact store"
                GetDemandStatistics =
                    fun itemId locationId ->
                        taskResult {
                            let! (snapshots: Map<PlanningScopeId, ForecastPublicationSnapshot>) = getForecastSnapshots()
                            let seriesLabel = $"{ItemId.value itemId}@{LocationId.value locationId}"

                            let matchingByScope =
                                snapshots
                                |> Map.toList
                                |> List.choose(fun (scopeId, snap) ->
                                    let lines =
                                        snap.Lines |> List.filter(fun l -> l.Item = itemId && l.Location = locationId)

                                    if List.isEmpty lines then None else Some(scopeId, lines))

                            match matchingByScope with
                            | [] ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.notFound("ForecastPublicationSnapshot.Series", seriesLabel)
                                        )
                                    )
                            | [ (_, lines) ] ->
                                return! computeDailyDemandStatistics seriesLabel lines |> TaskResult.ofResult
                            | _ ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.conflict
                                                $"Multiple PlanningScope forecast snapshots contain series '{seriesLabel}'; cannot compute unambiguous DemandStatistics."
                                        )
                                    )
                        }
                GetLeadTimeStatistics =
                    fun itemId locationId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let itemKey = ItemId.value itemId
                            let! (_: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap itemKey |> TaskResult.ofResult
                            do! ensureLocationInMd snap (LocationId.value locationId) |> TaskResult.ofResult
                            let! (opItem: RawSupplyItemOpParams) = requireOpItem itemKey |> TaskResult.ofResult

                            let approved =
                                opParams.Suppliers
                                |> List.filter(fun s -> s.IsApproved && List.contains itemKey s.Items)

                            do!
                                approved
                                |> List.fold
                                    (fun accRes s ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok() -> ensureSupplierInMd snap s.SupplierId)
                                    (Ok())
                                |> TaskResult.ofResult

                            match approved with
                            | [] ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.notFound("ApprovedSupplierForItem", itemKey)
                                        )
                                    )
                            | _ ->
                                return
                                    {
                                        LeadTimeDays = opItem.LeadTimeDays
                                        LeadTimeStdDevDays = opItem.LeadTimeStdDevDays
                                        IsSingleSource = (approved.Length = 1)
                                        SupplierReliability = approved |> List.averageBy(fun s -> s.HistoricalOTIF)
                                    }
                        }
                GetItemValuation =
                    fun id ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let itemKey = ItemId.value id
                            let! (item: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap itemKey |> TaskResult.ofResult
                            let! (opItem: RawSupplyItemOpParams) = requireOpItem itemKey |> TaskResult.ofResult

                            return
                                {
                                    UnitCost = item.StandardCogs
                                    ShelfLifeDays = Some item.ShelfLifeDays
                                    RemainingLifetimeDemand = Some opItem.RemainingLifetimeDemand
                                }
                        }
                GetScopeItemLocations =
                    fun scopeId ->
                        taskResult {
                            match! getPicture scopeId with
                            | None ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.notFound("EnterprisePicture", PlanningScopeId.value scopeId)
                                        )
                                    )
                            | Some pic ->
                                let! (facts: SupplyFact list) = loadPictureSupplyFacts pic
                                return facts |> List.map(fun f -> (f.Item, f.Location)) |> List.distinct
                        }
                GetResourceCapacityFacts =
                    fun _ _ _ -> unratifiedPort "GetResourceCapacityFacts" "O2 MasterData ratification"
                GetResourceLoadFacts =
                    fun _ _ _ -> unratifiedPort "GetResourceLoadFacts" "Production schedule / load read model"
                GetScopeResources =
                    fun _ ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                            let! (ids: PhysicalResourceId list) =
                                snap.Catalog.Resources
                                |> List.fold
                                    (fun accRes r ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match PhysicalResourceId.create r.Id with
                                            | Ok id -> Ok(id :: acc)
                                            | Error e ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization
                                                            $"BN-M-001 contained invalid PhysicalResourceId '{r.Id}': {e}"
                                                    )
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return ids
                        }
                GetSupplierTelemetry =
                    fun supplierId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let supKey = SupplierId.value supplierId
                            do! ensureSupplierInMd snap supKey |> TaskResult.ofResult
                            let! (s: RawSupplySupplierOpParams) = requireOpSupplier supKey |> TaskResult.ofResult

                            return
                                Some
                                    {
                                        HistoricalOTIF = Some s.HistoricalOTIF
                                        HistoricalLeadTimeStdDevDays = Some s.HistoricalLeadTimeStdDevDays
                                        MeanPromiseDateSlippageDays = Some s.MeanPromiseDateSlippageDays
                                        QualifiedAlternateSuppliersCount = s.QualifiedAlternateSuppliersCount
                                        CategoryTotalSpend = s.CategoryTotalSpend
                                        ContractedVolumeSurgeTolerance = s.ContractedVolumeSurgeTolerance
                                        QualityAcceptanceRate = Some s.QualityAcceptanceRate
                                        RevisionsInsideFrozenWindow = s.RevisionsInsideFrozenWindow
                                        AverageAcknowledgementHours = s.AverageAcknowledgementHours
                                        AverageCommitmentHours = s.AverageCommitmentHours
                                        DormancyDays = s.DormancyDays
                                    }
                        }
                GetSupplierPortfolio =
                    fun supplierId ->
                        taskResult {
                            let! (allCommitments:
                                CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitment list) =
                                supCommitRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let isOpen state =
                                match state with
                                | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentState.Proposed
                                | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentState.Acknowledged
                                | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentState.Committed
                                | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentState.PartiallyCommitted
                                | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentState.AlternativeProposed
                                | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentState.Confirmed ->
                                    true
                                | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentState.Rejected ->
                                    false

                            let openCommitments =
                                allCommitments
                                |> List.filter(fun c -> c.SupplierId = supplierId && isOpen c.CurrentState)

                            match openCommitments with
                            | [] -> return None
                            | active ->
                                // Valuation uses BN-M-001 StandardCogs proxy (consistent with GetItemValuation) until PO unit price contract exists.
                                let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                                let costLookup =
                                    snap.Catalog.Items |> List.map(fun i -> (i.Id, i.StandardCogs)) |> Map.ofList

                                let! (totalQty, totalVal) =
                                    active
                                    |> List.fold
                                        (fun accRes c ->
                                            match accRes with
                                            | Error e -> Error e
                                            | Ok(qtyAcc, valAcc) ->
                                                let itemKey = ItemId.value c.ItemId

                                                match Map.tryFind itemKey costLookup with
                                                | None ->
                                                    Error(
                                                        ApplicationError.Domain(
                                                            DomainError.notFound("Item.StandardCogs", itemKey)
                                                        )
                                                    )
                                                | Some unitCost ->
                                                    let qty =
                                                        c.CommittedQuantity
                                                        |> Option.defaultValue c.RequestedQuantity
                                                        |> Quantity.value

                                                    Ok(qtyAcc + qty, valAcc + (qty * unitCost)))
                                        (Ok(0m, 0m))
                                    |> TaskResult.ofResult

                                return
                                    Some
                                        {
                                            OpenCommitmentsCount = active.Length
                                            OpenCommitmentsQuantity = totalQty
                                            EstimatedPortfolioValue = totalVal
                                        }
                        }
                GetScopeSuppliers =
                    fun _ ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                            let! (ids: SupplierId list) =
                                snap.Catalog.Suppliers
                                |> List.fold
                                    (fun accRes s ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match SupplierId.create s.Id with
                                            | Ok id -> Ok(id :: acc)
                                            | Error e ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization
                                                            $"BN-M-001 contained invalid SupplierId '{s.Id}': {e}"
                                                    )
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return ids
                        }
                GetItemPurchasingParameters =
                    fun itemId locationId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let itemKey = ItemId.value itemId
                            let! (mdItem: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap itemKey |> TaskResult.ofResult
                            do! ensureLocationInMd snap (LocationId.value locationId) |> TaskResult.ofResult
                            let! (opItem: RawSupplyItemOpParams) = requireOpItem itemKey |> TaskResult.ofResult

                            return
                                Some
                                    {
                                        MOQ = opItem.Moq
                                        PackagingMultiple = opItem.PackagingMultiple
                                        PurchasingLeadTimeDays = opItem.PurchasingLeadTimeDays
                                        InboundTransitLeadTimeDays = opItem.InboundTransitLeadTimeDays
                                        QualityInspectionBufferDays = opItem.QualityInspectionBufferDays
                                        GracePeriodDays = opItem.GracePeriodDays
                                        UnitStandardCost = mdItem.StandardCogs
                                    }
                        }
                GetCandidateSuppliers =
                    fun itemId locationId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let itemKey = ItemId.value itemId
                            let! (_: Medhavi.Contracts.SemanticModel.Item) = ensureItemInMd snap itemKey |> TaskResult.ofResult
                            do! ensureLocationInMd snap (LocationId.value locationId) |> TaskResult.ofResult

                            let! (candidates: SupplierCandidateFact list) =
                                opParams.Suppliers
                                |> List.filter(fun s -> List.contains itemKey s.Items)
                                |> List.fold
                                    (fun accRes s ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match ensureSupplierInMd snap s.SupplierId with
                                            | Error e -> Error e
                                            | Ok() ->
                                                match SupplierId.create s.SupplierId with
                                                | Error e ->
                                                    Error(
                                                        ApplicationError.Infrastructure(
                                                            InfrastructureError.Serialization
                                                                $"SupplyOperationalParameters invalid SupplierId '{s.SupplierId}': {e}"
                                                        )
                                                    )
                                                | Ok supId ->
                                                    Ok(
                                                        {
                                                            SupplierId = supId
                                                            IsApproved = s.IsApproved
                                                            IsCompliant = s.IsCompliant
                                                            AvailableCapacity = s.AvailableCapacity
                                                            PurchasingLeadTimeDays = s.PurchasingLeadTimeDays
                                                            InboundTransitLeadTimeDays = s.InboundTransitLeadTimeDays
                                                        }
                                                        :: acc
                                                    ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return candidates
                        }
                GetActiveDisruptionSignals =
                    fun _ _ ->
                        unratifiedPort
                            "GetActiveDisruptionSignals"
                            "SenseSupplyChanges CA-S-009 active disruption read model"
                GetFutureNetGaps =
                    fun _ _ _ _ -> unratifiedPort "GetFutureNetGaps" "S36 GetItemLocationInventory (on-hand/in-transit)"
                GetPlannedProductionRequirements =
                    fun _ _ ->
                        unratifiedPort
                            "GetPlannedProductionRequirements"
                            "PlanSupply CA-S-002 planned order release read model"
                GetResourceAvailabilityFacts =
                    fun _ _ ->
                        unratifiedPort "GetResourceAvailabilityFacts" "O2 MasterData / maintenance window read model"
                GetChangeoverMatrix =
                    fun resourceId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let resKey = PhysicalResourceId.value resourceId
                            do! ensureResourceInMd snap resKey |> TaskResult.ofResult
                            let! (opRes: RawSupplyResourceOpParams) = requireOpResource resKey |> TaskResult.ofResult

                            return
                                {
                                    Matrix = Map.empty
                                    DefaultChangeoverHours = opRes.DefaultChangeoverHours
                                }
                        }
                GetActiveSchedulesForScope =
                    fun _ _ ->
                        unratifiedPort
                            "GetActiveSchedulesForScope"
                            "ScheduleProduction CA-S-007 active schedule read model"
                GetPriorActiveScheduleFact =
                    fun resourceId periodId scheduleType ->
                        taskResult {
                            let! (allSchedules:
                                ScheduleProduction.ProductionSchedule.Model.ProductionScheduleAggregate list) =
                                schedRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let matching =
                                allSchedules
                                |> List.filter(fun s ->
                                    s.ResourceId = resourceId
                                    && s.PlanningPeriodId = periodId
                                    && s.ScheduleType = scheduleType
                                    && s.LifecycleState =
                                        ScheduleProduction.ProductionSchedule.Model
                                            .ProductionScheduleLifecycleState.Active)

                            match matching with
                            | [] -> return None
                            | [ single ] ->
                                return
                                    Some(ScheduleProduction.ProductionSchedule.Projection.toActiveScheduleFact single)
                            | _ ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.conflict
                                                $"Multiple Active schedules exist for Resource='{PhysicalResourceId.value resourceId}', Period='{PlanningPeriodId.value periodId}', Type='{scheduleType}'."
                                        )
                                    )
                        }
                DistributionRequirementExists =
                    fun _ ->
                        unratifiedPort "DistributionRequirementExists" "O2/PlanSupply transfer requirement read model"
                GetTransferRequirement =
                    fun _ ->
                        unratifiedPort "GetTransferRequirement" "PlanSupply CA-S-002 transfer requirement read model"
                GetCandidateTransportationLanes =
                    fun itemId destinationLocation ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                            let! (_: Medhavi.Contracts.SemanticModel.Item) =
                                ensureItemInMd snap (ItemId.value itemId) |> TaskResult.ofResult

                            let destKey = LocationId.value destinationLocation
                            do! ensureLocationInMd snap destKey |> TaskResult.ofResult

                            let! (lanes: CandidateLaneFact list) =
                                snap.Catalog.TransportationLanes
                                |> List.filter(fun l -> l.State = "Active" && l.DestinationLocationId = destKey)
                                |> List.fold
                                    (fun accRes ln ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match Map.tryFind ln.Id opParams.Lanes with
                                            | None ->
                                                Error(
                                                    ApplicationError.Domain(
                                                        DomainError.notFound(
                                                            "SupplyOperationalParameters.Lane",
                                                            ln.Id
                                                        )
                                                    )
                                                )
                                            | Some opLane ->
                                                match
                                                    TransportationLaneId.create ln.Id,
                                                    LocationId.create ln.OriginLocationId,
                                                    LocationId.create ln.DestinationLocationId
                                                with
                                                | Ok laneId, Ok srcLoc, Ok dstLoc ->
                                                    Ok(
                                                        {
                                                            LaneId = laneId
                                                            SourceLocation = srcLoc
                                                            DestinationLocation = dstLoc
                                                            TransitTimeHours = opLane.TransitTimeHours
                                                            DailyCapacity = opLane.DailyCapacity
                                                            AllocatedCapacity = opLane.AllocatedCapacity
                                                        }
                                                        :: acc
                                                    )
                                                | Error e, _, _
                                                | _, Error e, _
                                                | _, _, Error e ->
                                                    Error(
                                                        ApplicationError.Infrastructure(
                                                            InfrastructureError.Serialization
                                                                $"BN-M-001 invalid lane '{ln.Id}': {e}"
                                                        )
                                                    ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return lanes
                        }
                GetSourceInventoryPositions =
                    fun itemId sourceLocations ->
                        taskResult {
                            let! (posResults:
                                Result<
                                    LocationId *
                                    ManageInventory.InventoryPosition.Model.InventoryPositionAssessment option,
                                    ApplicationError
                                 > array) =
                                sourceLocations
                                |> List.distinct
                                |> List.map(fun loc ->
                                    task {
                                        let id = ItemLocationId.ofItemAndLocation itemId loc

                                        match! invPosRepo.Get id with
                                        | Error repoErr ->
                                            return
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Database
                                                            $"InventoryPosition.Get('{ItemLocationId.value id}'): %A{repoErr}"
                                                    )
                                                )
                                        | Ok posOpt -> return Ok(loc, posOpt)
                                    })
                                |> Task.WhenAll
                                |> TaskResult.ofTaskValue

                            let! (entries: (LocationId * decimal) list) =
                                posResults
                                |> Array.fold
                                    (fun accRes itemRes ->
                                        match accRes, itemRes with
                                        | Error e, _ -> Error e
                                        | Ok _, Error e -> Error e
                                        | Ok acc, Ok(_, None) -> Ok acc
                                        | Ok acc, Ok(loc, Some pos) ->
                                            Ok((loc, Quantity.value pos.AvailableQuantity) :: acc))
                                    (Ok [])
                                |> TaskResult.ofResult

                            return entries |> Map.ofList
                        }
                GetDockCapacity =
                    fun locationId _asOf ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let locKey = LocationId.value locationId
                            do! ensureLocationInMd snap locKey |> TaskResult.ofResult
                            let! (opLoc: RawSupplyLocationOpParams) = requireOpLocation locKey |> TaskResult.ofResult

                            return
                                Some
                                    {
                                        Location = locationId
                                        CapacityUnits = opLoc.DefaultDockCapacityUnits
                                        AllocatedUnits = opLoc.AllocatedDockUnits
                                    }
                        }
                IsSupplyPlanPublished =
                    fun scopeId ->
                        taskResult {
                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allPlans
                                |> List.exists(fun p ->
                                    p.PlanningScopeId = scopeId
                                    && p.Versions
                                       |> List.exists(fun v ->
                                           v.State = PlanSupply.SupplyPlan.Model.VersionState.Published))
                        }
                GetActiveDistributionRecommendationsForScope =
                    fun _ ->
                        unratifiedPort
                            "GetActiveDistributionRecommendationsForScope"
                            "ManageDistribution CA-S-008 recommendation read model"
                GetBaselineSupplyFact =
                    fun _ -> unratifiedPort "GetBaselineSupplyFact" "Supply baseline commitment read model"
                GetCorroboratingSignalsCount =
                    fun entityId window excludeSourceId ->
                        taskResult {
                            let! (cutoff: Timestamp) =
                                (Timestamp.value(Timestamp.now())).Subtract window
                                |> Timestamp.create
                                |> Result.mapError(fun e ->
                                    ApplicationError.Validation [ ("CorroborationWindow", $"{e}") ])
                                |> TaskResult.ofResult

                            let! (allAssessments:
                                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate list) =
                                senseRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            // BR-S-171 / PO-S-100: count distinct independent sources excluding the incoming signal's SourceId.
                            return
                                allAssessments
                                |> List.filter(fun a ->
                                    a.MonitoredEntityId = entityId
                                    && a.LifecycleState
                                       <> SenseSupplyChanges.SupplyChangeAssessment
                                           .Model.SupplyChangeLifecycleState.Archived
                                    && a.SignalSummary.SourceId <> excludeSourceId
                                    && a.DetectionTime >= cutoff)
                                |> List.map(fun a -> a.SignalSummary.SourceId)
                                |> List.distinct
                                |> List.length
                        }
                GetScopePrerequisites =
                    fun _ _ _ ->
                        unratifiedPort
                            "GetScopePrerequisites"
                            "BR-S-260: EvaluationPeriod completion calendar required (O2 Batch 6)"
                GetDimensionalOutcomesForScope =
                    fun _ _ _ ->
                        unratifiedPort
                            "GetDimensionalOutcomesForScope"
                            "EvaluateSupplyQuality CA-S-010 dimensional metrics read model"
                GetQualityEvaluationContext =
                    fun _ _ ->
                        unratifiedPort
                            "GetQualityEvaluationContext"
                            "EvaluateSupplyQuality CA-S-010 context annotations (no owning aggregate)"
                GetScopeExceptionPrerequisites =
                    fun _ ->
                        unratifiedPort
                            "GetScopeExceptionPrerequisites"
                            "BR-S-271: SE-S-090 lacks PlanningScopeId for scoped prerequisite check"
                GetSupplyChangeEvidence =
                    fun _ -> unratifiedPort "GetSupplyChangeEvidence" "SenseSupplyChanges CA-S-009 evidence read model"
                GetQualityEvidence =
                    fun _ -> unratifiedPort "GetQualityEvidence" "EvaluateSupplyQuality CA-S-010 evidence read model"
                GetOperationalEvidence =
                    fun _ ->
                        unratifiedPort
                            "GetOperationalEvidence"
                            "ManageInventory/ManageCapacity/Supplier operational evidence read model"
                GetActiveExceptionsForScope =
                    fun scopeId ->
                        taskResult {
                            let! (allExceptions:
                                DetectSupplyExceptions.SupplyExceptionAssessment.Model.SupplyExceptionAssessment list) =
                                excRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allExceptions
                                |> List.filter(fun e ->
                                    e.PlanningScopeId = scopeId
                                    && (e.LifecycleState =
                                            DetectSupplyExceptions.SupplyExceptionAssessment
                                                .Model.SupplyExceptionLifecycleState.Detected
                                        || e.LifecycleState =
                                            DetectSupplyExceptions.SupplyExceptionAssessment
                                                .Model.SupplyExceptionLifecycleState.Confirmed))
                                |> List.map(fun e ->
                                    let entityType, entityId =
                                        DetectSupplyExceptions.SupplyExceptionAssessment
                                            .Model.ExceptionScope.entityTypeAndId
                                            e.ExceptionScope

                                    {
                                        ExceptionId = SupplyExceptionId.value e.Id
                                        GovernedPolicyReference = e.GovernedPolicyReference
                                        ViolatedRuleId = e.ViolatedRuleId
                                        ExceptionType = string e.ExceptionType
                                        ScopeEntityType = entityType
                                        ScopeEntityId = entityId
                                        LifecycleState = string e.LifecycleState
                                        BusinessImpact = string e.CurrentSeverity.BusinessImpact
                                        Urgency = string e.CurrentSeverity.Urgency
                                    })
                        }
            }

        let decodeTraces (envs: Envelope list) : Result<DecisionTrace list, ApplicationError> =
            envs
            |> List.fold
                (fun accRes env ->
                    match accRes with
                    | Error e -> Error e
                    | Ok acc ->
                        match Envelope.tryGetMetadata "decisionTrace" env with
                        | None -> Ok acc
                        | Some json ->
                            match traceCodec.Decode json with
                            | Ok trace -> Ok(trace :: acc)
                            | Error decodeErr ->
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"decisionTrace decode failed for event '{env.EventId}': {decodeErr}"
                                    )
                                ))
                (Ok [])
            |> Result.map List.rev

        let readAllSupplyTraces () : TaskResult<Envelope list * DecisionTrace list, ApplicationError> =
            taskResult {
                let! envelopes =
                    platform.EventTransport.ReadAll None None CancellationToken.None
                    |> TaskResult.mapError ApplicationError.Infrastructure

                let envs = envelopes |> List.map(fun ee -> ee.Envelope)
                let! (traces: DecisionTrace list) = decodeTraces envs |> TaskResult.ofResult
                return (envs, traces)
            }

        let explainPorts: ExplainSupplyDecisions.ExplainSupplyPorts =
            {
                GetDecisionTraces =
                    fun _artifactType artifactId ->
                        readAllSupplyTraces()
                        |> TaskResult.bind(fun (envs, _) ->
                            envs
                            |> List.filter(fun env -> env.AggregateId = artifactId)
                            |> decodeTraces
                            |> TaskResult.ofResult)
                GetSourceArtifactRefs =
                    fun artifactType artifactId ->
                        readAllSupplyTraces()
                        |> TaskResult.map(fun (envs, _) ->
                            envs
                            |> List.filter(fun env -> env.AggregateId = artifactId)
                            |> List.map(fun env ->
                                ({
                                    ArtifactType = artifactType
                                    ArtifactId = env.AggregateId
                                    Version = max 1L env.OccurrenceNumber
                                    Properties =
                                        [ "EventType", env.EventType; "AggregateType", env.AggregateType ]
                                        |> Map.ofList
                                }
                                : ExplainSupplyDecisions.SupplyExplanation.Model.ExplanationSourceArtifactRef)))
                GetCausalChain =
                    fun decisionIds ->
                        let idSet = Set.ofList decisionIds

                        readAllSupplyTraces()
                        |> TaskResult.map(fun (_, allTraces) ->
                            allTraces |> List.filter(fun t -> Set.contains t.DecisionId idSet))
            }

        // 1. Understand Supply (CA-S-001; recRepo hoisted above ports for BN-C-001 local fact hydration)
        let recCodec = Medhavi.Foundation.Codec.json<UnderstandSupply.SupplyDataRecord.Model.RecordEvent>

        let recDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyDataRecord"
                UnderstandSupply.SupplyDataRecord.ACL.toArsEventId
                (recCodec.Encode >> Result.mapError string)
                traceCodec

        let recProj = ModuleRuntime.createProjectionFactory runtime recCodec

        let undCodec =
            Medhavi.Foundation.Codec.json<UnderstandSupply.SupplyUnderstanding.Model.SupplyUnderstandingEvent>

        let undDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyUnderstanding"
                UnderstandSupply.SupplyUnderstanding.ACL.toArsEventId
                (undCodec.Encode >> Result.mapError string)
                traceCodec

        let undProj = ModuleRuntime.createProjectionFactory runtime undCodec

        let! (understandCtx: UnderstandSupply.Context) =
            UnderstandSupply.Context.create
                recRepo
                recDeps
                recProj
                UnderstandSupply.SupplyDataRecord.Policies.SupplyDataAcceptancePolicy.defaultPolicy
                undRepo
                undDeps
                undProj
                UnderstandSupply.SupplyUnderstanding.Policies.MaterialityPolicy.defaultPolicy
                UnderstandSupply.SupplyUnderstanding.Policies.CadencePolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "UnderstandSupply")

        runtime.RegisterStop(fun _ -> task { understandCtx.Dispose() })

        // 2. Plan Supply (CA-S-002; planRepo hoisted above ports for IsSupplyPlanPublished local read model)
        let planCodec = Medhavi.Foundation.Codec.json<PlanSupply.SupplyPlan.Model.SupplyPlanEvent>

        let planDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyPlan"
                PlanSupply.SupplyPlan.ACL.toArsEventId
                (planCodec.Encode >> Result.mapError string)
                traceCodec

        let planProj = ModuleRuntime.createProjectionFactory runtime planCodec

        let! (planCtx: PlanSupply.Context) =
            PlanSupply.Context.create
                planRepo
                planDeps
                planProj
                PlanSupply.SupplyPlan.Policies.ConstraintRelaxationPolicy.defaultPolicy
                PlanSupply.SupplyPlan.Policies.SupplyPlanAcceptancePolicy.defaultPolicy
                PlanSupply.SupplyPlan.Policies.SupplyPlanPublicationCadencePolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
                config.DefaultHorizonId
            |> TaskResult.mapError(mapAppStartup "PlanSupply")

        runtime.RegisterStop(fun _ -> task { planCtx.Dispose() })

        // 3. Manage Inventory (CA-S-003; invPosRepo hoisted above ports for GetSourceInventoryPositions local read model)
        let invPosCodec = Medhavi.Foundation.Codec.json<ManageInventory.InventoryPosition.Model.InventoryPositionEvent>

        let invPosToArsId =
            function
            | ManageInventory.InventoryPosition.Model.InventoryPositionAssessmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.inventoryPositionAssessmentChanged.Id

        let invPosDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "InventoryPosition"
                invPosToArsId
                (invPosCodec.Encode >> Result.mapError string)
                traceCodec

        let invPosProj = ModuleRuntime.createProjectionFactory runtime invPosCodec

        let invPolRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryPolicy.Model.InventoryPolicyAssignment,
                ItemLocationId,
                ManageInventory.InventoryPolicy.Model.InventoryPolicyEvent
             >
                runtime

        let invPolCodec = Medhavi.Foundation.Codec.json<ManageInventory.InventoryPolicy.Model.InventoryPolicyEvent>

        let invPolToArsId =
            function
            | ManageInventory.InventoryPolicy.Model.InventoryPolicyAssignmentUpdated _ ->
                ArsIdentifiers.EnterpriseEvents.inventoryPolicyAssignmentUpdated.Id

        let invPolDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "InventoryPolicy"
                invPolToArsId
                (invPolCodec.Encode >> Result.mapError string)
                traceCodec

        let invPolProj = ModuleRuntime.createProjectionFactory runtime invPolCodec

        let invHealthRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryHealth.Model.InventoryHealthAssessment,
                InventoryHealthAssessmentId,
                ManageInventory.InventoryHealth.Model.InventoryHealthEvent
             >
                runtime

        let invHealthCodec = Medhavi.Foundation.Codec.json<ManageInventory.InventoryHealth.Model.InventoryHealthEvent>

        let invHealthToArsId =
            function
            | ManageInventory.InventoryHealth.Model.InventoryHealthAssessmentPublished _ ->
                ArsIdentifiers.EnterpriseEvents.inventoryHealthAssessmentPublished.Id

        let invHealthDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "InventoryHealth"
                invHealthToArsId
                (invHealthCodec.Encode >> Result.mapError string)
                traceCodec

        let invHealthProj = ModuleRuntime.createProjectionFactory runtime invHealthCodec

        let! (inventoryCtx: ManageInventory.Context) =
            ManageInventory.Context.create
                invPosRepo
                invPosDeps
                invPosProj
                invPolRepo
                invPolDeps
                invPolProj
                invHealthRepo
                invHealthDeps
                invHealthProj
                ManageInventory.InventoryPolicy.Policies.InventoryPolicyGovernancePolicy.defaultPolicy
                ManageInventory.InventoryHealth.Policies.InventoryHealthAssessmentPolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
                config.DefaultPeriodId
                config.DefaultLocationId
            |> TaskResult.mapError(mapAppStartup "ManageInventory")

        runtime.RegisterStop(fun _ -> task { inventoryCtx.Dispose() })

        // 4. Manage Capacity (CA-S-004)
        let capPosRepo =
            ModuleRuntime.createRepo<
                ManageCapacity.CapacityPosition.Model.CapacityPositionAssessment,
                PhysicalResourceId,
                ManageCapacity.CapacityPosition.Model.CapacityPositionEvent
             >
                runtime

        let capPosCodec = Medhavi.Foundation.Codec.json<ManageCapacity.CapacityPosition.Model.CapacityPositionEvent>

        let capPosToArsId =
            function
            | ManageCapacity.CapacityPosition.Model.CapacityPositionAssessmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.capacityPositionAssessmentChanged.Id

        let capPosDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "CapacityPosition"
                capPosToArsId
                (capPosCodec.Encode >> Result.mapError string)
                traceCodec

        let capPosProj = ModuleRuntime.createProjectionFactory runtime capPosCodec

        let capHealthRepo =
            ModuleRuntime.createRepo<
                ManageCapacity.CapacityHealth.Model.CapacityHealthAssessment,
                CapacityHealthAssessmentId,
                ManageCapacity.CapacityHealth.Model.CapacityHealthEvent
             >
                runtime

        let capHealthCodec = Medhavi.Foundation.Codec.json<ManageCapacity.CapacityHealth.Model.CapacityHealthEvent>

        let capHealthToArsId =
            function
            | ManageCapacity.CapacityHealth.Model.CapacityHealthAssessmentPublished _ ->
                ArsIdentifiers.EnterpriseEvents.capacityHealthAssessmentPublished.Id

        let capHealthDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "CapacityHealth"
                capHealthToArsId
                (capHealthCodec.Encode >> Result.mapError string)
                traceCodec

        let capHealthProj = ModuleRuntime.createProjectionFactory runtime capHealthCodec

        let! (capacityCtx: ManageCapacity.Context) =
            ManageCapacity.Context.create
                capPosRepo
                capPosDeps
                capPosProj
                capHealthRepo
                capHealthDeps
                capHealthProj
                ManageCapacity.CapacityPosition.Policies.defaultPolicy
                ManageCapacity.CapacityHealth.Policies.defaultPolicy
                knowledge
                ports
                config.DefaultResourceId
                config.DefaultPlanningScopeId
                config.DefaultPeriodId
            |> TaskResult.mapError(mapAppStartup "ManageCapacity")

        runtime.RegisterStop(fun _ -> task { capacityCtx.Dispose() })

        // 5. Collaborate with Suppliers (CA-S-005; supCommitRepo hoisted above ports for GetSupplierPortfolio local read model)
        let supCommitCodec =
            Medhavi.Foundation.Codec.json<CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentEvent>

        let supCommitToArsId =
            function
            | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.supplierCommitmentChanged.Id

        let supCommitDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplierCommitment"
                supCommitToArsId
                (supCommitCodec.Encode >> Result.mapError string)
                traceCodec

        let supCommitProj = ModuleRuntime.createProjectionFactory runtime supCommitCodec

        let supAssessRepo =
            ModuleRuntime.createRepo<
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessment,
                SupplierId,
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentEvent
             >
                runtime

        let supAssessCodec =
            Medhavi.Foundation.Codec.json<
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentEvent
             >

        let supAssessToArsId =
            function
            | CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.supplierCommitmentAssessmentChanged.Id

        let supAssessDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplierCommitmentAssessment"
                supAssessToArsId
                (supAssessCodec.Encode >> Result.mapError string)
                traceCodec

        let supAssessProj = ModuleRuntime.createProjectionFactory runtime supAssessCodec

        let supHealthRepo =
            ModuleRuntime.createRepo<
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessment,
                SupplierCollaborationHealthAssessmentId,
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthEvent
             >
                runtime

        let supHealthCodec =
            Medhavi.Foundation.Codec.json<
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthEvent
             >

        let supHealthToArsId =
            function
            | CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessmentPublished _ ->
                ArsIdentifiers.EnterpriseEvents.supplierCollaborationHealthAssessmentPublished.Id

        let supHealthDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplierCollaborationHealth"
                supHealthToArsId
                (supHealthCodec.Encode >> Result.mapError string)
                traceCodec

        let supHealthProj = ModuleRuntime.createProjectionFactory runtime supHealthCodec

        let! (supplierCtx: CollaborateWithSuppliers.Context) =
            CollaborateWithSuppliers.Context.create
                supCommitRepo
                supCommitDeps
                supCommitProj
                supAssessRepo
                supAssessDeps
                supAssessProj
                supHealthRepo
                supHealthDeps
                supHealthProj
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Policies.defaultPolicy
                CollaborateWithSuppliers.SupplierCollaborationHealth.Policies.defaultPolicy
                knowledge
                ports
                config.DefaultSupplierId
                config.DefaultItemId
                config.DefaultPlanningScopeId
                config.DefaultPeriodId
            |> TaskResult.mapError(mapAppStartup "CollaborateWithSuppliers")

        runtime.RegisterStop(fun _ -> task { supplierCtx.Dispose() })

        // 6. Procure Materials (CA-S-006) — uses ACL.toArsEventId directly (no inline aliasing lambdas)
        let procRecRepo =
            ModuleRuntime.createRepo<
                ProcureMaterials.ProcurementRecommendation.Model.ProcurementRecommendation,
                ProcurementRequirementId,
                ProcureMaterials.ProcurementRecommendation.Model.ProcurementRecommendationEvent
             >
                runtime

        let procRecCodec =
            Medhavi.Foundation.Codec.json<
                ProcureMaterials.ProcurementRecommendation.Model.ProcurementRecommendationEvent
             >

        let procRecDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ProcurementRecommendation"
                ProcureMaterials.ProcurementRecommendation.ACL.toArsEventId
                (procRecCodec.Encode >> Result.mapError string)
                traceCodec

        let procRecProj = ModuleRuntime.createProjectionFactory runtime procRecCodec

        let procPlanRepo =
            ModuleRuntime.createRepo<
                ProcureMaterials.ProcurementPlan.Model.ProcurementPlan,
                ProcurementPlanId,
                ProcureMaterials.ProcurementPlan.Model.ProcurementPlanEvent
             >
                runtime

        let procPlanCodec = Medhavi.Foundation.Codec.json<ProcureMaterials.ProcurementPlan.Model.ProcurementPlanEvent>

        let procPlanDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ProcurementPlan"
                ProcureMaterials.ProcurementPlan.ACL.toArsEventId
                (procPlanCodec.Encode >> Result.mapError string)
                traceCodec

        let procPlanProj = ModuleRuntime.createProjectionFactory runtime procPlanCodec

        let! (procureCtx: ProcureMaterials.Context) =
            ProcureMaterials.Context.create
                procRecRepo
                procRecDeps
                procRecProj
                procPlanRepo
                procPlanDeps
                procPlanProj
                ProcureMaterials.ProcurementRecommendation.Policies.defaultConfig
                ProcureMaterials.ProcurementPlan.Policies.defaultConfig
                knowledge
                ports
                config.DefaultProcurementReqId
                config.DefaultProcurementPlanId
                config.DefaultItemId
                config.DefaultLocationId
                config.DefaultPlanningScopeId
                defaultCycleId
                defaultAuthority
            |> TaskResult.mapError(mapAppStartup "ProcureMaterials")

        runtime.RegisterStop(fun _ -> task { procureCtx.Dispose() })

        // 7. Schedule Production (CA-S-007; schedRepo hoisted above ports for GetPriorActiveScheduleFact local read model)
        let schedCodec =
            Medhavi.Foundation.Codec.json<ScheduleProduction.ProductionSchedule.Model.ProductionScheduleEvent>

        let schedDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ProductionSchedule"
                ScheduleProduction.ProductionSchedule.ACL.toArsEventId
                (schedCodec.Encode >> Result.mapError string)
                traceCodec

        let schedProj = ModuleRuntime.createProjectionFactory runtime schedCodec

        let pubSchedRepo =
            ModuleRuntime.createRepo<
                ScheduleProduction.PublishedProductionSchedule.Model.PublishedProductionScheduleAggregate,
                string,
                ScheduleProduction.PublishedProductionSchedule.Model.PublishedProductionScheduleEvent
             >
                runtime

        let pubSchedCodec =
            Medhavi.Foundation.Codec.json<
                ScheduleProduction.PublishedProductionSchedule.Model.PublishedProductionScheduleEvent
             >

        let pubSchedDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PublishedProductionSchedule"
                ScheduleProduction.PublishedProductionSchedule.ACL.toArsEventId
                (pubSchedCodec.Encode >> Result.mapError string)
                traceCodec

        let pubSchedProj = ModuleRuntime.createProjectionFactory runtime pubSchedCodec

        let! (scheduleCtx: ScheduleProduction.Context) =
            ScheduleProduction.Context.create
                schedRepo
                schedDeps
                schedProj
                pubSchedRepo
                pubSchedDeps
                pubSchedProj
                knowledge
                ports
                config.DefaultResourceId
                config.DefaultPeriodId
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "ScheduleProduction")

        runtime.RegisterStop(fun _ -> task { scheduleCtx.Dispose() })

        // 8. Manage Distribution (CA-S-008)
        let distRecRepo =
            ModuleRuntime.createRepo<
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationAggregate,
                DistributionRequirementId,
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationEvent
             >
                runtime

        let distRecCodec =
            Medhavi.Foundation.Codec.json<
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationEvent
             >

        let distRecDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DistributionRecommendation"
                ManageDistribution.DistributionRecommendation.ACL.toArsEventId
                (distRecCodec.Encode >> Result.mapError string)
                traceCodec

        let distRecProj = ModuleRuntime.createProjectionFactory runtime distRecCodec

        let distPlanRepo =
            ModuleRuntime.createRepo<
                ManageDistribution.DistributionPlan.Model.DistributionPlanAggregate,
                DistributionPlanId,
                ManageDistribution.DistributionPlan.Model.DistributionPlanEvent
             >
                runtime

        let distPlanCodec =
            Medhavi.Foundation.Codec.json<ManageDistribution.DistributionPlan.Model.DistributionPlanEvent>

        let distPlanDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DistributionPlan"
                ManageDistribution.DistributionPlan.ACL.toArsEventId
                (distPlanCodec.Encode >> Result.mapError string)
                traceCodec

        let distPlanProj = ModuleRuntime.createProjectionFactory runtime distPlanCodec

        let! (distributionCtx: ManageDistribution.Context) =
            ManageDistribution.Context.create
                distRecRepo
                distRecDeps
                distRecProj
                ManageDistribution.DistributionRecommendation.Policies.defaultDistributionPolicy
                distPlanRepo
                distPlanDeps
                distPlanProj
                ManageDistribution.DistributionPlan.Policies.defaultDistributionPlanPublicationPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
                defaultCycleId
            |> TaskResult.mapError(mapAppStartup "ManageDistribution")

        runtime.RegisterStop(fun _ -> task { distributionCtx.Dispose() })

        // 9. Sense Supply Changes (CA-S-009; senseRepo hoisted above ports for GetCorroboratingSignalsCount local read model)
        let senseCodec =
            Medhavi.Foundation.Codec.json<SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeEvent>

        let senseDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyChangeAssessment"
                SenseSupplyChanges.SupplyChangeAssessment.ACL.toArsEventId
                (senseCodec.Encode >> Result.mapError string)
                traceCodec

        let senseProj = ModuleRuntime.createProjectionFactory runtime senseCodec

        let! (senseCtx: SenseSupplyChanges.Context) =
            SenseSupplyChanges.Context.create
                senseRepo
                senseDeps
                senseProj
                SenseSupplyChanges.SupplyChangeAssessment.Policies.defaultPolicy
                knowledge
                ports
            |> TaskResult.mapError(mapAppStartup "SenseSupplyChanges")

        runtime.RegisterStop(fun _ -> task { senseCtx.Dispose() })

        // 10. Evaluate Supply Quality (CA-S-010)
        let qualRepo =
            ModuleRuntime.createRepo<
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessment,
                SupplyQualityAssessmentId,
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentEvent
             >
                runtime

        let qualCodec =
            Medhavi.Foundation.Codec.json<
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentEvent
             >

        let qualDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyQualityAssessment"
                EvaluateSupplyQuality.SupplyQualityAssessment.ACL.toArsEventId
                (qualCodec.Encode >> Result.mapError string)
                traceCodec

        let qualProj = ModuleRuntime.createProjectionFactory runtime qualCodec

        let! (qualityCtx: EvaluateSupplyQuality.Context) =
            EvaluateSupplyQuality.Context.create
                qualRepo
                qualDeps
                qualProj
                EvaluateSupplyQuality.SupplyQualityAssessment.Policies.defaultPolicy
                knowledge
                ports
            |> TaskResult.mapError(mapAppStartup "EvaluateSupplyQuality")

        runtime.RegisterStop(fun _ -> task { qualityCtx.Dispose() })

        // 11. Detect Supply Exceptions (CA-S-011; excRepo hoisted above ports for GetActiveExceptionsForScope local read model)
        let excCodec =
            Medhavi.Foundation.Codec.json<DetectSupplyExceptions.SupplyExceptionAssessment.Model.SupplyExceptionEvent>

        let excDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyExceptionAssessment"
                DetectSupplyExceptions.SupplyExceptionAssessment.ACL.toArsEventId
                (excCodec.Encode >> Result.mapError string)
                traceCodec

        let excProj = ModuleRuntime.createProjectionFactory runtime excCodec

        let! (exceptionCtx: DetectSupplyExceptions.Context) =
            DetectSupplyExceptions.Context.create
                excRepo
                excDeps
                excProj
                DetectSupplyExceptions.SupplyExceptionAssessment.Policies.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "DetectSupplyExceptions")

        runtime.RegisterStop(fun _ -> task { exceptionCtx.Dispose() })

        // 12. Explain Supply Decisions (CA-S-012) — BN-S-110 notification node publishes via EventTransport with explicit error propagation.
        let explRepo =
            ModuleRuntime.createRepo<
                ExplainSupplyDecisions.SupplyExplanation.Model.SupplyExplanation,
                SupplyExplanationId,
                ExplainSupplyDecisions.SupplyExplanation.Model.SupplyExplanationEvent
             >
                runtime

        let explCodec =
            Medhavi.Foundation.Codec.json<ExplainSupplyDecisions.SupplyExplanation.Model.SupplyExplanationEvent>

        let explDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyExplanation"
                ExplainSupplyDecisions.SupplyExplanation.ACL.toArsEventId
                (explCodec.Encode >> Result.mapError string)
                traceCodec

        let explProj = ModuleRuntime.createProjectionFactory runtime explCodec
        let notifCodec = Medhavi.Foundation.Codec.json<SupplyExplanationNotification>

        let dispatchNotification (notif: SupplyExplanationNotification) : TaskResult<unit, ApplicationError> =
            task {
                match notifCodec.Encode notif with
                | Ok json ->
                    let envelope =
                        Envelope.Create(
                            eventType = ArsIdentifiers.BusinessNotifications.supplyExplanationRecorded.Id,
                            domainCode = "S",
                            aggregateType = "SupplyExplanationNotification",
                            aggregateId = notif.ExplanationId,
                            occurrenceNumber = 1L,
                            capabilityId = ArsIdentifiers.Capabilities.explainSupply.Id,
                            dataJson = json
                        )

                    return!
                        platform.EventTransport.Publish
                            $"category-{ArsIdentifiers.BusinessNotifications.supplyExplanationRecorded.Id}"
                            [ envelope ]
                            ExpectedRevision.Any
                            CancellationToken.None
                        |> TaskResult.mapError ApplicationError.Infrastructure
                        |> TaskResult.map ignore
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"BN-S-110:{notif.ExplanationId}: {err}"
                            )
                        )
            }

        let! (explainCtx: ExplainSupplyDecisions.Context) =
            ExplainSupplyDecisions.Context.create
                explRepo
                explDeps
                knowledge
                explProj
                ExplainSupplyDecisions.SupplyExplanation.Policies.defaultExplanationPolicy
                explainPorts
                dispatchNotification
            |> TaskResult.mapError(mapAppStartup "ExplainSupplyDecisions")

        runtime.RegisterStop(fun _ -> task { explainCtx.Dispose() })

        // 13. Learn From Supply (CA-S-013) — uses ACL.toArsEventId directly (no inline aliasing lambda)
        let learnRepo =
            ModuleRuntime.createRepo<
                LearnFromSupply.SupplyLearning.Model.SupplyLearning,
                SupplyLearningId,
                LearnFromSupply.SupplyLearning.Model.SupplyLearningEvent
             >
                runtime

        let learnCodec = Medhavi.Foundation.Codec.json<LearnFromSupply.SupplyLearning.Model.SupplyLearningEvent>

        let learnDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyLearning"
                LearnFromSupply.SupplyLearning.ACL.toArsEventId
                (learnCodec.Encode >> Result.mapError string)
                traceCodec

        let learnProj = ModuleRuntime.createProjectionFactory runtime learnCodec

        let! (learnCtx: LearnFromSupply.Context) =
            LearnFromSupply.Context.create
                learnRepo
                learnDeps
                knowledge
                learnProj
                LearnFromSupply.SupplyLearning.Policies.defaultLearningPolicy
            |> TaskResult.mapError(mapAppStartup "LearnFromSupply")

        runtime.RegisterStop(fun _ -> task { learnCtx.Dispose() })

        let api: SupplyModuleApi =
            {
                UnderstandSupplyApi = understandCtx.Commands.Understanding
                SupplyDataRecordApi = understandCtx.Commands.Records
                SupplyUnderstandingQueries = adaptQuery PlanningScopeId.create understandCtx.UnderstandingQueries
                SupplyDataRecordQueries = adaptQuery SupplyDataRecordId.create understandCtx.RecordQueries
                SupplyPlanApi = planCtx.Commands.Plan
                SupplyPlanQueries = adaptQuery SupplyPlanId.create planCtx.PlanQueries
                ManageInventoryApis = inventoryCtx.Commands
                InventoryPositionQueries = adaptQuery ItemLocationId.create inventoryCtx.PositionQueries
                InventoryPolicyQueries = adaptQuery ItemLocationId.create inventoryCtx.PolicyQueries
                InventoryHealthQueries = adaptQuery InventoryHealthAssessmentId.create inventoryCtx.HealthQueries
                ManageCapacityApis = capacityCtx.Commands
                CapacityPositionQueries = adaptQuery PhysicalResourceId.create capacityCtx.PositionQueries
                CapacityHealthQueries = adaptQuery CapacityHealthAssessmentId.create capacityCtx.HealthQueries
                CollaborateWithSuppliersApis = supplierCtx.Commands
                SupplierCommitmentQueries = adaptQuery SupplierCommitmentId.create supplierCtx.CommitmentQueries
                SupplierAssessmentQueries = adaptQuery SupplierId.create supplierCtx.AssessmentQueries
                SupplierHealthQueries =
                    adaptQuery SupplierCollaborationHealthAssessmentId.create supplierCtx.HealthQueries
                ProcureMaterialsApis = procureCtx.Commands
                ProcurementRecommendationQueries =
                    adaptQuery ProcurementRequirementId.create procureCtx.RecommendationQueries
                ProcurementPlanQueries = adaptQuery ProcurementPlanId.create procureCtx.PlanQueries
                ScheduleProductionApis = scheduleCtx.Commands
                ProductionScheduleQueries = adaptQuery Ok scheduleCtx.ScheduleQueries
                PublishedScheduleQueries = adaptQuery Ok scheduleCtx.PublishedQueries
                ManageDistributionApis = distributionCtx.Commands
                DistributionRecommendationQueries =
                    adaptQuery DistributionRequirementId.create distributionCtx.RecommendationQueries
                DistributionPlanQueries = adaptQuery DistributionPlanId.create distributionCtx.PlanQueries
                SupplyChangeApi =
                    {
                        Assess = senseCtx.Commands.Assess
                        Archive = senseCtx.Commands.Archive
                    }
                SupplyChangeQueries = adaptQuery SupplyChangeAssessmentId.create senseCtx.Queries
                SupplyQualityApi =
                    {
                        Evaluate = qualityCtx.Commands.Evaluate
                    }
                SupplyQualityQueries = adaptQuery SupplyQualityAssessmentId.create qualityCtx.Queries
                SupplyExceptionApi = exceptionCtx.Commands.Exceptions
                SupplyExceptionQueries = adaptQuery SupplyExceptionId.create exceptionCtx.Queries
                SupplyExplanationApi = explainCtx.Commands.Explanation
                SupplyExplanationQueries = adaptQuery SupplyExplanationId.create explainCtx.Queries
                SupplyLearningApi = learnCtx.Commands
                SupplyLearningQueries = adaptQuery SupplyLearningId.create learnCtx.Queries
            }

        return
            {
                Name = "Supply"
                Api = api
                Start = runtime.Start
                Health = runtime.Health
                Stop = runtime.Stop
            }
    }
