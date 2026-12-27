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
        SeenEventIds: Set<string>
        PoisonError: ApplicationError option
        Hydrated: bool
    }

type private ForecastSnapshotMsg =
    | FcSnapSet of string * ForecastPublicationSnapshot
    | FcSnapPoison of ApplicationError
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
                    | FcSnapPoison err ->
                        let nextPoison =
                            match state.PoisonError with
                            | Some _ -> state.PoisonError
                            | None -> Some err

                        return! loop { state with PoisonError = nextPoison }
                    | FcSnapGetState ch ->
                        ch.Reply state
                        return! loop state
                    | FcSnapSet(eventId, snap) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let nextSnapshots =
                                match Map.tryFind snap.PlanningScopeId state.Snapshots with
                                | Some prev when
                                    prev.PublicationTime > snap.PublicationTime
                                    || (prev.PublicationTime = snap.PublicationTime
                                        && prev.VersionNumber > snap.VersionNumber)
                                    ->
                                    state.Snapshots
                                | _ -> Map.add snap.PlanningScopeId snap state.Snapshots

                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            return!
                                loop
                                    { state with
                                        Snapshots = nextSnapshots
                                        SeenEventIds = nextSeen
                                    }
                }

            loop
                {
                    Snapshots = Map.empty
                    SeenEventIds = Set.empty
                    PoisonError = None
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = ForecastPublicationSnapshotContract.eventType then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(FcSnapSet(EventId.toString env.Envelope.EventId, snap))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization
                            $"ForecastPublicationSnapshot event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(FcSnapPoison appErr)
                Error appErr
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
                match state.PoisonError with
                | Some err -> TaskResult.fail err
                | None when state.Hydrated -> TaskResult.return' state
                | None ->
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

                        let! refreshed =
                            agent.PostAndAsyncReply FcSnapGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

                        match refreshed.PoisonError with
                        | Some err -> return! TaskResult.fail err
                        | None -> return refreshed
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

            // Note: ForecastPublicationSnapshot carries future forecast means pending a ratified Demand
            // historical-actuals cross-BC contract; use unbiased sample variance (N - 1) when N >= 2.
            let variance =
                if quantities.Length < 2 then
                    0m
                else
                    let sumSq =
                        quantities
                        |> List.sumBy(fun q ->
                            let diff = q - mean
                            diff * diff)

                    sumSq / decimal(quantities.Length - 1)

            let stdDev = decimal(Math.Sqrt(float variance))

            Ok
                {
                    AverageDemand = mean
                    DemandStdDev = stdDev
                    ObservationCount = quantities.Length
                }

type private AllocationSnapshotEntry =
    {
        OccurrenceNumber: int64
        EventTimestamp: DateTimeOffset
        Lines: InventoryAllocationLine list
    }

type private AllocationSnapshotState =
    {
        Entries: Map<string * string, AllocationSnapshotEntry>
        SeenEventIds: Set<string>
        PoisonError: ApplicationError option
        Hydrated: bool
    }

type private AllocationSnapshotMsg =
    | AllocSnapSet of string * InventoryAllocationSnapshot
    | AllocSnapPoison of ApplicationError
    | AllocSnapMarkHydrated
    | AllocSnapGetState of AsyncReplyChannel<AllocationSnapshotState>
    | AllocSnapStop of AsyncReplyChannel<unit>

let private createLocalAllocationReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<InventoryAllocationSnapshot>

    let agent =
        MailboxProcessor<AllocationSnapshotMsg>.Start(fun inbox ->
            let rec loop (state: AllocationSnapshotState) =
                async {
                    match! inbox.Receive() with
                    | AllocSnapStop ch ->
                        ch.Reply()
                        return ()
                    | AllocSnapMarkHydrated -> return! loop { state with Hydrated = true }
                    | AllocSnapPoison err ->
                        let nextPoison =
                            match state.PoisonError with
                            | Some _ -> state.PoisonError
                            | None -> Some err

                        return! loop { state with PoisonError = nextPoison }
                    | AllocSnapGetState ch ->
                        ch.Reply state
                        return! loop state
                    | AllocSnapSet(eventId, snap) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let key = (snap.SourceKind, snap.SourceId)

                            let isStale =
                                match Map.tryFind key state.Entries with
                                | Some prev ->
                                    prev.EventTimestamp > snap.EventTimestamp
                                    || (prev.EventTimestamp = snap.EventTimestamp
                                        && prev.OccurrenceNumber > snap.OccurrenceNumber)
                                | None -> false

                            let nextEntries =
                                if isStale then
                                    state.Entries
                                else
                                    Map.add
                                        key
                                        {
                                            OccurrenceNumber = snap.OccurrenceNumber
                                            EventTimestamp = snap.EventTimestamp
                                            Lines = snap.Lines
                                        }
                                        state.Entries

                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            return!
                                loop
                                    { state with
                                        Entries = nextEntries
                                        SeenEventIds = nextSeen
                                    }
                }

            loop
                {
                    Entries = Map.empty
                    SeenEventIds = Set.empty
                    PoisonError = None
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = InventoryAllocationSnapshotContract.eventType then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(AllocSnapSet(EventId.toString env.Envelope.EventId, snap))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization
                            $"InventoryAllocationSnapshot event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(AllocSnapPoison appErr)
                Error appErr
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Supply.InventoryAllocationSnapshot"
            (SubscriptionMode.Stream InventoryAllocationSnapshotContract.streamName)
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply AllocSnapStop |> Async.StartAsTask)

    fun (itemId: ItemId) (locationId: LocationId) ->
        taskResult {
            let! (state: AllocationSnapshotState) =
                agent.PostAndAsyncReply AllocSnapGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

            let! (effectiveState: AllocationSnapshotState) =
                match state.PoisonError with
                | Some err -> TaskResult.fail err
                | None when state.Hydrated -> TaskResult.return' state
                | None ->
                    taskResult {
                        let! (events: EnvelopedEvent list) =
                            platform.EventTransport.ReadStream
                                InventoryAllocationSnapshotContract.streamName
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

                        agent.Post AllocSnapMarkHydrated

                        let! refreshed =
                            agent.PostAndAsyncReply AllocSnapGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

                        match refreshed.PoisonError with
                        | Some err -> return! TaskResult.fail err
                        | None -> return refreshed
                    }

            return
                effectiveState.Entries
                |> Map.toSeq
                |> Seq.collect(fun (_, entry) -> entry.Lines)
                |> Seq.filter(fun line -> line.Item = itemId && line.Location = locationId)
                |> Seq.sumBy(fun line -> Quantity.value line.Quantity)
        }

type private ForecastVersionState =
    {
        Versions: Map<PlanningScopeId, int>
        SeenEventIds: Set<string>
        PoisonError: ApplicationError option
        Hydrated: bool
    }

type private ForecastVersionMsg =
    | FcVerSet of string * PlanningScopeId * int
    | FcVerPoison of ApplicationError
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
                    | FcVerPoison err ->
                        let nextPoison =
                            match state.PoisonError with
                            | Some _ -> state.PoisonError
                            | None -> Some err

                        return! loop { state with PoisonError = nextPoison }
                    | FcVerGetState ch ->
                        ch.Reply state
                        return! loop state
                    | FcVerSet(eventId, scopeId, ver) ->
                        if not(String.IsNullOrWhiteSpace eventId) && Set.contains eventId state.SeenEventIds then
                            return! loop state
                        else
                            let nextVersions =
                                match Map.tryFind scopeId state.Versions with
                                | Some prev when prev >= ver -> state.Versions
                                | _ -> Map.add scopeId ver state.Versions

                            let nextSeen =
                                if String.IsNullOrWhiteSpace eventId then
                                    state.SeenEventIds
                                else
                                    Set.add eventId state.SeenEventIds

                            return!
                                loop
                                    { state with
                                        Versions = nextVersions
                                        SeenEventIds = nextSeen
                                    }
                }

            loop
                {
                    Versions = Map.empty
                    SeenEventIds = Set.empty
                    PoisonError = None
                    Hydrated = false
                })

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
            match codec.Decode env.Envelope.DataJson with
            | Ok notif ->
                agent.Post(FcVerSet(EventId.toString env.Envelope.EventId, notif.PlanningScopeId, notif.VersionNumber))
                Ok()
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization $"BN-D-011 event '{EventId.toString env.Envelope.EventId}': {err}"
                    )

                agent.Post(FcVerPoison appErr)
                Error appErr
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

                        agent.Post FcVerMarkHydrated

                        let! refreshed =
                            agent.PostAndAsyncReply FcVerGetState |> Async.StartAsTask |> TaskResult.ofTaskValue

                        match refreshed.PoisonError with
                        | Some err -> return! TaskResult.fail err
                        | None -> return refreshed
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
        IsCriticalEntity: bool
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
        IsCriticalEntity: bool
    }

type private RawItemResourceRoutingOpParams =
    {
        ItemId: string
        ResourceId: string
        ProductionPriority: int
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
        IsCriticalEntity: bool
        Items: string list
    }

type private RawSourcingAllocationOpParams =
    {
        ItemId: string
        SupplierId: string
        AllocationRatio: decimal
    }

type private RawSupplyLaneOpParams =
    {
        LaneId: string
        TransitLeadTimeDays: int
        TransitTimeHours: decimal
        DailyCapacity: decimal
        AllocatedCapacity: decimal
    }

type private RawForecastHorizonOpParams =
    {
        HorizonId: string
        DisplayName: string
        DurationDays: int
        IsActive: bool
    }

type private RawEvaluationPeriodOpParams =
    {
        PeriodId: string
        StartUtc: DateTimeOffset
        EndUtc: DateTimeOffset
    }

type private RawCalendarDefinitionOpParams =
    {
        CalendarDefinitionId: string
        ShiftId: string
        WorkDays: string list
        ShiftStartLocalTime: string
        ShiftEndLocalTime: string
    }

type private RawOutageOpParams =
    {
        OutageId: string
        ResourceId: string
        StartUtc: DateTimeOffset
        EndUtc: DateTimeOffset
        Reason: string
    }

type private RawMaintenanceWindowOpParams =
    {
        ResourceId: string
        StartUtc: DateTimeOffset
        EndUtc: DateTimeOffset
    }

type private ValidatedCalendarDefinition =
    {
        CalendarDefinitionId: string
        ShiftId: string
        WorkDays: Set<DayOfWeek>
        ShiftStartLocalTime: TimeSpan
        ShiftEndLocalTime: TimeSpan
    }

type private RawSupplyOperationalParameters =
    {
        Items: RawSupplyItemOpParams list
        BomEdges: RawSupplyBomEdgeOpParams list
        Locations: RawSupplyLocationOpParams list
        Resources: RawSupplyResourceOpParams list
        ItemResourceRoutings: RawItemResourceRoutingOpParams list
        Suppliers: RawSupplySupplierOpParams list
        SourcingAllocations: RawSourcingAllocationOpParams list
        Lanes: RawSupplyLaneOpParams list
        ForecastHorizons: RawForecastHorizonOpParams list
        EvaluationPeriods: RawEvaluationPeriodOpParams list
        CalendarDefinitions: RawCalendarDefinitionOpParams list
        Outages: RawOutageOpParams list
        MaintenanceWindows: RawMaintenanceWindowOpParams list
    }

type private ValidatedSupplyOperationalParameters =
    {
        Items: Map<string, RawSupplyItemOpParams>
        BomEdges: Map<string * string, RawSupplyBomEdgeOpParams>
        Locations: Map<string, RawSupplyLocationOpParams>
        Resources: Map<string, RawSupplyResourceOpParams>
        ItemResourceRoutings: Map<string, RawItemResourceRoutingOpParams>
        Suppliers: RawSupplySupplierOpParams list
        SuppliersById: Map<string, RawSupplySupplierOpParams>
        SourcingAllocationsByItem: Map<string, RawSourcingAllocationOpParams list>
        Lanes: Map<string, RawSupplyLaneOpParams>
        ForecastHorizons: Map<string, RawForecastHorizonOpParams>
        EvaluationPeriods: Map<string, RawEvaluationPeriodOpParams>
        CalendarDefinitions: Map<string, ValidatedCalendarDefinition>
        Outages: RawOutageOpParams list
        MaintenanceWindows: RawMaintenanceWindowOpParams list
    }

let private parseDayOfWeek (raw: string) : Result<DayOfWeek, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "Monday" -> Ok DayOfWeek.Monday
    | "Tuesday" -> Ok DayOfWeek.Tuesday
    | "Wednesday" -> Ok DayOfWeek.Wednesday
    | "Thursday" -> Ok DayOfWeek.Thursday
    | "Friday" -> Ok DayOfWeek.Friday
    | "Saturday" -> Ok DayOfWeek.Saturday
    | "Sunday" -> Ok DayOfWeek.Sunday
    | other -> Error $"Unrecognized DayOfWeek '{other}'."

let private parseShiftTimeOfDay (label: string) (allow24: bool) (raw: string) : Result<TimeSpan, string> =
    let trimmed = if isNull raw then "" else raw.Trim()

    if allow24 && trimmed = "24:00" then
        Ok(TimeSpan.FromHours 24.0)
    else
        match TimeSpan.TryParseExact(trimmed, "hh\\:mm", System.Globalization.CultureInfo.InvariantCulture) with
        | true, ts when ts >= TimeSpan.Zero && ts < TimeSpan.FromHours 24.0 -> Ok ts
        | _ ->
            let suffix = if allow24 then " or 24:00" else ""
            Error $"{label}: invalid time '{raw}' (expected HH:mm{suffix})."

let private resolveTimeZone (label: string) (tzId: string) : Result<TimeZoneInfo, string> =
    if String.IsNullOrWhiteSpace tzId then
        Error $"{label}: TimeZoneId cannot be empty."
    else
        match TimeZoneInfo.TryFindSystemTimeZoneById(tzId.Trim()) with
        | true, tz -> Ok tz
        | false, _ -> Error $"{label}: unknown system TimeZoneId '{tzId}'."

let private localDateTimeToUtc (tzInfo: TimeZoneInfo) (localDt: DateTime) : DateTimeOffset =
    let unspecified = DateTime.SpecifyKind(localDt, DateTimeKind.Unspecified)

    let adjusted =
        if tzInfo.IsInvalidTime unspecified then
            // Spring-forward DST gap: advance past nonexistent local wall time to the next valid instant.
            unspecified.AddHours 1.0
        else
            unspecified

    let offset = tzInfo.GetUtcOffset adjusted
    DateTimeOffset(adjusted, offset).ToUniversalTime()

let private generateShiftWindows
    (calDef: ValidatedCalendarDefinition)
    (tzInfo: TimeZoneInfo)
    (windowStart: DateTimeOffset)
    (windowEnd: DateTimeOffset)
    : (DateTimeOffset * DateTimeOffset) list =
    if windowEnd <= windowStart then
        []
    else
        let startLocal = TimeZoneInfo.ConvertTime(windowStart, tzInfo).Date
        let endLocal = TimeZoneInfo.ConvertTime(windowEnd.AddTicks(-1L), tzInfo).Date

        let rec loop (day: DateTime) (acc: (DateTimeOffset * DateTimeOffset) list) =
            if day > endLocal then
                List.rev acc
            else
                let nextAcc =
                    if Set.contains day.DayOfWeek calDef.WorkDays then
                        let shiftStartUtc =
                            localDateTimeToUtc tzInfo (day.Add calDef.ShiftStartLocalTime)

                        let shiftEndUtc =
                            localDateTimeToUtc tzInfo (day.Add calDef.ShiftEndLocalTime)

                        let clippedStart = if shiftStartUtc > windowStart then shiftStartUtc else windowStart
                        let clippedEnd = if shiftEndUtc < windowEnd then shiftEndUtc else windowEnd

                        if clippedEnd > clippedStart then
                            (clippedStart, clippedEnd) :: acc
                        else
                            acc
                    else
                        acc

                loop (day.AddDays 1.0) nextAcc

        loop startLocal []

let private validateSupplyOperationalParameters
    (doc: RawSupplyOperationalParameters)
    : Result<ValidatedSupplyOperationalParameters, string list> =
    let checkListNonNull label (xs: 'a list) = if isNull(box xs) then [ $"{label} section is missing or null." ] else []

    let nullErrors =
        checkListNonNull "Items" doc.Items
        @ checkListNonNull "BomEdges" doc.BomEdges
        @ checkListNonNull "Locations" doc.Locations
        @ checkListNonNull "Resources" doc.Resources
        @ checkListNonNull "ItemResourceRoutings" doc.ItemResourceRoutings
        @ checkListNonNull "Suppliers" doc.Suppliers
        @ checkListNonNull "SourcingAllocations" doc.SourcingAllocations
        @ checkListNonNull "Lanes" doc.Lanes
        @ checkListNonNull "ForecastHorizons" doc.ForecastHorizons
        @ checkListNonNull "EvaluationPeriods" doc.EvaluationPeriods
        @ checkListNonNull "CalendarDefinitions" doc.CalendarDefinitions
        @ checkListNonNull "Outages" doc.Outages
        @ checkListNonNull "MaintenanceWindows" doc.MaintenanceWindows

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

        let itemIdsTmp = doc.Items |> List.map(fun i -> i.ItemId) |> Set.ofList
        let resIdsTmp = doc.Resources |> List.map(fun r -> r.ResourceId) |> Set.ofList

        let routingErrors =
            dupErrors "ItemResourceRoutings" (doc.ItemResourceRoutings |> List.map(fun rt -> rt.ItemId))
            @ (doc.ItemResourceRoutings
               |> List.collect(fun rt ->
                   let p = $"ItemResourceRouting '{rt.ItemId}'"

                   nonBlank "ItemResourceRouting.ItemId" rt.ItemId
                   @ nonBlank $"{p}.ResourceId" rt.ResourceId
                   @ (if not(Set.contains rt.ItemId itemIdsTmp) then
                          [ $"{p}: ItemId '{rt.ItemId}' is not defined in Items." ]
                      else
                          [])
                   @ (if not(Set.contains rt.ResourceId resIdsTmp) then
                          [ $"{p}: ResourceId '{rt.ResourceId}' is not defined in Resources." ]
                      else
                          [])
                   @ (if rt.ProductionPriority <= 0 then
                          [ $"{p}.ProductionPriority must be > 0, got {rt.ProductionPriority}." ]
                      else
                          [])))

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
                   @ itemRefErrors))

        let suppliersByIdTmp =
            doc.Suppliers
            |> List.groupBy(fun s -> s.SupplierId)
            |> List.map(fun (sid, xs) -> (sid, List.head xs))
            |> Map.ofList

        let sourcingDupErrors =
            dupErrors "SourcingAllocations" (doc.SourcingAllocations |> List.map(fun sa -> $"{sa.ItemId}@{sa.SupplierId}"))

        let sourcingFieldErrors =
            doc.SourcingAllocations
            |> List.collect(fun sa ->
                let p = $"SourcingAllocation '{sa.ItemId}@{sa.SupplierId}'"

                let refErrs =
                    match Map.tryFind sa.SupplierId suppliersByIdTmp with
                    | None -> [ $"{p}: SupplierId '{sa.SupplierId}' is not defined in Suppliers." ]
                    | Some sup ->
                        if not sup.IsApproved then
                            [ $"{p}: Supplier '{sa.SupplierId}' is not approved." ]
                        elif isNull(box sup.Items) || not(List.contains sa.ItemId sup.Items) then
                            [ $"{p}: ItemId '{sa.ItemId}' is not listed under Supplier '{sa.SupplierId}'.Items." ]
                        else
                            []

                nonBlank "SourcingAllocation.ItemId" sa.ItemId
                @ nonBlank "SourcingAllocation.SupplierId" sa.SupplierId
                @ unitInterval $"{p}.AllocationRatio" sa.AllocationRatio
                @ refErrs)

        let approvedPairs =
            doc.Suppliers
            |> List.filter(fun s -> s.IsApproved && not(isNull(box s.Items)))
            |> List.collect(fun s -> s.Items |> List.map(fun itemId -> (itemId, s.SupplierId)))
            |> Set.ofList

        let configuredPairs =
            doc.SourcingAllocations
            |> List.map(fun sa -> (sa.ItemId, sa.SupplierId))
            |> Set.ofList

        let missingPairErrors =
            Set.difference approvedPairs configuredPairs
            |> Set.toList
            |> List.map(fun (itemId, supId) ->
                $"SourcingAllocations: missing allocation ratio for approved pair '{itemId}@{supId}'.")

        let sourcingSumErrors =
            doc.SourcingAllocations
            |> List.groupBy(fun sa -> sa.ItemId)
            |> List.collect(fun (itemId, allocs) ->
                let ratioSum = allocs |> List.sumBy(fun sa -> sa.AllocationRatio)

                if abs(ratioSum - 1.0m) > 0.0001m then
                    [ $"SourcingAllocations for Item '{itemId}': ratios sum to {ratioSum}, expected 1.0 (BA-S-015 §7.5)." ]
                else
                    [])

        let sourcingErrors =
            sourcingDupErrors @ sourcingFieldErrors @ missingPairErrors @ sourcingSumErrors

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

        let horizonErrors =
            dupErrors "ForecastHorizons" (doc.ForecastHorizons |> List.map(fun h -> h.HorizonId))
            @ (doc.ForecastHorizons
               |> List.collect(fun h ->
                   let p = $"ForecastHorizon '{h.HorizonId}'"

                   nonBlank "ForecastHorizon.HorizonId" h.HorizonId
                   @ nonBlank $"{p}.DisplayName" h.DisplayName
                   @ (if h.DurationDays <= 0 then
                          [ $"{p}.DurationDays must be > 0, got {h.DurationDays}." ]
                      else
                          [])))

        let evalPeriodErrors =
            dupErrors "EvaluationPeriods" (doc.EvaluationPeriods |> List.map(fun ep -> ep.PeriodId))
            @ (doc.EvaluationPeriods
               |> List.collect(fun ep ->
                   let p = $"EvaluationPeriod '{ep.PeriodId}'"

                   nonBlank "EvaluationPeriod.PeriodId" ep.PeriodId
                   @ (if ep.EndUtc <= ep.StartUtc then
                          [ $"{p}: EndUtc must be strictly after StartUtc." ]
                      else
                          [])))

        let calDefResults =
            doc.CalendarDefinitions
            |> List.map(fun cd ->
                let p = $"CalendarDefinition '{cd.CalendarDefinitionId}'"

                let baseErrs =
                    nonBlank "CalendarDefinition.CalendarDefinitionId" cd.CalendarDefinitionId
                    @ nonBlank $"{p}.ShiftId" cd.ShiftId
                    @ (if isNull(box cd.WorkDays) || List.isEmpty cd.WorkDays then
                           [ $"{p}.WorkDays must be non-empty." ]
                       else
                           [])

                let dayResults =
                    if isNull(box cd.WorkDays) then
                        []
                    else
                        cd.WorkDays |> List.map parseDayOfWeek

                let dayErrs =
                    dayResults
                    |> List.choose(function
                        | Error e -> Some $"{p}: {e}"
                        | Ok _ -> None)

                let startRes = parseShiftTimeOfDay $"{p}.ShiftStartLocalTime" false cd.ShiftStartLocalTime
                let endRes = parseShiftTimeOfDay $"{p}.ShiftEndLocalTime" true cd.ShiftEndLocalTime

                match baseErrs @ dayErrs, startRes, endRes with
                | [], Ok s, Ok e when e > s ->
                    let workDays =
                        dayResults
                        |> List.choose(function
                            | Ok d -> Some d
                            | Error _ -> None)
                        |> Set.ofList

                    Ok(
                        cd.CalendarDefinitionId,
                        {
                            CalendarDefinitionId = cd.CalendarDefinitionId
                            ShiftId = cd.ShiftId
                            WorkDays = workDays
                            ShiftStartLocalTime = s
                            ShiftEndLocalTime = e
                        }
                    )
                | errs, Ok _, Ok _ ->
                    Error(errs @ [ $"{p}: ShiftEndLocalTime must be strictly after ShiftStartLocalTime." ])
                | errs, sRes, eRes ->
                    let tErrs =
                        [
                            match sRes with
                            | Error e -> yield e
                            | Ok _ -> ()
                            match eRes with
                            | Error e -> yield e
                            | Ok _ -> ()
                        ]

                    Error(errs @ tErrs))

        let calDefErrors =
            dupErrors "CalendarDefinitions" (doc.CalendarDefinitions |> List.map(fun c -> c.CalendarDefinitionId))
            @ (calDefResults
               |> List.collect(function
                   | Error errs -> errs
                   | Ok _ -> []))

        let outageErrors =
            dupErrors "Outages" (doc.Outages |> List.map(fun o -> o.OutageId))
            @ (doc.Outages
               |> List.collect(fun o ->
                   let p = $"Outage '{o.OutageId}'"

                   nonBlank "Outage.OutageId" o.OutageId
                   @ nonBlank $"{p}.ResourceId" o.ResourceId
                   @ nonBlank $"{p}.Reason" o.Reason
                   @ (if o.EndUtc <= o.StartUtc then
                          [ $"{p}: EndUtc must be strictly after StartUtc." ]
                      else
                          [])))

        let maintErrors =
            doc.MaintenanceWindows
            |> List.collect(fun mw ->
                let p = $"MaintenanceWindow '{mw.ResourceId}'"

                nonBlank "MaintenanceWindow.ResourceId" mw.ResourceId
                @ (if mw.EndUtc <= mw.StartUtc then
                       [ $"{p}: EndUtc must be strictly after StartUtc." ]
                   else
                       []))

        let allErrors =
            itemErrors
            @ bomErrors
            @ locErrors
            @ resErrors
            @ routingErrors
            @ supErrors
            @ sourcingErrors
            @ laneErrors
            @ horizonErrors
            @ evalPeriodErrors
            @ calDefErrors
            @ outageErrors
            @ maintErrors

        if not(List.isEmpty allErrors) then
            Error allErrors
        else
            let validCalDefs =
                calDefResults
                |> List.choose(function
                    | Ok pair -> Some pair
                    | Error _ -> None)
                |> Map.ofList

            Ok
                {
                    Items = doc.Items |> List.map(fun i -> (i.ItemId, i)) |> Map.ofList
                    BomEdges = doc.BomEdges |> List.map(fun b -> ((b.ParentItem, b.ComponentItem), b)) |> Map.ofList
                    Locations = doc.Locations |> List.map(fun l -> (l.LocationId, l)) |> Map.ofList
                    Resources = doc.Resources |> List.map(fun r -> (r.ResourceId, r)) |> Map.ofList
                    ItemResourceRoutings =
                        doc.ItemResourceRoutings |> List.map(fun rt -> (rt.ItemId, rt)) |> Map.ofList
                    Suppliers = doc.Suppliers
                    SuppliersById = doc.Suppliers |> List.map(fun s -> (s.SupplierId, s)) |> Map.ofList
                    SourcingAllocationsByItem = doc.SourcingAllocations |> List.groupBy(fun sa -> sa.ItemId) |> Map.ofList
                    Lanes = doc.Lanes |> List.map(fun l -> (l.LaneId, l)) |> Map.ofList
                    ForecastHorizons = doc.ForecastHorizons |> List.map(fun h -> (h.HorizonId, h)) |> Map.ofList
                    EvaluationPeriods = doc.EvaluationPeriods |> List.map(fun ep -> (ep.PeriodId, ep)) |> Map.ofList
                    CalendarDefinitions = validCalDefs
                    Outages = doc.Outages
                    MaintenanceWindows = doc.MaintenanceWindows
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
        let getAllocatedQuantity = createLocalAllocationReader runtime platform

        let mapAppStartup (_cap: string) (err: ApplicationError) = StartupError.InfrastructureFailure("Supply", err)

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

        let distRecRepo =
            ModuleRuntime.createRepo<
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationAggregate,
                DistributionRequirementId,
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationEvent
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

        let invHealthRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryHealth.Model.InventoryHealthAssessment,
                InventoryHealthAssessmentId,
                ManageInventory.InventoryHealth.Model.InventoryHealthEvent
             >
                runtime

        let capPosRepo =
            ModuleRuntime.createRepo<
                ManageCapacity.CapacityPosition.Model.CapacityPositionAssessment,
                PhysicalResourceId,
                ManageCapacity.CapacityPosition.Model.CapacityPositionEvent
             >
                runtime

        let invPolRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryPolicy.Model.InventoryPolicyAssignment,
                ItemLocationId,
                ManageInventory.InventoryPolicy.Model.InventoryPolicyEvent
             >
                runtime

        let capHealthRepo =
            ModuleRuntime.createRepo<
                ManageCapacity.CapacityHealth.Model.CapacityHealthAssessment,
                CapacityHealthAssessmentId,
                ManageCapacity.CapacityHealth.Model.CapacityHealthEvent
             >
                runtime

        let supHealthRepo =
            ModuleRuntime.createRepo<
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessment,
                SupplierCollaborationHealthAssessmentId,
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthEvent
             >
                runtime

        let qualRepo =
            ModuleRuntime.createRepo<
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessment,
                SupplyQualityAssessmentId,
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentEvent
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

        let requireResourceCalendarAndTimeZone (snap: MasterDataCatalogPublishedNotification) (resKey: string) =
            match snap.Catalog.Resources |> List.tryFind(fun r -> r.Id = resKey) with
            | None -> Error(ApplicationError.Domain(DomainError.notFound("PhysicalResource", resKey)))
            | Some mdRes ->
                match snap.Catalog.Calendars |> List.tryFind(fun c -> c.Id = mdRes.CalendarId) with
                | None -> Error(ApplicationError.Domain(DomainError.notFound("Calendar", mdRes.CalendarId)))
                | Some cal ->
                    match Map.tryFind cal.CalendarDefinitionReference opParams.CalendarDefinitions with
                    | None ->
                        Error(
                            ApplicationError.Domain(
                                DomainError.notFound(
                                    "SupplyOperationalParameters.CalendarDefinition",
                                    cal.CalendarDefinitionReference
                                )
                            )
                        )
                    | Some calDef ->
                        match snap.Catalog.TimeZones |> List.tryFind(fun tz -> tz.Id = cal.TimeZoneId) with
                        | None -> Error(ApplicationError.Domain(DomainError.notFound("TimeZone", cal.TimeZoneId)))
                        | Some tz ->
                            resolveTimeZone $"TimeZone '{tz.Id}'" tz.Id
                            |> Result.map(fun tzInfo -> (calDef, tzInfo))
                            |> Result.mapError(fun e ->
                                ApplicationError.Infrastructure(InfrastructureError.Serialization e))

        let requireEvalPeriodBounds (snap: MasterDataCatalogPublishedNotification) (periodKey: string) =
            match snap.Catalog.PlanningPeriods |> List.tryFind(fun p -> p.Id = periodKey) with
            | None -> Error(ApplicationError.Domain(DomainError.notFound("PlanningPeriod", periodKey)))
            | Some p when p.State <> "Admitted" ->
                Error(
                    ApplicationError.Domain(
                        DomainError.conflict $"PlanningPeriod '{periodKey}' is not Admitted (State = '{p.State}')."
                    )
                )
            | Some _ ->
                match Map.tryFind periodKey opParams.EvaluationPeriods with
                | Some ep -> Ok ep
                | None ->
                    Error(
                        ApplicationError.Domain(
                            DomainError.notFound("SupplyOperationalParameters.EvaluationPeriod", periodKey)
                        )
                    )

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

        let computeItemLocationInventory
            (snap: MasterDataCatalogPublishedNotification)
            (itemId: ItemId)
            (locationId: LocationId)
            : TaskResult<ItemLocationInventoryFacts, ApplicationError> =
            taskResult {
                let! (_: Medhavi.Contracts.SemanticModel.Item) =
                    ensureItemInMd snap (ItemId.value itemId) |> TaskResult.ofResult

                do! ensureLocationInMd snap (LocationId.value locationId) |> TaskResult.ofResult

                let! (allRecords: UnderstandSupply.SupplyDataRecord.Model.SupplyDataRecord list) =
                    recRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                let accepted =
                    allRecords
                    |> List.filter(fun r ->
                        r.LifecycleState = UnderstandSupply.SupplyDataRecord.Model.Accepted
                        && r.Item = itemId
                        && r.Location = locationId)

                // SE-S-010 §4.3.6: fold Inventory records per BatchIdentifier using Absolute (replace) / Delta (adjust)
                // in deterministic (BusinessTime, ObservationTime, RecordId) order so repeated snapshots never double-count.
                let onHand =
                    accepted
                    |> List.filter(fun r -> r.SupplyType = SupplyType.Inventory)
                    |> List.groupBy(fun r -> r.BatchIdentifier)
                    |> List.sumBy(fun (_, lotRecords) ->
                        lotRecords
                        |> List.sortBy(fun r ->
                            (Timestamp.value r.BusinessTime,
                             Timestamp.value r.ObservationTime,
                             SupplyDataRecordId.value r.RecordId))
                        |> List.fold
                            (fun lotBalance r ->
                                match r.RecordType with
                                | SupplyRecordType.Absolute -> Quantity.value r.Quantity
                                | SupplyRecordType.Delta -> lotBalance + Quantity.value r.Quantity)
                            0m)

                let inTransit =
                    accepted
                    |> List.filter(fun r -> r.SupplyType = SupplyType.Transfer)
                    |> List.sumBy(fun r -> Quantity.value r.Quantity)

                let! (allocated: decimal) = getAllocatedQuantity itemId locationId

                return
                    {
                        OnHand = onHand
                        Allocated = allocated
                        InTransit = inTransit
                    }
            }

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
                ForecastHorizonExists =
                    fun horizonId ->
                        taskResult {
                            match Map.tryFind (ForecastHorizonId.value horizonId) opParams.ForecastHorizons with
                            | Some h -> return h.IsActive
                            | None -> return false
                        }
                EvaluationPeriodExists =
                    fun periodId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let key = EvaluationPeriodId.value periodId

                            let admittedInMd =
                                snap.Catalog.PlanningPeriods
                                |> List.exists(fun p -> p.Id = key && p.State = "Admitted")

                            return admittedInMd && Map.containsKey key opParams.EvaluationPeriods
                        }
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
                    fun scopeId ->
                        taskResult {
                            let! (allAssessments:
                                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate list) =
                                senseRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allAssessments
                                |> List.filter(fun a ->
                                    a.PlanningScopeId = scopeId
                                    && a.LifecycleState =
                                        SenseSupplyChanges.SupplyChangeAssessment
                                            .Model.SupplyChangeLifecycleState.Active)
                                |> List.map(fun a -> SupplyChangeAssessmentId.value a.AssessmentId)
                        }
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
                GetLatestPublishedSupplyPlanVersion =
                    fun scopeId ->
                        taskResult {
                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allPlans
                                |> List.filter(fun p -> p.PlanningScopeId = scopeId)
                                |> List.collect(fun p ->
                                    p.Versions
                                    |> List.filter(fun v ->
                                        v.State = PlanSupply.SupplyPlan.Model.VersionState.Published))
                                |> List.sortByDescending(fun v -> v.VersionNumber)
                                |> List.tryHead
                                |> Option.map(fun v -> v.VersionNumber)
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

                            let itemAllocs =
                                opParams.SourcingAllocationsByItem |> Map.tryFind itemKey |> Option.defaultValue []

                            let! (allocs: SourcingAllocationFact list) =
                                itemAllocs
                                |> List.fold
                                    (fun accRes sa ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match ensureSupplierInMd snap sa.SupplierId with
                                            | Error e -> Error e
                                            | Ok() ->
                                                match SupplierId.create sa.SupplierId with
                                                | Error e ->
                                                    Error(
                                                        ApplicationError.Infrastructure(
                                                            InfrastructureError.Serialization
                                                                $"SupplyOperationalParameters invalid SupplierId '{sa.SupplierId}': {e}"
                                                        )
                                                    )
                                                | Ok supId ->
                                                    Ok(
                                                        {
                                                            Item = itemId
                                                            Supplier = supId
                                                            AllocationRatio = sa.AllocationRatio
                                                        }
                                                        :: acc
                                                    ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return allocs
                        }
                GetItemResourceRoutings =
                    fun () ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                            let! (entries: Map<ItemId, PhysicalResourceId * int>) =
                                opParams.ItemResourceRoutings
                                |> Map.toList
                                |> List.fold
                                    (fun accRes (itemKey, rt) ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match ensureItemInMd snap itemKey, ensureResourceInMd snap rt.ResourceId with
                                            | Error e, _ -> Error e
                                            | _, Error e -> Error e
                                            | Ok _, Ok() ->
                                                match ItemId.create itemKey, PhysicalResourceId.create rt.ResourceId with
                                                | Ok itemId, Ok resId ->
                                                    Ok((itemId, (resId, rt.ProductionPriority)) :: acc)
                                                | Error e, _
                                                | _, Error e ->
                                                    Error(
                                                        ApplicationError.Infrastructure(
                                                            InfrastructureError.Serialization
                                                                $"SupplyOperationalParameters ItemResourceRouting '{itemKey}': {e}"
                                                        )
                                                    ))
                                    (Ok [])
                                |> Result.map Map.ofList
                                |> TaskResult.ofResult

                            return entries
                        }
                GetNetworkLanes =
                    fun () ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                            let! (lanes: (LocationId * LocationId) list) =
                                snap.Catalog.TransportationLanes
                                |> List.filter(fun l -> l.State = "Active")
                                |> List.fold
                                    (fun accRes l ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match
                                                LocationId.create l.OriginLocationId,
                                                LocationId.create l.DestinationLocationId
                                            with
                                            | Ok srcId, Ok destId -> Ok((srcId, destId) :: acc)
                                            | Error e, _
                                            | _, Error e ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization
                                                            $"BN-M-001 TransportationLane '{l.Id}': {e}"
                                                    )
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return lanes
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
                    fun itemId locationId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            return! computeItemLocationInventory snap itemId locationId
                        }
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
                    fun resourceId startTime endTime ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let resKey = PhysicalResourceId.value resourceId
                            let! (calDef, tzInfo) = requireResourceCalendarAndTimeZone snap resKey |> TaskResult.ofResult
                            let! (opRes: RawSupplyResourceOpParams) = requireOpResource resKey |> TaskResult.ofResult

                            let windowStart = Timestamp.value startTime
                            let windowEnd = Timestamp.value endTime
                            let rawShifts = generateShiftWindows calDef tzInfo windowStart windowEnd

                            let! (shifts: WorkShiftFact list) =
                                rawShifts
                                |> List.fold
                                    (fun accRes (s, e) ->
                                        match accRes with
                                        | Error err -> Error err
                                        | Ok acc ->
                                            match Timestamp.create s, Timestamp.create e with
                                            | Ok st, Ok et ->
                                                Ok(
                                                    {
                                                        ShiftId = calDef.ShiftId
                                                        StartTime = st
                                                        EndTime = et
                                                    }
                                                    :: acc
                                                )
                                            | Error err, _
                                            | _, Error err ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization $"Shift window timestamp: {err}"
                                                    )
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            let! (outages: OutageFact list) =
                                opParams.Outages
                                |> List.filter(fun o ->
                                    o.ResourceId = resKey && o.EndUtc > windowStart && o.StartUtc < windowEnd)
                                |> List.fold
                                    (fun accRes o ->
                                        match accRes with
                                        | Error err -> Error err
                                        | Ok acc ->
                                            let s = if o.StartUtc > windowStart then o.StartUtc else windowStart
                                            let e = if o.EndUtc < windowEnd then o.EndUtc else windowEnd

                                            match Timestamp.create s, Timestamp.create e with
                                            | Ok st, Ok et ->
                                                Ok(
                                                    {
                                                        OutageId = o.OutageId
                                                        StartTime = st
                                                        EndTime = et
                                                        Reason = o.Reason
                                                    }
                                                    :: acc
                                                )
                                            | Error err, _
                                            | _, Error err ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization
                                                            $"Outage '{o.OutageId}' timestamp: {err}"
                                                    )
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return
                                {
                                    ResourceId = resourceId
                                    RatePerHour = opRes.RatePerHour
                                    Shifts = shifts
                                    Outages = outages
                                    HasAlternateResource = opRes.HasAlternateResource
                                    IsUniqueCapability = opRes.IsUniqueCapability
                                }
                        }
                GetResourceLoadFacts =
                    fun resourceId startTs endTs ->
                        // A2 ratified split: frozen Active SE-S-070 activity hours = CurrentCommittedHours;
                        // non-frozen Active SE-S-070 + assigned unscheduled Published SE-S-020 planned hours = ProjectedPlannedHours.
                        taskResult {
                            let resKey = PhysicalResourceId.value resourceId
                            let! (opRes: RawSupplyResourceOpParams) = requireOpResource resKey |> TaskResult.ofResult
                            let winStart = Timestamp.value startTs
                            let winEnd = Timestamp.value endTs

                            let overlaps (s: Timestamp) (e: Timestamp) =
                                Timestamp.value e > winStart && Timestamp.value s < winEnd

                            let! (allSchedules:
                                ScheduleProduction.ProductionSchedule.Model.ProductionScheduleAggregate list) =
                                schedRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let activeActivities =
                                allSchedules
                                |> List.filter(fun s ->
                                    s.ResourceId = resourceId
                                    && s.LifecycleState =
                                        ScheduleProduction.ProductionSchedule
                                            .Model.ProductionScheduleLifecycleState.Active)
                                |> List.collect(fun s -> s.Activities)
                                |> List.filter(fun a -> overlaps a.StartTime a.EndTime)

                            let committedHours =
                                activeActivities
                                |> List.filter(fun a -> a.IsFrozen)
                                |> List.sumBy(fun a -> a.DurationHours)

                            let nonFrozenScheduledHours =
                                activeActivities
                                |> List.filter(fun a -> not a.IsFrozen)
                                |> List.sumBy(fun a -> a.DurationHours)

                            let scheduledItemsInWindow =
                                activeActivities |> List.map(fun a -> a.Item) |> Set.ofList

                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let unscheduledPlannedOrders =
                                allPlans
                                |> List.collect(fun p ->
                                    p.Versions
                                    |> List.filter(fun v ->
                                        v.State = PlanSupply.SupplyPlan.Model.VersionState.Published)
                                    |> List.sortByDescending(fun v -> v.VersionNumber)
                                    |> List.tryHead
                                    |> Option.map(fun v -> v.PlannedOrders)
                                    |> Option.defaultValue [])
                                |> List.filter(fun o ->
                                    o.SupplyType = PlanSupply.SupplyPlan.Model.PlannedSupplyType.Production
                                    && o.AssignedResource = Some resourceId
                                    && overlaps o.ReleaseDate o.DueDate
                                    && not(Set.contains o.Item scheduledItemsInWindow))

                            let! unscheduledPlannedHours =
                                if List.isEmpty unscheduledPlannedOrders then
                                    TaskResult.return' 0m
                                elif opRes.NominalRunRateUnitsPerHour <= 0m then
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.validation
                                                $"Resource '{resKey}' NominalRunRateUnitsPerHour must be > 0 to convert planned order quantity to hours."
                                        )
                                    )
                                else
                                    unscheduledPlannedOrders
                                    |> List.sumBy(fun o ->
                                        Quantity.value o.Quantity / opRes.NominalRunRateUnitsPerHour)
                                    |> TaskResult.return'

                            let downstreamJobs =
                                (activeActivities |> List.sumBy(fun a -> a.DownstreamDependentJobsCount))
                                + (unscheduledPlannedOrders |> List.sumBy(fun o -> o.DownstreamDependentJobsCount))

                            return
                                {
                                    ResourceId = resourceId
                                    CurrentCommittedHours = committedHours
                                    ProjectedPlannedHours = nonFrozenScheduledHours + unscheduledPlannedHours
                                    DownstreamDependentJobsCount = downstreamJobs
                                }
                        }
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
                    fun itemId locationId ->
                        // Matches active, unresolved, disruptive SE-S-090 assessments against Item, Location,
                        // or approved Suppliers supplying itemId (excludes non-disruptive increases/expedites).
                        taskResult {
                            let itemKey = ItemId.value itemId
                            let locKey = LocationId.value locationId

                            let approvedSuppliersForItem =
                                opParams.Suppliers
                                |> List.filter(fun s -> s.IsApproved && List.contains itemKey s.Items)
                                |> List.map(fun s -> s.SupplierId)
                                |> Set.ofList

                            let! (allChanges:
                                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate list) =
                                senseRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let isDisruptive changeType =
                                match changeType with
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.QuantityIncrease
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.DeliveryExpedite
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.CapacityIncrease
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.PriceChange
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.RegulatoryChange -> false
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.QuantityReduction
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.DeliveryDelay
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.CapacityReduction
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.Disruption
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.ChangeType.QualityIssue -> true

                            let matchesItemOrLocation
                                (a: SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate)
                                =
                                match a.MonitoredEntityType with
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyEntityType.Item ->
                                    a.MonitoredEntityId = itemKey
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyEntityType.Location ->
                                    a.MonitoredEntityId = locKey
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyEntityType.Supplier ->
                                    Set.contains a.MonitoredEntityId approvedSuppliersForItem
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyEntityType.PhysicalResource
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyEntityType.TransportationLane ->
                                    false

                            return
                                allChanges
                                |> List.filter(fun a ->
                                    a.LifecycleState =
                                        SenseSupplyChanges.SupplyChangeAssessment
                                            .Model.SupplyChangeLifecycleState.Active
                                    && a.CurrentEpistemicState <>
                                        SenseSupplyChanges.SupplyChangeAssessment
                                            .Model.ChangeEpistemicState.Resolved
                                    && isDisruptive a.ChangeType
                                    && matchesItemOrLocation a)
                                |> List.map(fun a ->
                                    $"{a.ChangeType} ({a.MonitoredEntityType}:{a.MonitoredEntityId}, {a.CurrentEpistemicState}, Δdays={a.DaysVariance}, Δqty={a.QuantityVariance})")
                        }
                GetFutureNetGaps =
                    fun itemId locationId fromTs span ->
                        // Reuses PlanningNetting.computeFutureNetGap over S25 forecast snapshot, S36 inventory/allocation,
                        // and Accepted dated PurchaseOrder/ProductionOrder/Transfer records (records lacking ExpectedDeliveryDate
                        // are excluded from the dated future window; InTransit is not double-counted).
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let! (inv: ItemLocationInventoryFacts) = computeItemLocationInventory snap itemId locationId
                            let! (snapshots: Map<PlanningScopeId, ForecastPublicationSnapshot>) = getForecastSnapshots()
                            let seriesLabel = $"{ItemId.value itemId}@{LocationId.value locationId}"

                            let matchingByScope =
                                snapshots
                                |> Map.toList
                                |> List.choose(fun (scopeId, fcSnap) ->
                                    let lines =
                                        fcSnap.Lines
                                        |> List.filter(fun l -> l.Item = itemId && l.Location = locationId)

                                    if List.isEmpty lines then None else Some(scopeId, lines))

                            let! (forecastFacts: DemandForecastFact list) =
                                match matchingByScope with
                                | [] ->
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.notFound("ForecastPublicationSnapshot.Series", seriesLabel)
                                        )
                                    )
                                | _ :: _ :: _ ->
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.conflict
                                                $"Multiple PlanningScope forecast snapshots contain series '{seriesLabel}'; cannot compute unambiguous future net gap."
                                        )
                                    )
                                | [ (_, lines) ] ->
                                    let bucketIndex =
                                        lines
                                        |> List.map(fun l -> l.BucketStart)
                                        |> List.distinct
                                        |> List.sort
                                        |> List.mapi(fun idx ts -> (ts, idx + 1))
                                        |> Map.ofList

                                    lines
                                    |> List.map(fun l ->
                                        {
                                            Item = l.Item
                                            Location = l.Location
                                            PeriodBucket = Map.find l.BucketStart bucketIndex
                                            Quantity = l.Mean
                                            NeedDate = l.BucketStart
                                        })
                                    |> TaskResult.return'

                            let! (allRecords: UnderstandSupply.SupplyDataRecord.Model.SupplyDataRecord list) =
                                recRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let windowStart = Timestamp.value fromTs
                            let windowEnd = windowStart.Add(span)

                            let inboundSupply =
                                allRecords
                                |> List.filter(fun r ->
                                    r.LifecycleState = UnderstandSupply.SupplyDataRecord.Model.Accepted
                                    && r.Item = itemId
                                    && r.Location = locationId
                                    && (r.SupplyType = SupplyType.PurchaseOrder
                                        || r.SupplyType = SupplyType.ProductionOrder
                                        || r.SupplyType = SupplyType.Transfer))
                                |> List.choose(fun r ->
                                    match r.ExpectedDeliveryDate with
                                    | Some dt when
                                        Timestamp.value dt >= windowStart && Timestamp.value dt <= windowEnd
                                        ->
                                        Some(Quantity.value r.Quantity)
                                    | _ -> None)
                                |> List.sum

                            return
                                PlanningNetting.computeFutureNetGap
                                    itemId
                                    locationId
                                    fromTs
                                    span
                                    forecastFacts
                                    inv.OnHand
                                    inv.Allocated
                                    inboundSupply
                        }
                GetPlannedProductionRequirements =
                    fun resourceId periodId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let! (evalPeriod: RawEvaluationPeriodOpParams) =
                                requireEvalPeriodBounds snap (PlanningPeriodId.value periodId) |> TaskResult.ofResult

                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let matchingOrders =
                                allPlans
                                |> List.collect(fun p ->
                                    p.Versions
                                    |> List.filter(fun v ->
                                        v.State = PlanSupply.SupplyPlan.Model.VersionState.Published)
                                    |> List.sortByDescending(fun v -> v.VersionNumber)
                                    |> List.tryHead
                                    |> Option.map(fun v -> v.PlannedOrders)
                                    |> Option.defaultValue [])
                                |> List.filter(fun o ->
                                    o.SupplyType = PlanSupply.SupplyPlan.Model.PlannedSupplyType.Production
                                    && o.AssignedResource = Some resourceId
                                    && Timestamp.value o.DueDate >= evalPeriod.StartUtc
                                    && Timestamp.value o.DueDate < evalPeriod.EndUtc)

                            let! (facts: PlannedProductionRequirementFact list) =
                                matchingOrders
                                |> List.fold
                                    (fun accRes o ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match o.ProductionPriority with
                                            | None ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization
                                                            $"Published production order '{PlannedSupplyOrderId.value o.OrderId}' is missing ProductionPriority."
                                                    )
                                                )
                                            | Some priority ->
                                                Ok(
                                                    {
                                                        RequirementId = PlannedSupplyOrderId.value o.OrderId
                                                        ItemId = o.Item
                                                        Quantity = Quantity.value o.Quantity
                                                        DueDate = o.DueDate
                                                        MaterialAvailableDate = o.ReleaseDate
                                                        ProductionPriority = priority
                                                        DownstreamDependentJobsCount = o.DownstreamDependentJobsCount
                                                    }
                                                    :: acc
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return facts
                        }
                GetResourceAvailabilityFacts =
                    fun resourceId periodId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let resKey = PhysicalResourceId.value resourceId
                            let periodKey = PlanningPeriodId.value periodId
                            let! (calDef, tzInfo) = requireResourceCalendarAndTimeZone snap resKey |> TaskResult.ofResult
                            let! (opRes: RawSupplyResourceOpParams) = requireOpResource resKey |> TaskResult.ofResult
                            let! (evalPeriod: RawEvaluationPeriodOpParams) =
                                requireEvalPeriodBounds snap periodKey |> TaskResult.ofResult

                            let rawShifts =
                                generateShiftWindows calDef tzInfo evalPeriod.StartUtc evalPeriod.EndUtc

                            let! (shifts: (Timestamp * Timestamp) list) =
                                rawShifts
                                |> List.fold
                                    (fun accRes (s, e) ->
                                        match accRes with
                                        | Error err -> Error err
                                        | Ok acc ->
                                            match Timestamp.create s, Timestamp.create e with
                                            | Ok st, Ok et -> Ok((st, et) :: acc)
                                            | Error err, _
                                            | _, Error err ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization $"Shift window timestamp: {err}"
                                                    )
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            let clippedMaint =
                                opParams.MaintenanceWindows
                                |> List.choose(fun mw ->
                                    if
                                        mw.ResourceId = resKey
                                        && mw.EndUtc > evalPeriod.StartUtc
                                        && mw.StartUtc < evalPeriod.EndUtc
                                    then
                                        let s = if mw.StartUtc > evalPeriod.StartUtc then mw.StartUtc else evalPeriod.StartUtc
                                        let e = if mw.EndUtc < evalPeriod.EndUtc then mw.EndUtc else evalPeriod.EndUtc
                                        Some(s, e)
                                    else
                                        None)

                            let! (maintWindows: (Timestamp * Timestamp) list) =
                                clippedMaint
                                |> List.fold
                                    (fun accRes (s, e) ->
                                        match accRes with
                                        | Error err -> Error err
                                        | Ok acc ->
                                            match Timestamp.create s, Timestamp.create e with
                                            | Ok st, Ok et -> Ok((st, et) :: acc)
                                            | Error err, _
                                            | _, Error err ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization
                                                            $"MaintenanceWindow timestamp: {err}"
                                                    )
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            let shiftHours = rawShifts |> List.sumBy(fun (s, e) -> decimal((e - s).TotalHours))
                            let maintHours = clippedMaint |> List.sumBy(fun (s, e) -> decimal((e - s).TotalHours))

                            return
                                Some
                                    {
                                        ResourceId = resourceId
                                        AvailableWorkingShifts = shifts
                                        MaintenanceWindows = maintWindows
                                        NominalRunRateUnitsPerHour = opRes.NominalRunRateUnitsPerHour
                                        BaseCapacityHours = max 0m (shiftHours - maintHours)
                                        MaxOvertimeHours = opRes.MaxOvertimeHours
                                    }
                        }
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
                    fun scopeId periodId ->
                        taskResult {
                            let! (allSchedules:
                                ScheduleProduction.ProductionSchedule.Model.ProductionScheduleAggregate list) =
                                schedRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allSchedules
                                |> List.filter(fun s ->
                                    s.PlanningScopeId = scopeId
                                    && s.PlanningPeriodId = periodId
                                    && s.LifecycleState =
                                        ScheduleProduction.ProductionSchedule
                                            .Model.ProductionScheduleLifecycleState.Active)
                                |> List.map ScheduleProduction.ProductionSchedule.Projection.toActiveScheduleFact
                        }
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
                    fun reqId ->
                        // Spec §8357 / A2: DistributionRequirementReference targets PlannedSupplyType.Transfer orders in Published SupplyPlan.
                        taskResult {
                            let targetKey = DistributionRequirementId.value reqId
                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allPlans
                                |> List.collect(fun p ->
                                    p.Versions
                                    |> List.filter(fun v ->
                                        v.State = PlanSupply.SupplyPlan.Model.VersionState.Published)
                                    |> List.sortByDescending(fun v -> v.VersionNumber)
                                    |> List.tryHead
                                    |> Option.map(fun v -> v.PlannedOrders)
                                    |> Option.defaultValue [])
                                |> List.exists(fun o ->
                                    o.SupplyType = PlanSupply.SupplyPlan.Model.PlannedSupplyType.Transfer
                                    && PlannedSupplyOrderId.value o.OrderId = targetKey)
                        }
                GetTransferRequirement =
                    fun reqId ->
                        // Spec §8357 / A2: read transfer requirement from Published SupplyPlan PlannedSupplyType.Transfer order.
                        taskResult {
                            let targetKey = DistributionRequirementId.value reqId
                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let orderOpt =
                                allPlans
                                |> List.collect(fun p ->
                                    p.Versions
                                    |> List.filter(fun v ->
                                        v.State = PlanSupply.SupplyPlan.Model.VersionState.Published)
                                    |> List.sortByDescending(fun v -> v.VersionNumber)
                                    |> List.tryHead
                                    |> Option.map(fun v -> v.PlannedOrders)
                                    |> Option.defaultValue [])
                                |> List.tryFind(fun o ->
                                    o.SupplyType = PlanSupply.SupplyPlan.Model.PlannedSupplyType.Transfer
                                    && PlannedSupplyOrderId.value o.OrderId = targetKey)

                            match orderOpt with
                            | None -> return None
                            | Some o ->
                                match o.DeploymentPriority with
                                | None ->
                                    return!
                                        TaskResult.fail(
                                            ApplicationError.Infrastructure(
                                                InfrastructureError.Serialization
                                                    $"Published transfer order '{targetKey}' is missing DeploymentPriority."
                                            )
                                        )
                                | Some dp ->
                                    return
                                        Some
                                            {
                                                RequirementId = reqId
                                                Item = o.Item
                                                DestinationLocation = o.Location
                                                RequiredQuantity = o.Quantity
                                                RequiredArrivalDate = o.DueDate
                                                DeploymentPriority = $"%A{dp}"
                                                IsExpedited = o.IsExpedited
                                            }
                        }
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
                    fun scopeId ->
                        taskResult {
                            let! (allRecs:
                                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationAggregate list) =
                                distRecRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allRecs
                                |> List.filter(fun r ->
                                    r.PlanningScopeId = scopeId
                                    && r.LifecycleState =
                                        ManageDistribution.DistributionRecommendation
                                            .Model.DistributionRecommendationLifecycleState.Active)
                                |> List.map
                                    ManageDistribution.DistributionRecommendation
                                        .Projection.toActiveRecommendationFact
                        }
                GetBaselineSupplyFact =
                    fun entityRef ->
                        // A3 ratified routing: open SupplierCommitment (SE-S-050) -> accepted dated SupplyDataRecord (SE-S-010).
                        // IsCriticalPath derives from Published SupplyPlan DownstreamDependentJobsCount > 0 or shortfall on the item;
                        // BufferDays derives from SupplyOperationalParameters.GracePeriodDays.
                        taskResult {
                            let! (allCommits:
                                CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitment list) =
                                supCommitRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let matchingCommitOpt =
                                allCommits
                                |> List.filter(fun c ->
                                    c.CurrentState <>
                                        CollaborateWithSuppliers.SupplierCommitment
                                            .Model.SupplierCommitmentState.Rejected
                                    && (SupplierId.value c.SupplierId = entityRef
                                        || SupplierCommitmentId.value c.CommitmentId = entityRef))
                                |> List.sortByDescending(fun c -> Timestamp.value c.RequestTimestamp)
                                |> List.tryHead

                            let! baselineCandidateOpt =
                                match matchingCommitOpt with
                                | Some c ->
                                    let date = c.CommittedDate |> Option.defaultValue c.RequestedDate
                                    let qty = c.CommittedQuantity |> Option.defaultValue c.RequestedQuantity
                                    TaskResult.return'(Some(c.ItemId, date, Quantity.value qty))
                                | None ->
                                    taskResult {
                                        let! (allRecords: UnderstandSupply.SupplyDataRecord.Model.SupplyDataRecord list) =
                                            recRepo.GetAll()
                                            |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                                        return
                                            allRecords
                                            |> List.choose(fun r ->
                                                let isOrder =
                                                    match r.SupplyType with
                                                    | SupplyType.PurchaseOrder
                                                    | SupplyType.ProductionOrder
                                                    | SupplyType.Transfer -> true
                                                    | SupplyType.Inventory
                                                    | SupplyType.SupplierCommitment -> false

                                                let matchesRef =
                                                    SupplyDataRecordId.value r.RecordId = entityRef
                                                    || r.OrderIdentifier = Some entityRef
                                                    || r.CommitmentIdentifier = Some entityRef

                                                match r.ExpectedDeliveryDate with
                                                | Some expDate when
                                                    isOrder
                                                    && r.LifecycleState =
                                                        UnderstandSupply.SupplyDataRecord.Model.Accepted
                                                    && matchesRef
                                                    ->
                                                    Some(r.ObservationTime, r.Item, expDate, Quantity.value r.Quantity)
                                                | _ -> None)
                                            |> List.sortByDescending(fun (obs, _, _, _) -> Timestamp.value obs)
                                            |> List.tryHead
                                            |> Option.map(fun (_, item, expDate, qty) -> (item, expDate, qty))
                                    }

                            match baselineCandidateOpt with
                            | None -> return None
                            | Some(itemId, baseDate, baseQty) ->
                                let itemKey = ItemId.value itemId
                                let! (opItem: RawSupplyItemOpParams) = requireOpItem itemKey |> TaskResult.ofResult

                                let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                    planRepo.GetAll()
                                    |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                                let publishedVersions =
                                    allPlans
                                    |> List.choose(fun p ->
                                        p.Versions
                                        |> List.filter(fun v ->
                                            v.State = PlanSupply.SupplyPlan.Model.VersionState.Published)
                                        |> List.sortByDescending(fun v -> v.VersionNumber)
                                        |> List.tryHead)

                                let isCriticalPath =
                                    publishedVersions
                                    |> List.exists(fun v ->
                                        (v.PlannedOrders
                                         |> List.exists(fun o ->
                                             o.Item = itemId && o.DownstreamDependentJobsCount > 0))
                                        || (v.ProjectedShortfalls |> List.exists(fun s -> s.Item = itemId)))

                                return
                                    Some
                                        {
                                            EntityReference = entityRef
                                            CommittedDeliveryDate = baseDate
                                            CommittedQuantity = baseQty
                                            IsCriticalPath = isCriticalPath
                                            BufferDays = opItem.GracePeriodDays
                                        }
                        }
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
                    fun scopeId _horizon periodId ->
                        taskResult {
                            let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                            let periodKey = EvaluationPeriodId.value periodId
                            let! (evalPeriod: RawEvaluationPeriodOpParams) =
                                requireEvalPeriodBounds snap periodKey |> TaskResult.ofResult

                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let! (allInvHealth: ManageInventory.InventoryHealth.Model.InventoryHealthAssessment list) =
                                invHealthRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let! (allCapHealth: ManageCapacity.CapacityHealth.Model.CapacityHealthAssessment list) =
                                capHealthRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let! (allSupHealth:
                                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessment list) =
                                supHealthRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let hasPublishedPlan =
                                allPlans
                                |> List.exists(fun p ->
                                    p.PlanningScopeId = scopeId
                                    && p.Versions
                                       |> List.exists(fun v ->
                                           v.State = PlanSupply.SupplyPlan.Model.VersionState.Published))

                            let hasInvHealth =
                                allInvHealth
                                |> List.exists(fun a ->
                                    a.AssessmentScopeId = scopeId
                                    && a.EvaluationPeriodId = periodId
                                    && a.Versions
                                       |> List.exists(fun v ->
                                           v.State = ManageInventory.InventoryHealth.Model.HealthVersionLifecycleState.Published))

                            let hasCapHealth =
                                allCapHealth
                                |> List.exists(fun a ->
                                    a.AssessmentScopeId = scopeId
                                    && a.EvaluationPeriodId = periodId
                                    && a.Versions
                                       |> List.exists(fun v ->
                                           v.State = ManageCapacity.CapacityHealth.Model.HealthVersionLifecycleState.Published))

                            let hasSupHealth =
                                allSupHealth
                                |> List.exists(fun a ->
                                    a.AssessmentScopeId = scopeId
                                    && a.EvaluationPeriodId = periodId
                                    && a.CurrentPublishedVersion.IsSome)

                            return
                                {
                                    HasPublishedSupplyPlan = hasPublishedPlan
                                    HasInventoryHealthAssessment = hasInvHealth
                                    HasCapacityHealthAssessment = hasCapHealth
                                    HasSupplierCollaborationHealthAssessment = hasSupHealth
                                    IsEvaluationPeriodComplete = evalPeriod.EndUtc <= platform.Clock()
                                }
                        }
                GetDimensionalOutcomesForScope =
                    fun scopeId _horizon periodId ->
                        // A3 ratified scope: emit only honestly backed dimensions (Service, Capacity,
                        // Supplier Collaboration, Planning Stability). Unbacked dimensions (Inventory turns,
                        // Procurement/Distribution execution adherence, Sustainability) are omitted so DE-S-091
                        // flags them Unassessed.
                        taskResult {
                            let periodKey = EvaluationPeriodId.value periodId
                            let currentStartOpt =
                                Map.tryFind periodKey opParams.EvaluationPeriods
                                |> Option.map(fun ep -> ep.StartUtc)

                            let! (allQuals:
                                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessment list) =
                                qualRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let priorPublishedVersionOpt =
                                match currentStartOpt with
                                | None -> None
                                | Some curStart ->
                                    allQuals
                                    |> List.choose(fun q ->
                                        if q.PlanningScopeId = scopeId then
                                            let pKey = EvaluationPeriodId.value q.EvaluationPeriodId

                                            match Map.tryFind pKey opParams.EvaluationPeriods,
                                                  q.Versions
                                                  |> List.tryFind(fun v ->
                                                      v.LifecycleState =
                                                          EvaluateSupplyQuality.SupplyQualityAssessment
                                                              .Model.SupplyQualityLifecycleState.Published)
                                                with
                                            | Some ep, Some pubVer when ep.StartUtc < curStart -> Some(ep.StartUtc, pubVer)
                                            | _ -> None
                                        else
                                            None)
                                    |> List.sortByDescending fst
                                    |> List.tryHead
                                    |> Option.map snd

                            let tryPriorMetric (dimName: string) (metricName: string) : decimal option =
                                priorPublishedVersionOpt
                                |> Option.bind(fun v ->
                                    v.DimensionalEvaluations
                                    |> List.tryFind(fun d -> d.DimensionName = dimName))
                                |> Option.bind(fun d ->
                                    d.EvaluatedMetrics
                                    |> List.tryFind(fun m -> m.MetricName = metricName))
                                |> Option.map(fun m -> m.ActualValue)

                            let! (allPlans: PlanSupply.SupplyPlan.Model.SupplyPlan list) =
                                planRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let latestPublishedPlanOpt =
                                allPlans
                                |> List.filter(fun p -> p.PlanningScopeId = scopeId)
                                |> List.collect(fun p ->
                                    p.Versions
                                    |> List.filter(fun v ->
                                        v.State = PlanSupply.SupplyPlan.Model.VersionState.Published))
                                |> List.sortByDescending(fun v -> v.VersionNumber)
                                |> List.tryHead

                            let! (allCapPositions:
                                ManageCapacity.CapacityPosition.Model.CapacityPositionAssessment list) =
                                capPosRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let activeCapPositions =
                                allCapPositions
                                |> List.filter(fun cp ->
                                    cp.LifecycleState =
                                        ManageCapacity.CapacityPosition.Model.PositionLifecycleState.Active)

                            let! (allSupHealth:
                                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessment list) =
                                supHealthRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let supHealthVerOpt =
                                allSupHealth
                                |> List.tryFind(fun sh ->
                                    sh.AssessmentScopeId = scopeId && sh.EvaluationPeriodId = periodId)
                                |> Option.bind(fun sh ->
                                    sh.Versions
                                    |> List.tryFind(fun v ->
                                        v.State =
                                            CollaborateWithSuppliers.SupplierCollaborationHealth
                                                .Model.HealthVersionLifecycleState.Published))

                            let serviceOutcomeOpt =
                                latestPublishedPlanOpt
                                |> Option.map(fun v ->
                                    {
                                        DimensionName = "Service"
                                        IsMandatory = true
                                        Metrics =
                                            [
                                                {
                                                    MetricName = "ServiceLevel"
                                                    ActualValue = Math.Round(v.ServiceLevelAchieved * 100.0m, 2)
                                                    ObjectiveTarget = 95.0m
                                                    StretchTarget = Some 99.0m
                                                    MinimumAcceptable = Some 90.0m
                                                    CriticalThreshold = Some 80.0m
                                                    IsEffectiveness = true
                                                    PriorPeriodValue = tryPriorMetric "Service" "ServiceLevel"
                                                }
                                            ]
                                        EvidenceCompleteness = 1.0m
                                        EvidenceTimeliness = 1.0m
                                        SourceConsistency = 1.0m
                                        SourceReliability = 1.0m
                                        EvidenceReferences = [ SupplyPlanVersionId.value v.VersionId ]
                                    })

                            let stabilityOutcomeOpt =
                                latestPublishedPlanOpt
                                |> Option.map(fun v ->
                                    {
                                        DimensionName = "Planning Stability"
                                        IsMandatory = false
                                        Metrics =
                                            [
                                                {
                                                    MetricName = "PlanStabilityScore"
                                                    ActualValue = Math.Round(v.PlanStabilityScore * 100.0m, 2)
                                                    ObjectiveTarget = 70.0m
                                                    StretchTarget = Some 85.0m
                                                    MinimumAcceptable = Some 50.0m
                                                    CriticalThreshold = Some 30.0m
                                                    IsEffectiveness = false
                                                    PriorPeriodValue =
                                                        tryPriorMetric "Planning Stability" "PlanStabilityScore"
                                                }
                                            ]
                                        EvidenceCompleteness = 1.0m
                                        EvidenceTimeliness = 1.0m
                                        SourceConsistency = 1.0m
                                        SourceReliability = 1.0m
                                        EvidenceReferences = [ SupplyPlanVersionId.value v.VersionId ]
                                    })

                            let capacityOutcomeOpt =
                                if List.isEmpty activeCapPositions then
                                    None
                                else
                                    let conformingCount =
                                        activeCapPositions
                                        |> List.filter(fun cp ->
                                            cp.PolicyCompliance =
                                                ManageCapacity.CapacityPosition.Model.PolicyComplianceStatus.Conforming)
                                        |> List.length

                                    let pct =
                                        Math.Round(
                                            (decimal conformingCount / decimal activeCapPositions.Length) * 100.0m,
                                            2
                                        )

                                    Some
                                        {
                                            DimensionName = "Capacity"
                                            IsMandatory = true
                                            Metrics =
                                                [
                                                    {
                                                        MetricName = "CapacityUtilizationWithinEnvelope"
                                                        ActualValue = pct
                                                        ObjectiveTarget = 90.0m
                                                        StretchTarget = Some 100.0m
                                                        MinimumAcceptable = Some 75.0m
                                                        CriticalThreshold = Some 50.0m
                                                        IsEffectiveness = false
                                                        PriorPeriodValue =
                                                            tryPriorMetric
                                                                "Capacity"
                                                                "CapacityUtilizationWithinEnvelope"
                                                    }
                                                ]
                                            EvidenceCompleteness = 1.0m
                                            EvidenceTimeliness = 1.0m
                                            SourceConsistency = 1.0m
                                            SourceReliability = 1.0m
                                            EvidenceReferences =
                                                activeCapPositions
                                                |> List.map(fun cp -> PhysicalResourceId.value cp.ResourceId)
                                        }

                            let supplierOutcomeOpt =
                                supHealthVerOpt
                                |> Option.bind(fun v ->
                                    if List.isEmpty v.SupplierClassifications then
                                        None
                                    else
                                        let goodCount =
                                            v.SupplierClassifications
                                            |> List.filter(fun (_, cls) ->
                                                cls =
                                                    CollaborateWithSuppliers.SupplierCollaborationHealth
                                                        .Model.SupplierCollaborationHealthClassification.Excellent
                                                || cls =
                                                    CollaborateWithSuppliers.SupplierCollaborationHealth
                                                        .Model.SupplierCollaborationHealthClassification.Good)
                                            |> List.length

                                        let pct =
                                            Math.Round(
                                                (decimal goodCount / decimal v.SupplierClassifications.Length) * 100.0m,
                                                2
                                            )

                                        Some
                                            {
                                                DimensionName = "Supplier Collaboration"
                                                IsMandatory = true
                                                Metrics =
                                                    [
                                                        {
                                                            MetricName = "SupplierHealthRate"
                                                            ActualValue = pct
                                                            ObjectiveTarget = 80.0m
                                                            StretchTarget = Some 95.0m
                                                            MinimumAcceptable = Some 60.0m
                                                            CriticalThreshold = Some 40.0m
                                                            IsEffectiveness = true
                                                            PriorPeriodValue =
                                                                tryPriorMetric
                                                                    "Supplier Collaboration"
                                                                    "SupplierHealthRate"
                                                        }
                                                    ]
                                                EvidenceCompleteness = v.CompletenessRatio
                                                EvidenceTimeliness = 1.0m
                                                SourceConsistency = 1.0m
                                                SourceReliability = 1.0m
                                                EvidenceReferences = v.EvidenceReferences
                                            })

                            return
                                [ serviceOutcomeOpt; capacityOutcomeOpt; supplierOutcomeOpt; stabilityOutcomeOpt ]
                                |> List.choose id
                        }
                GetScopeExceptionPrerequisites =
                    fun scopeId ->
                        // BR-S-271: Active SupplyChangeAssessment (SE-S-090) OR Published SupplyQualityAssessment (SE-S-100) for scope.
                        taskResult {
                            let! (allChanges:
                                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate list) =
                                senseRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let hasChange =
                                allChanges
                                |> List.exists(fun a ->
                                    a.PlanningScopeId = scopeId
                                    && a.LifecycleState =
                                        SenseSupplyChanges.SupplyChangeAssessment
                                            .Model.SupplyChangeLifecycleState.Active)

                            if hasChange then
                                return true
                            else
                                let! (allQuals:
                                    EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessment list) =
                                    qualRepo.GetAll()
                                    |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                                return
                                    allQuals
                                    |> List.exists(fun q ->
                                        q.PlanningScopeId = scopeId && q.CurrentPublishedVersion.IsSome)
                        }
                GetSupplyChangeEvidence =
                    fun scopeId ->
                        taskResult {
                            let! (allChanges:
                                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate list) =
                                senseRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            // Maps AssessmentConfidence DU to DetectSupplyExceptions (BA-S-080) canonical tier boundaries.
                            let mapConfidenceScore =
                                function
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.AssessmentConfidence.Confirmed -> 1.00m
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.AssessmentConfidence.High -> 0.85m
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.AssessmentConfidence.Medium -> 0.60m
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.AssessmentConfidence.Low -> 0.30m
                                | SenseSupplyChanges.SupplyChangeAssessment.Model.AssessmentConfidence.Unconfirmed -> 0.00m

                            return
                                allChanges
                                |> List.filter(fun a ->
                                    a.PlanningScopeId = scopeId
                                    && a.LifecycleState =
                                        SenseSupplyChanges.SupplyChangeAssessment
                                            .Model.SupplyChangeLifecycleState.Active
                                    && a.CurrentEpistemicState <>
                                        SenseSupplyChanges.SupplyChangeAssessment
                                            .Model.ChangeEpistemicState.Resolved)
                                |> List.map(fun a ->
                                    {
                                        AssessmentId = SupplyChangeAssessmentId.value a.AssessmentId
                                        EntityType = $"%A{a.MonitoredEntityType}"
                                        EntityId = a.MonitoredEntityId
                                        ChangeType = $"%A{a.ChangeType}"
                                        EpistemicState = $"%A{a.CurrentEpistemicState}"
                                        Materiality = $"%A{a.Materiality}"
                                        DaysVariance = a.DaysVariance
                                        QuantityVariance = a.QuantityVariance
                                        Confidence = mapConfidenceScore a.AssessmentConfidence
                                        OccurrenceTime = a.OccurrenceTime
                                        StoppageConfirmed = a.StoppageConfirmed
                                    })
                        }
                GetQualityEvidence =
                    fun scopeId ->
                        // A4 ratified breach rule (PO-S-120): ServiceLevel < 95.0m or OverallClassification Poor/Critical,
                        // ordered across published EvaluationPeriods by StartUtc. Returns None if no published assessment
                        // carries a ServiceLevel metric (refusing fabricated 0m/100m).
                        taskResult {
                            let! (allQuals:
                                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessment list) =
                                qualRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let scopePublished =
                                allQuals
                                |> List.choose(fun q ->
                                    if q.PlanningScopeId = scopeId then
                                        q.Versions
                                        |> List.tryFind(fun v ->
                                            v.LifecycleState =
                                                EvaluateSupplyQuality.SupplyQualityAssessment
                                                    .Model.SupplyQualityLifecycleState.Published)
                                        |> Option.map(fun pubVer -> (q, pubVer))
                                    else
                                        None)

                            if List.isEmpty scopePublished then
                                return None
                            else
                                let! (ordered:
                                    (DateTimeOffset *
                                     EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessment *
                                     EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentVersion) list) =
                                    scopePublished
                                    |> List.fold
                                        (fun accRes (q, pubVer) ->
                                            match accRes with
                                            | Error e -> Error e
                                            | Ok acc ->
                                                let pKey = EvaluationPeriodId.value q.EvaluationPeriodId

                                                match Map.tryFind pKey opParams.EvaluationPeriods with
                                                | None ->
                                                    Error(
                                                        ApplicationError.Domain(
                                                            DomainError.notFound(
                                                                "SupplyOperationalParameters.EvaluationPeriod",
                                                                pKey
                                                            )
                                                        )
                                                    )
                                                | Some ep -> Ok((ep.StartUtc, q, pubVer) :: acc))
                                        (Ok [])
                                    |> Result.map(List.sortByDescending(fun (startUtc, _, _) -> startUtc))
                                    |> TaskResult.ofResult

                                let tryServiceLevel
                                    (v:
                                        EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentVersion)
                                    =
                                    v.DimensionalEvaluations
                                    |> List.tryFind(fun d ->
                                        d.Dimension =
                                            EvaluateSupplyQuality.SupplyQualityAssessment
                                                .Model.QualityDimensionType.Service)
                                    |> Option.bind(fun d ->
                                        d.EvaluatedMetrics
                                        |> List.tryFind(fun m -> m.MetricName = "ServiceLevel"))
                                    |> Option.map(fun m -> m.ActualValue)

                                let serviceLevels =
                                    ordered |> List.choose(fun (_, _, v) -> tryServiceLevel v)

                                match serviceLevels with
                                | [] -> return None
                                | sls ->
                                    let isBreach
                                        (v:
                                            EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentVersion)
                                        =
                                        let overallCls = v.OverallQuality.OverallClassification

                                        overallCls =
                                            EvaluateSupplyQuality.SupplyQualityAssessment
                                                .Model.QualityClassification.Poor
                                        || overallCls =
                                            EvaluateSupplyQuality.SupplyQualityAssessment
                                                .Model.QualityClassification.Critical
                                        || (tryServiceLevel v |> Option.exists(fun sl -> sl < 95.0m))

                                    let consecutiveBreaches =
                                        ordered |> List.takeWhile(fun (_, _, v) -> isBreach v) |> List.length

                                    let _, latestQ, latestV = List.head ordered

                                    return
                                        Some
                                            {
                                                AssessmentId =
                                                    SupplyQualityAssessmentId.value latestQ.AssessmentId
                                                PlanningScopeId = scopeId
                                                OverallClassification =
                                                    $"%A{latestV.OverallQuality.OverallClassification}"
                                                OverallScore = latestV.OverallQuality.OverallScore
                                                OverallConfidence = $"%A{latestV.OverallQuality.OverallConfidence}"
                                                ConsecutiveBreachCount = consecutiveBreaches
                                                LowestServiceLevel = List.min sls
                                            }
                        }
                GetOperationalEvidence =
                    fun scopeId ->
                        // A4 ratified evidence aggregation: scoped SE-S-030/SE-S-040/SE-S-052 + SupplierOperationalParameters.IsCriticalEntity.
                        // ResourceUtilization and SupplierOtifPercent are explicitly normalized to percentages (x100m) for PO-S-120 thresholds.
                        taskResult {
                            let! (allInvPos: ManageInventory.InventoryPosition.Model.InventoryPositionAssessment list) =
                                invPosRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let! (allInvPol: ManageInventory.InventoryPolicy.Model.InventoryPolicyAssignment list) =
                                invPolRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let polSafetyByItemLoc =
                                allInvPol
                                |> List.map(fun (pol: ManageInventory.InventoryPolicy.Model.InventoryPolicyAssignment) ->
                                    ((pol.Item, pol.Location), Quantity.value pol.Parameters.SafetyStockQuantity))
                                |> Map.ofList

                            let! (invFacts: OperationalPositionEvidenceFact list) =
                                allInvPos
                                |> List.filter(fun p ->
                                    p.PlanningScopeId = scopeId
                                    && p.LifecycleState =
                                        ManageInventory.InventoryPosition.Model.PositionLifecycleState.Active)
                                |> List.fold
                                    (fun accRes p ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            let itemKey = ItemId.value p.Item

                                            match requireOpItem itemKey with
                                            | Error e -> Error e
                                            | Ok opItem ->
                                                let safetyStock =
                                                    polSafetyByItemLoc
                                                    |> Map.tryFind (p.Item, p.Location)
                                                    |> Option.defaultValue opItem.SafetyStockQty

                                                Ok(
                                                    {
                                                        EntityType = "Item"
                                                        EntityId = $"{itemKey}@{LocationId.value p.Location}"
                                                        OnHand = Quantity.value p.OnHandQuantity
                                                        SafetyStock = safetyStock
                                                        DaysOfSupply = p.DaysOfSupply
                                                        ResourceUtilization = 0m
                                                        MaxPlannedCapacity = 0m
                                                        IsBottleneck = false
                                                        SupplierOtifPercent = 100m
                                                        ConsecutiveUnderperformanceMonths = 0
                                                        IsCriticalEntity = opItem.IsCriticalEntity
                                                    }
                                                    :: acc
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            let! (allCapPos: ManageCapacity.CapacityPosition.Model.CapacityPositionAssessment list) =
                                capPosRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let! (allCapHealth: ManageCapacity.CapacityHealth.Model.CapacityHealthAssessment list) =
                                capHealthRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let orderedCapHealth =
                                allCapHealth
                                |> List.choose(fun ch ->
                                    if ch.AssessmentScopeId = scopeId then
                                        let pKey = EvaluationPeriodId.value ch.EvaluationPeriodId

                                        match Map.tryFind pKey opParams.EvaluationPeriods,
                                              ch.Versions
                                              |> List.tryFind(fun v ->
                                                  v.State =
                                                      ManageCapacity.CapacityHealth
                                                          .Model.HealthVersionLifecycleState.Published)
                                            with
                                        | Some ep, Some pubVer -> Some(ep.StartUtc, pubVer)
                                        | _ -> None
                                    else
                                        None)
                                |> List.sortByDescending fst
                                |> List.map snd

                            let! (capFacts: OperationalPositionEvidenceFact list) =
                                allCapPos
                                |> List.filter(fun cp ->
                                    cp.PlanningScopeId = scopeId
                                    && cp.LifecycleState =
                                        ManageCapacity.CapacityPosition.Model.PositionLifecycleState.Active)
                                |> List.fold
                                    (fun accRes cp ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            let resKey = PhysicalResourceId.value cp.ResourceId

                                            match requireOpResource resKey with
                                            | Error e -> Error e
                                            | Ok opRes ->
                                                let consecOverloads =
                                                    orderedCapHealth
                                                    |> List.takeWhile(fun v ->
                                                        List.contains cp.ResourceId v.BindingConstraints
                                                        || List.contains cp.ResourceId v.ChronicOverloadResources)
                                                    |> List.length

                                                Ok(
                                                    {
                                                        EntityType = "PhysicalResource"
                                                        EntityId = resKey
                                                        OnHand = 0m
                                                        SafetyStock = 0m
                                                        DaysOfSupply = 999m
                                                        ResourceUtilization = Math.Round(cp.EffectiveUtilization * 100.0m, 2)
                                                        MaxPlannedCapacity = cp.OperatingEnvelope.MaxPlannedCapacity
                                                        IsBottleneck =
                                                            cp.BottleneckStatus =
                                                                BottleneckAssessmentStatus.CurrentBottleneck
                                                        SupplierOtifPercent = 100m
                                                        ConsecutiveUnderperformanceMonths = consecOverloads
                                                        IsCriticalEntity = opRes.IsCriticalEntity
                                                    }
                                                    :: acc
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            let! (allSupHealth:
                                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessment list) =
                                supHealthRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let orderedSupHealth =
                                allSupHealth
                                |> List.choose(fun sh ->
                                    if sh.AssessmentScopeId = scopeId then
                                        let pKey = EvaluationPeriodId.value sh.EvaluationPeriodId

                                        match Map.tryFind pKey opParams.EvaluationPeriods,
                                              sh.Versions
                                              |> List.tryFind(fun v ->
                                                  v.State =
                                                      CollaborateWithSuppliers.SupplierCollaborationHealth
                                                          .Model.HealthVersionLifecycleState.Published)
                                            with
                                        | Some ep, Some pubVer -> Some(ep.StartUtc, pubVer)
                                        | _ -> None
                                    else
                                        None)
                                |> List.sortByDescending fst
                                |> List.map snd

                            let! (supFacts: OperationalPositionEvidenceFact list) =
                                opParams.Suppliers
                                |> List.filter(fun s -> s.IsApproved)
                                |> List.fold
                                    (fun accRes s ->
                                        match accRes with
                                        | Error e -> Error e
                                        | Ok acc ->
                                            match SupplierId.create s.SupplierId with
                                            | Error e ->
                                                Error(
                                                    ApplicationError.Infrastructure(
                                                        InfrastructureError.Serialization
                                                            $"SupplyOperationalParameters invalid SupplierId '{s.SupplierId}': {e}"
                                                    )
                                                )
                                            | Ok supId ->
                                                let consecUnder =
                                                    orderedSupHealth
                                                    |> List.takeWhile(fun v ->
                                                        v.SupplierClassifications
                                                        |> List.exists(fun (sid, cls) ->
                                                            sid = supId
                                                            && (cls =
                                                                    CollaborateWithSuppliers.SupplierCollaborationHealth
                                                                        .Model.SupplierCollaborationHealthClassification.NeedsImprovement
                                                                || cls =
                                                                    CollaborateWithSuppliers.SupplierCollaborationHealth
                                                                        .Model.SupplierCollaborationHealthClassification.AtRisk)))
                                                    |> List.length

                                                Ok(
                                                    {
                                                        EntityType = "Supplier"
                                                        EntityId = s.SupplierId
                                                        OnHand = 0m
                                                        SafetyStock = 0m
                                                        DaysOfSupply = 999m
                                                        ResourceUtilization = 0m
                                                        MaxPlannedCapacity = 0m
                                                        IsBottleneck = false
                                                        SupplierOtifPercent = Math.Round(s.HistoricalOTIF * 100.0m, 2)
                                                        ConsecutiveUnderperformanceMonths = consecUnder
                                                        IsCriticalEntity = s.IsCriticalEntity
                                                    }
                                                    :: acc
                                                ))
                                    (Ok [])
                                |> Result.map List.rev
                                |> TaskResult.ofResult

                            return invFacts @ capFacts @ supFacts
                        }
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

        // 3. Manage Inventory (CA-S-003; invPolRepo hoisted above ports for S22)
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

        // 4. Manage Capacity (CA-S-004; capPosRepo hoisted above ports for S16)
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

        // 8. Manage Distribution (CA-S-008; distRecRepo hoisted above ports for S14 local read model)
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
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "SenseSupplyChanges")

        runtime.RegisterStop(fun _ -> task { senseCtx.Dispose() })

        // 10. Evaluate Supply Quality (CA-S-010; qualRepo hoisted above ports for BR-S-271 GetScopeExceptionPrerequisites)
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
