/// Opaque Bounded-Context Hosting Boundary for Medhavi.Demand.
/// Owns DemandPolicyStore, DemandStatistics, cross-capability wiring, and flat DemandModuleApi ACL.
/// Zero internal Contexts, Policies, Models, or SemanticModel ID parsers leak to Medhavi.Nexus.
module Medhavi.Demand.Module

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand

type DemandConfig =
    {
        EntityBusinessAttributesDocumentKey: string
        DefaultPlanningScopeId: string
        DefaultLocationId: string
        DefaultItemId: string
    }

type private RawEntityBusinessAttributeRecord =
    {
        EntityType: string
        EntityId: string
        RevenueContribution: decimal
        StrategicImportance: decimal
        RiskExposure: decimal
        ContractualObligation: decimal
    }

type private RawEntityBusinessAttributesDocument =
    {
        SourceSystem: string
        AsOfUtc: DateTimeOffset
        Records: RawEntityBusinessAttributeRecord list
    }

type private ValidatedEntityBusinessAttributes =
    {
        SourceSystem: string
        AsOfUtc: DateTimeOffset
        RecordsByKey: Map<string * string, RawEntityBusinessAttributeRecord>
    }

let private validateEntityBusinessAttributes
    (doc: RawEntityBusinessAttributesDocument)
    : Result<ValidatedEntityBusinessAttributes, string list> =
    let blankErr =
        if String.IsNullOrWhiteSpace doc.SourceSystem then
            [ "SourceSystem cannot be empty." ]
        else
            []

    let dateErr =
        if doc.AsOfUtc = DateTimeOffset.MinValue then
            [ "AsOfUtc is missing or invalid." ]
        else
            []

    let recordsNullErr =
        if isNull(box doc.Records) then
            [ "Records section is missing or null." ]
        else
            []

    if not(List.isEmpty recordsNullErr) then
        Error(blankErr @ dateErr @ recordsNullErr)
    else
        let dupErrors =
            doc.Records
            |> List.countBy(fun r -> (r.EntityType, r.EntityId))
            |> List.choose(fun ((et, eid), count) ->
                if count > 1 then
                    Some $"Duplicate EntityBusinessAttributes key '({et}, {eid})' ({count} occurrences)."
                else
                    None)

        let rowErrors =
            doc.Records
            |> List.collect(fun r ->
                let p = $"EntityBusinessAttributes ({r.EntityType}, {r.EntityId})"

                [
                    if r.EntityType <> "Item" && r.EntityType <> "Customer" then
                        yield $"{p}: EntityType must be 'Item' or 'Customer'."
                    if String.IsNullOrWhiteSpace r.EntityId then
                        yield $"{p}: EntityId cannot be empty."
                    if r.RevenueContribution < 0m then
                        yield $"{p}: RevenueContribution must be >= 0, got {r.RevenueContribution}."
                    if r.StrategicImportance < 0m || r.StrategicImportance > 10m then
                        yield $"{p}: StrategicImportance must be in [0, 10], got {r.StrategicImportance}."
                    if r.RiskExposure < 0m || r.RiskExposure > 10m then
                        yield $"{p}: RiskExposure must be in [0, 10], got {r.RiskExposure}."
                    if r.ContractualObligation < 0m || r.ContractualObligation > 10m then
                        yield $"{p}: ContractualObligation must be in [0, 10], got {r.ContractualObligation}."
                ])

        let allErrors = blankErr @ dateErr @ dupErrors @ rowErrors

        if not(List.isEmpty allErrors) then
            Error allErrors
        else
            Ok
                {
                    SourceSystem = doc.SourceSystem.Trim()
                    AsOfUtc = doc.AsOfUtc
                    RecordsByKey = doc.Records |> List.map(fun r -> ((r.EntityType, r.EntityId), r)) |> Map.ofList
                }

type private MdSnapshotMsg =
    | MdSet of MasterDataCatalogPublishedNotification
    | MdTryGet of AsyncReplyChannel<MasterDataCatalogPublishedNotification option>
    | MdStop of AsyncReplyChannel<unit>

type private PictureMsg =
    | PicSet of EnterprisePicturePublishedNotification
    | PicTryGet of PlanningScopeId * AsyncReplyChannel<EnterprisePicturePublishedNotification option>
    | PicStop of AsyncReplyChannel<unit>

let private createLocalMasterDataReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>

    let agent =
        MailboxProcessor<MdSnapshotMsg>.Start(fun inbox ->
            let rec loop (current: MasterDataCatalogPublishedNotification option) =
                async {
                    match! inbox.Receive() with
                    | MdStop ch ->
                        ch.Reply()
                        return ()
                    | MdSet snap ->
                        let next =
                            match current with
                            | Some prev when prev.CatalogVersion > snap.CatalogVersion -> current
                            | _ -> Some snap

                        return! loop next
                    | MdTryGet ch ->
                        ch.Reply current
                        return! loop current
                }

            loop None)

    let applyEnv (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = MasterDataNotificationContracts.catalogPublished.NotificationId then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(MdSet snap)
                Ok()
            | Error err -> Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BN-M-001: {err}"))
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Demand.MasterDataSnapshot"
            (SubscriptionMode.Stream "category-MasterDataCatalogSnapshot")
            (fun env -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply MdStop |> Async.StartAsTask)

    fun () ->
        task {
            match! agent.PostAndAsyncReply MdTryGet |> Async.StartAsTask with
            | Some snap -> return Ok(Some snap)
            | None ->
                match!
                    platform.EventTransport.ReadStream
                        "category-MasterDataCatalogSnapshot"
                        None
                        None
                        CancellationToken.None
                with
                | Error err -> return Error(ApplicationError.Infrastructure err)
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
                        let! snapOpt = agent.PostAndAsyncReply MdTryGet |> Async.StartAsTask
                        return Ok snapOpt
        }

let private createLocalPictureReader (runtime: ModuleRuntime.ModuleRuntime) =
    let codec = Medhavi.Foundation.Codec.json<EnterprisePicturePublishedNotification>

    let agent =
        MailboxProcessor<PictureMsg>.Start(fun inbox ->
            let rec loop (state: Map<PlanningScopeId, EnterprisePicturePublishedNotification>) =
                async {
                    match! inbox.Receive() with
                    | PicStop ch ->
                        ch.Reply()
                        return ()
                    | PicSet notif ->
                        let next =
                            match Map.tryFind notif.PlanningScopeId state with
                            | Some prev when prev.Version > notif.Version -> state
                            | _ -> Map.add notif.PlanningScopeId notif state

                        return! loop next
                    | PicTryGet(scopeId, ch) ->
                        ch.Reply(Map.tryFind scopeId state)
                        return! loop state
                }

            loop Map.empty)

    let _sub =
        runtime.RegisterDeferredSubscription "Demand.EnterprisePictureSnapshot" SubscriptionMode.All (fun env ->
            if env.Envelope.EventType = ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id then
                match codec.Decode env.Envelope.DataJson with
                | Ok notif ->
                    agent.Post(PicSet notif)
                    Task.FromResult(Ok())
                | Error err ->
                    Task.FromResult(
                        Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BN-C-001: {err}"))
                    )
            else
                Task.FromResult(Ok()))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply PicStop |> Async.StartAsTask)

    fun (scopeId: PlanningScopeId) -> agent.PostAndAsyncReply(fun ch -> PicTryGet(scopeId, ch)) |> Async.StartAsTask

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
    (config: DemandConfig)
    (platform: PlatformEnvironment)
    : TaskResult<HostedModule<DemandModuleApi>, StartupError> =
    taskResult {
        let moduleName = "Demand"

        if String.IsNullOrWhiteSpace config.EntityBusinessAttributesDocumentKey then
            return!
                TaskResult.fail(
                    StartupError.InvalidConfiguration(
                        moduleName,
                        "EntityBusinessAttributesDocumentKey cannot be empty."
                    )
                )

        let attrDocKey = config.EntityBusinessAttributesDocumentKey.Trim()

        let! (attrRawOpt: string option) =
            platform.ReadOnlyDocs.ReadDocument attrDocKey CancellationToken.None
            |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure(moduleName, pf))

        let! (attrRawJson: string) =
            match attrRawOpt with
            | Some json -> TaskResult.return' json
            | None ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(
                        moduleName,
                        [
                            $"Required entity business attributes document '{attrDocKey}' was not found."
                        ]
                    )
                )

        let! (bizAttrs: ValidatedEntityBusinessAttributes) =
            match Medhavi.Foundation.Codec.json<RawEntityBusinessAttributesDocument>.Decode attrRawJson with
            | Error decErr ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(moduleName, [ $"Invalid JSON in '{attrDocKey}': {decErr}" ])
                )
            | Ok parsed when isNull(box parsed) ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(moduleName, [ $"Document '{attrDocKey}' deserialized to null." ])
                )
            | Ok parsed ->
                match validateEntityBusinessAttributes parsed with
                | Ok validated -> TaskResult.return' validated
                | Error errs -> TaskResult.fail(StartupError.InvalidReferenceData(moduleName, errs))

        let! (_: PlanningScopeId) =
            PlanningScopeId.create config.DefaultPlanningScopeId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration(moduleName, $"Invalid DefaultPlanningScopeId: {e}"))
            |> TaskResult.ofResult

        let! (_: LocationId) =
            LocationId.create config.DefaultLocationId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration(moduleName, $"Invalid DefaultLocationId: {e}"))
            |> TaskResult.ofResult

        let! (_: ItemId) =
            ItemId.create config.DefaultItemId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration(moduleName, $"Invalid DefaultItemId: {e}"))
            |> TaskResult.ofResult

        let runtime = ModuleRuntime.createModuleRuntime moduleName platform
        let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext moduleName
        let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>
        let getMasterData = createLocalMasterDataReader runtime platform
        let getPicture = createLocalPictureReader runtime

        // Demand owns its policy store via opaque PolicyStorageOps (moved out of Medhavi.Nexus).
        let! (policyStore: DemandPolicyStore.DemandPolicyStoreInstance) =
            DemandPolicyStore.create platform.PolicyStorage platform.Clock CancellationToken.None

        runtime.RegisterStop policyStore.Stop
        let readers = policyStore.Readers

        let mapAppStartup (_cap: string) (err: ApplicationError) = StartupError.InfrastructureFailure(moduleName, err)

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

        // Demand owns its own aggregate repos; hoist obsRepo, dmRepo, ivRepo, fcRepo, eqRepo, segRepo, and priRepo above basePorts for local read models (no circular deps).
        let obsRepo =
            ModuleRuntime.createRepo<
                UnderstandDemand.DemandObservation.Model.DemandObservation,
                DemandObservationId,
                UnderstandDemand.DemandObservation.Model.ObservationEvent
             >
                runtime

        let ivRepo =
            ModuleRuntime.createRepo<
                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpact,
                DemandInterventionImpactId,
                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpactEvent
             >
                runtime

        let fcRepo =
            ModuleRuntime.createRepo<
                ForecastDemand.ForecastPublication.Model.ForecastPublication,
                ForecastPublicationId,
                ForecastDemand.ForecastPublication.Model.ForecastPublicationEvent
             >
                runtime

        let eqRepo =
            ModuleRuntime.createRepo<
                EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityAssessment,
                ForecastQualityAssessmentId,
                EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityEvent
             >
                runtime

        let dmRepo =
            ModuleRuntime.createRepo<Medhavi.SemanticModel.Demand, DemandId, DemandManagement.Model.DemandEvent> runtime

        let segRepo =
            ModuleRuntime.createRepo<
                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationAssignment,
                PlanningClassificationAssignmentId,
                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationEvent
             >
                runtime

        let priRepo =
            ModuleRuntime.createRepo<
                PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityAssignment,
                PlanningPriorityAssignmentId,
                PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityEvent
             >
                runtime

        let lookupBusinessAttribute
            (selector: RawEntityBusinessAttributeRecord -> decimal)
            (entityType: string)
            (entityId: string)
            : TaskResult<decimal option, ApplicationError> =
            taskResult {
                if entityType <> "Item" && entityType <> "Customer" then
                    return!
                        TaskResult.fail(
                            ApplicationError.Domain(
                                DomainError.validation
                                    $"Unsupported EntityType '{entityType}' for business attributes (expected 'Item' or 'Customer')."
                            )
                        )
                else
                    let! (snap: MasterDataCatalogPublishedNotification) = requireMd()

                    let exists =
                        match entityType with
                        | "Item" -> snap.Catalog.Items |> List.exists(fun i -> i.Id = entityId)
                        | _ -> snap.Catalog.Customers |> List.exists(fun c -> c.Id = entityId)

                    if not exists then
                        return! TaskResult.fail(ApplicationError.Domain(DomainError.notFound(entityType, entityId)))
                    else
                        return Map.tryFind (entityType, entityId) bizAttrs.RecordsByKey |> Option.map selector
            }

        // Cross-BC ports backed by autonomous local BN-M-001 & BN-C-001 replicated read models + Demand Tier 3 business attributes.
        let basePorts: DemandPorts =
            {
                IsItemExists =
                    fun id ->
                        taskResult {
                            let! snap = requireMd()
                            let key = ItemId.value id
                            return snap.Catalog.Items |> List.exists(fun i -> i.Id = key)
                        }
                IsLocationExists =
                    fun id ->
                        taskResult {
                            let! snap = requireMd()
                            let key = LocationId.value id
                            return snap.Catalog.Locations |> List.exists(fun l -> l.Id = key)
                        }
                IsPlanningScopeExists =
                    fun id ->
                        taskResult {
                            let! snap = requireMd()
                            let key = PlanningScopeId.value id
                            return snap.Catalog.PlanningScopes |> List.exists(fun s -> s.Id = key)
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
                GetHistoricalObservations =
                    fun scopeId lookbackWindow asOf ->
                        // Note: SE-D-001 DemandObservation is enterprise-wide (has no PlanningScopeId);
                        // validate scope exists in BN-M-001 v3 and filter strictly to Accepted observations within [asOf - lookbackWindow, asOf].
                        taskResult {
                            if lookbackWindow <= TimeSpan.Zero then
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Validation
                                            [ ("LookbackWindow", "Lookback window must be strictly positive.") ]
                                    )
                            else
                                let! (snap: MasterDataCatalogPublishedNotification) = requireMd()
                                let scopeKey = PlanningScopeId.value scopeId

                                if not(snap.Catalog.PlanningScopes |> List.exists(fun s -> s.Id = scopeKey)) then
                                    return!
                                        TaskResult.fail(
                                            ApplicationError.Domain(DomainError.notFound("PlanningScope", scopeKey))
                                        )
                                else
                                    let! (cutoff: Timestamp) =
                                        (Timestamp.value asOf).Subtract lookbackWindow
                                        |> Timestamp.create
                                        |> Result.mapError(fun e ->
                                            ApplicationError.Validation [ ("LookbackWindow", $"{e}") ])
                                        |> TaskResult.ofResult

                                    let! (allObs: UnderstandDemand.DemandObservation.Model.DemandObservation list) =
                                        obsRepo.GetAll()
                                        |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                                    return
                                        allObs
                                        |> List.filter(fun o ->
                                            o.LifecycleState =
                                                UnderstandDemand.DemandObservation.Model
                                                    .ObservationLifecycleState.Accepted
                                            && o.BusinessTime >= cutoff
                                            && o.BusinessTime <= asOf)
                                        |> List.sortBy(fun o -> o.BusinessTime)
                                        |> List.map(fun o ->
                                            {
                                                ObservationId = o.ObservationId
                                                Item = o.Item
                                                Location = o.Location
                                                Quantity = o.Quantity
                                                BusinessTime = o.BusinessTime
                                            })
                        }
                GetPublishedDemands =
                    fun scopeId ->
                        task {
                            match! getPicture scopeId with
                            | Some pic -> return Ok(pic.Version, pic.DemandReferences)
                            | None ->
                                return
                                    Error(
                                        ApplicationError.Domain(
                                            DomainError.notFound("EnterprisePicture", PlanningScopeId.value scopeId)
                                        )
                                    )
                        }
                GetRevenueContribution = lookupBusinessAttribute(fun r -> r.RevenueContribution)
                GetStrategicImportance = lookupBusinessAttribute(fun r -> r.StrategicImportance)
                GetRiskExposure = lookupBusinessAttribute(fun r -> r.RiskExposure)
                GetContractualObligation = lookupBusinessAttribute(fun r -> r.ContractualObligation)
                GetExpectedDataCount =
                    fun _ fromTime toTime ->
                        task {
                            let span = (Timestamp.value toTime) - (Timestamp.value fromTime)
                            return max 1 (int span.TotalDays)
                        }
                GetPictureDemandFacts =
                    fun scopeId ->
                        taskResult {
                            match! getPicture scopeId with
                            | None -> return { PictureVersion = 0; Demands = [] }
                            | Some pic ->
                                let! (factResults: Result<PictureDemandFact option, ApplicationError> array) =
                                    pic.DemandReferences
                                    |> List.map(fun demandId ->
                                        task {
                                            match! dmRepo.Get demandId with
                                            | Error repoErr ->
                                                return
                                                    Error(
                                                        ApplicationError.Infrastructure(
                                                            InfrastructureError.Database
                                                                $"Demand.Get('{DemandId.value demandId}'): %A{repoErr}"
                                                        )
                                                    )
                                            | Ok(Some(d: Medhavi.SemanticModel.Demand)) ->
                                                return
                                                    Ok(
                                                        Some
                                                            {
                                                                DemandId = d.Id
                                                                Item = d.Item
                                                                Location = d.Location
                                                                Quantity = d.Quantity
                                                                NeedWindowPreferred = d.NeedWindow.Preferred
                                                                NeedWindowLatest = d.NeedWindow.LatestAcceptable
                                                            }
                                                    )
                                            | Ok None -> return Ok None
                                        })
                                    |> Task.WhenAll
                                    |> TaskResult.ofTaskValue

                                let! (facts: PictureDemandFact list) =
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

                                return
                                    {
                                        PictureVersion = pic.Version
                                        Demands = facts
                                    }
                        }
                GetBaseline = fun _ _ -> TaskResult.return' None
                IsHighPriority =
                    fun itemId ->
                        taskResult {
                            let! (allAssignments:
                                PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityAssignment list) =
                                priRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let key = ItemId.value itemId

                            let matching =
                                allAssignments
                                |> List.filter(fun a ->
                                    a.EntityType = PrioritizeDemand.PlanningPriorityAssignment.Model.EntityType.Item
                                    && a.EntityId = key)

                            match matching with
                            | [] ->
                                // BR-D-310: missing priority evidence defaults to Unclassified (not high/critical)
                                return false
                            | [ single ] ->
                                return
                                    single.CurrentPriority =
                                        PrioritizeDemand.PlanningPriorityAssignment.Model.PriorityLevel.Critical
                                    || single.CurrentPriority =
                                        PrioritizeDemand.PlanningPriorityAssignment.Model.PriorityLevel.High
                            | _ ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(
                                            DomainError.conflict
                                                $"Multiple PlanningPriorityAssignment records found for Item '{key}'."
                                        )
                                    )
                        }
                GetAnalogItem =
                    fun itemId ->
                        taskResult {
                            let! (allClassifications:
                                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationAssignment list) =
                                segRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let key = ItemId.value itemId

                            let withAnalog =
                                allClassifications
                                |> List.filter(fun c ->
                                    c.EntityType = SegmentDemand.PlanningClassificationAssignment.Model.EntityType.Item
                                    && c.EntityId = key
                                    && c.AnalogItemReference.IsSome)

                            match withAnalog with
                            | [] -> return None
                            | items ->
                                let latestTs = items |> List.map(fun c -> c.LastUpdated) |> List.max

                                let latestDistinctAnalogs =
                                    items
                                    |> List.filter(fun c -> c.LastUpdated = latestTs)
                                    |> List.choose(fun c -> c.AnalogItemReference)
                                    |> List.distinct

                                match latestDistinctAnalogs with
                                | [ analog ] -> return Some analog
                                | [] -> return None
                                | _ ->
                                    return!
                                        TaskResult.fail(
                                            ApplicationError.Domain(
                                                DomainError.conflict
                                                    $"Conflicting AnalogItemReference values for Item '{key}' at {Timestamp.value latestTs:O}."
                                            )
                                        )
                        }
                IsScenarioAdjustmentActive =
                    fun _ -> unratifiedPort "IsScenarioAdjustmentActive" "O3 Scenario ratification"
                TryGetLatestForecastAgeHours =
                    fun itemId locId asOf ->
                        taskResult {
                            let! (pubs: ForecastDemand.ForecastPublication.Model.ForecastPublication list) =
                                fcRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let matchingTimes =
                                pubs
                                |> List.choose(fun p ->
                                    if
                                        p.CurrentState
                                        <> ForecastDemand.ForecastPublication.Model.ForecastPublicationState.Published
                                    then
                                        None
                                    else
                                        p.Versions
                                        |> List.tryFind(fun v ->
                                            v.GenerationStatus =
                                                ForecastDemand.ForecastPublication.Model
                                                    .ForecastPublicationState.Published
                                            && (v.Lines |> List.exists(fun l -> l.Item = itemId && l.Location = locId)))
                                        |> Option.bind(fun v -> v.PublicationTime))

                            match matchingTimes with
                            | [] -> return None
                            | times ->
                                let latest = List.max times
                                let ageHours = int(((Timestamp.value asOf) - (Timestamp.value latest)).TotalHours)
                                return Some(max 0 ageHours)
                        }
                TryEstimateRefreshWapeImprovement =
                    fun _itemId _locId ->
                        taskResult {
                            let! (assessments:
                                EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityAssessment list) =
                                eqRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let publishedVersions =
                                assessments
                                |> List.collect(fun a -> a.Versions)
                                |> List.filter(fun v ->
                                    v.LifecycleState =
                                        EvaluateDemandQuality.ForecastQualityAssessment.Model.VersionState.Published)
                                |> List.sortByDescending(fun v -> v.VersionNumber)

                            match publishedVersions with
                            | latest :: prev :: _ when prev.Metrics.Wape > latest.Metrics.Wape ->
                                return Some(prev.Metrics.Wape - latest.Metrics.Wape)
                            | _ -> return None
                        }
                GetPublishedInterventions =
                    fun itemId locId horizonStart horizonEnd ->
                        taskResult {
                            let! (allInterventions:
                                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpact list) =
                                ivRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allInterventions
                                |> List.filter(fun iv ->
                                    iv.LifecycleState =
                                        ModelDemandInterventions.DemandInterventionImpact
                                            .Model.InterventionLifecycleState.Published
                                    && iv.Item = itemId
                                    && iv.Location = locId
                                    && iv.TemporalValidity.Start <= horizonEnd
                                    && iv.TemporalValidity.End >= horizonStart)
                                |> List.map(fun iv ->
                                    {
                                        ImpactId = iv.ImpactId
                                        Item = iv.Item
                                        Location = iv.Location
                                        AssessedDemandLift = iv.AssessedDemandLift
                                        LiftConfidence = iv.LiftConfidence
                                        TemporalValidityStart = iv.TemporalValidity.Start
                                        TemporalValidityEnd = iv.TemporalValidity.End
                                    })
                        }
            }

        // 1. Understand Demand (CA-D-001; obsRepo hoisted above basePorts for GetHistoricalObservations local read model)
        let obsCodec = Medhavi.Foundation.Codec.json<UnderstandDemand.DemandObservation.Model.ObservationEvent>

        let obsDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DemandObservation"
                UnderstandDemand.DemandObservation.ACL.toArsEventId
                (obsCodec.Encode >> Result.mapError string)
                traceCodec

        let obsProj = ModuleRuntime.createProjectionFactory runtime obsCodec

        let undRepo =
            ModuleRuntime.createRepo<
                UnderstandDemand.DemandUnderstanding.Model.DemandUnderstanding,
                PlanningScopeId,
                UnderstandDemand.DemandUnderstanding.Model.DemandUnderstandingEvent
             >
                runtime

        let undCodec =
            Medhavi.Foundation.Codec.json<UnderstandDemand.DemandUnderstanding.Model.DemandUnderstandingEvent>

        let undDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DemandUnderstanding"
                UnderstandDemand.DemandUnderstanding.ACL.toArsEventId
                (undCodec.Encode >> Result.mapError string)
                traceCodec

        let undProj = ModuleRuntime.createProjectionFactory runtime undCodec

        let! (understandCtx: UnderstandDemand.Context) =
            UnderstandDemand.Context.create
                obsRepo
                obsDeps
                obsProj
                readers.DataAcceptance
                undRepo
                undDeps
                undProj
                readers.Materiality
                readers.Cadence
                knowledge
                basePorts
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "UnderstandDemand")

        runtime.RegisterStop(fun _ -> task { understandCtx.Dispose() })

        // Enrich baseline using Demand-local accepted observations + DemandStatistics.
        let getObservationOrDemandBaseline
            (itemId: ItemId)
            (locId: LocationId)
            : TaskResult<(decimal * decimal) option, ApplicationError> =
            task {
                let! allObs = understandCtx.ObservationQueries.GetAll()
                let itemStr = ItemId.value itemId
                let locStr = LocationId.value locId

                let acceptedQuantities =
                    allObs
                    |> List.filter(fun (o: DemandObservationDto) ->
                        o.LifecycleState = "Accepted" && o.Item = itemStr && o.Location = locStr)
                    |> List.sortBy(fun (o: DemandObservationDto) -> o.BusinessTime)
                    |> List.map(fun (o: DemandObservationDto) -> o.Quantity)

                if List.length acceptedQuantities >= 2 then
                    let bp =
                        SenseDemand.DemandBehaviorAssessment.Algorithms.BaselineDerivation.deriveBaseline
                            acceptedQuantities

                    return Ok(Some(bp.ExpectedLevel, bp.StandardDeviation))
                else
                    match DemandStatistics.compute acceptedQuantities with
                    | Some stats -> return Ok(Some(stats.AverageDemand, stats.DemandStdDev))
                    | None -> return Ok None
            }

        let enrichedPorts =
            { basePorts with
                GetBaseline = getObservationOrDemandBaseline
            }

        // 2. Demand Management (dmRepo hoisted above basePorts for BN-C-001 local fact hydration)
        let dmCodec = Medhavi.Foundation.Codec.json<DemandManagement.Model.DemandEvent>

        let dmDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DemandManagement"
                DemandManagement.ACL.toArsEventId
                (dmCodec.Encode >> Result.mapError string)
                traceCodec

        let dmProj = ModuleRuntime.createProjectionFactory runtime dmCodec

        let! (dmCtx: DemandManagement.Context) =
            DemandManagement.Context.create
                dmRepo
                dmDeps
                knowledge
                dmProj
                enrichedPorts
                DemandManagement.Policies.DemandManagementPolicy.defaultPolicy
            |> TaskResult.mapError(mapAppStartup "DemandManagement")

        runtime.RegisterStop(fun _ -> task { dmCtx.Dispose() })

        // 3. Model Demand Interventions (CA-D-011; ivRepo hoisted above basePorts for GetPublishedInterventions local read model)
        let ivCodec =
            Medhavi.Foundation.Codec.json<
                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpactEvent
             >

        let ivDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ModelDemandInterventions"
                ModelDemandInterventions.DemandInterventionImpact.ACL.toArsEventId
                (ivCodec.Encode >> Result.mapError string)
                traceCodec

        let ivProj = ModuleRuntime.createProjectionFactory runtime ivCodec

        let! (interventionCtx: ModelDemandInterventions.Context) =
            ModelDemandInterventions.Context.create
                ivRepo
                ivDeps
                knowledge
                ivProj
                readers.InterventionModelingGovernance
                enrichedPorts
                config.DefaultItemId
                config.DefaultLocationId
            |> TaskResult.mapError(mapAppStartup "ModelDemandInterventions")

        runtime.RegisterStop(fun _ -> task { interventionCtx.Dispose() })

        // 4. Forecast Demand (CA-D-002; fcRepo hoisted above basePorts for TryGetLatestForecastAgeHours local read model)
        let fcCodec = Medhavi.Foundation.Codec.json<ForecastDemand.ForecastPublication.Model.ForecastPublicationEvent>

        let fcDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ForecastDemand"
                ForecastDemand.ForecastPublication.ACL.toArsEventId
                (fcCodec.Encode >> Result.mapError string)
                traceCodec

        let fcProj = ModuleRuntime.createProjectionFactory runtime fcCodec

        let! (forecastCtx: ForecastDemand.Context) =
            ForecastDemand.Context.create
                fcRepo
                fcDeps
                knowledge
                fcProj
                readers.ForecastModelGovernance
                readers.UnforecastableSeries
                readers.ForecastPublicationGovernance
                readers.ForecastOverrideAuthorization
                readers.ForecastModelParameters
                dmCtx.Queries
                enrichedPorts
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "ForecastDemand")

        runtime.RegisterStop(fun _ -> task { forecastCtx.Dispose() })

        // 5. Evaluate Demand Quality (CA-D-007; eqRepo hoisted above basePorts for TryEstimateRefreshWapeImprovement local read model)
        let eqCodec =
            Medhavi.Foundation.Codec.json<EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityEvent>

        let eqDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "EvaluateDemandQuality"
                EvaluateDemandQuality.ForecastQualityAssessment.ACL.toArsEventId
                (eqCodec.Encode >> Result.mapError string)
                traceCodec

        let eqProj = ModuleRuntime.createProjectionFactory runtime eqCodec

        let! (evaluateCtx: EvaluateDemandQuality.Context) =
            EvaluateDemandQuality.Context.create
                eqRepo
                eqDeps
                knowledge
                eqProj
                readers.ForecastMeasurement
                dmCtx.Queries
                enrichedPorts
                forecastCtx.Queries.GetById
            |> TaskResult.mapError(mapAppStartup "EvaluateDemandQuality")

        runtime.RegisterStop(fun _ -> task { evaluateCtx.Dispose() })

        // 6. Sense Demand (CA-D-003)
        let senseRepo =
            ModuleRuntime.createRepo<
                SenseDemand.DemandBehaviorAssessment.Model.DemandBehaviorAssessment,
                DemandBehaviorAssessmentId,
                SenseDemand.DemandBehaviorAssessment.Model.DemandBehaviorEvent
             >
                runtime

        let senseCodec = Medhavi.Foundation.Codec.json<SenseDemand.DemandBehaviorAssessment.Model.DemandBehaviorEvent>

        let senseDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SenseDemand"
                SenseDemand.DemandBehaviorAssessment.ACL.toArsEventId
                (senseCodec.Encode >> Result.mapError string)
                traceCodec

        let senseProj = ModuleRuntime.createProjectionFactory runtime senseCodec

        let! (senseCtx: SenseDemand.Context) =
            SenseDemand.Context.create
                senseRepo
                senseDeps
                knowledge
                senseProj
                readers.DemandSensing
                readers.ForecastRefreshTrigger
                enrichedPorts
            |> TaskResult.mapError(mapAppStartup "SenseDemand")

        runtime.RegisterStop(fun _ -> task { senseCtx.Dispose() })

        // 7. Segment Demand (CA-D-004; segRepo hoisted above basePorts for GetAnalogItem local read model)
        let segCodec =
            Medhavi.Foundation.Codec.json<
                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationEvent
             >

        let segDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SegmentDemand"
                SegmentDemand.PlanningClassificationAssignment.ACL.toArsEventId
                (segCodec.Encode >> Result.mapError string)
                traceCodec

        let segProj = ModuleRuntime.createProjectionFactory runtime segCodec

        let! (segmentCtx: SegmentDemand.Context) =
            SegmentDemand.Context.create
                segRepo
                segDeps
                knowledge
                segProj
                readers.Segmentation
                readers.SegmentationOverride
                dmCtx.Queries
                enrichedPorts
            |> TaskResult.mapError(mapAppStartup "SegmentDemand")

        runtime.RegisterStop(fun _ -> task { segmentCtx.Dispose() })

        // 8. Classify Demand (CA-D-005)
        let clsRepo =
            ModuleRuntime.createRepo<
                ClassifyDemand.DemandBehaviorAssignment.Model.DemandBehaviorAssignment,
                DemandBehaviorAssignmentId,
                ClassifyDemand.DemandBehaviorAssignment.Model.DemandBehaviorEvent
             >
                runtime

        let clsCodec = Medhavi.Foundation.Codec.json<ClassifyDemand.DemandBehaviorAssignment.Model.DemandBehaviorEvent>

        let clsDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ClassifyDemand"
                ClassifyDemand.DemandBehaviorAssignment.ACL.toArsEventId
                (clsCodec.Encode >> Result.mapError string)
                traceCodec

        let clsProj = ModuleRuntime.createProjectionFactory runtime clsCodec

        let! (classifyCtx: ClassifyDemand.Context) =
            ClassifyDemand.Context.create
                clsRepo
                clsDeps
                knowledge
                clsProj
                readers.Classification
                readers.ClassificationOverride
                dmCtx.Queries
                enrichedPorts
                config.DefaultLocationId
            |> TaskResult.mapError(mapAppStartup "ClassifyDemand")

        runtime.RegisterStop(fun _ -> task { classifyCtx.Dispose() })

        // 9. Prioritize Demand (CA-D-006; priRepo hoisted above basePorts for IsHighPriority local read model)
        let priCodec =
            Medhavi.Foundation.Codec.json<PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityEvent>

        let priDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PrioritizeDemand"
                PrioritizeDemand.PlanningPriorityAssignment.ACL.toArsEventId
                (priCodec.Encode >> Result.mapError string)
                traceCodec

        let priProj = ModuleRuntime.createProjectionFactory runtime priCodec

        let! (prioritizeCtx: PrioritizeDemand.Context) =
            PrioritizeDemand.Context.create
                priRepo
                priDeps
                knowledge
                priProj
                readers.Prioritization
                readers.PrioritizationOverride
                enrichedPorts
            |> TaskResult.mapError(mapAppStartup "PrioritizeDemand")

        runtime.RegisterStop(fun _ -> task { prioritizeCtx.Dispose() })

        // 10. Detect Demand Exceptions (CA-D-008)
        let detRepo =
            ModuleRuntime.createRepo<
                DetectDemandExceptions.DemandExceptionEvidence.Model.DemandExceptionEvidenceAggregate,
                DemandExceptionEvidenceId,
                DetectDemandExceptions.DemandExceptionEvidence.Model.DemandExceptionEvent
             >
                runtime

        let detCodec =
            Medhavi.Foundation.Codec.json<DetectDemandExceptions.DemandExceptionEvidence.Model.DemandExceptionEvent>

        let detDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DetectDemandExceptions"
                DetectDemandExceptions.DemandExceptionEvidence.ACL.toArsEventId
                (detCodec.Encode >> Result.mapError string)
                traceCodec

        let detProj = ModuleRuntime.createProjectionFactory runtime detCodec

        let! (detectCtx: DetectDemandExceptions.Context) =
            DetectDemandExceptions.Context.create
                detRepo
                detDeps
                knowledge
                detProj
                readers.DemandExceptionEvidence
                evaluateCtx.Queries.GetAll
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "DetectDemandExceptions")

        runtime.RegisterStop(fun _ -> task { detectCtx.Dispose() })

        // 11. Explain Demand (CA-D-009) — uses EventTransport.ReadAll with explicit error logging (zero silent swallow).
        let expRepo =
            ModuleRuntime.createRepo<
                ExplainDemand.DemandExplanation.Model.DemandExplanation,
                DemandExplanationId,
                ExplainDemand.DemandExplanation.Model.DemandExplanationEvent
             >
                runtime

        let expCodec = Medhavi.Foundation.Codec.json<ExplainDemand.DemandExplanation.Model.DemandExplanationEvent>

        let expDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ExplainDemand"
                ExplainDemand.DemandExplanation.ACL.toArsEventId
                (expCodec.Encode >> Result.mapError string)
                traceCodec

        let expProj = ModuleRuntime.createProjectionFactory runtime expCodec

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
                            | Error err ->
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"Demand.DecisionTrace decode failed for EventId='{env.EventId}': {err}"
                                    )
                                ))
                (Ok [])
            |> Result.map List.rev

        let readAllTraces () : TaskResult<Envelope list * DecisionTrace list, ApplicationError> =
            task {
                match! platform.EventTransport.ReadAll None None CancellationToken.None with
                | Ok envelopes ->
                    let envs = envelopes |> List.map(fun ee -> ee.Envelope)

                    return decodeTraces envs |> Result.map(fun traces -> (envs, traces))
                | Error pf -> return Error(ApplicationError.Infrastructure pf)
            }

        let explainPorts: ExplainDemand.DemandExplanation.Ports.ExplainDemandPorts =
            {
                GetDecisionTraces =
                    fun _ artifactId ->
                        readAllTraces()
                        |> TaskResult.bind(fun (envs, _) ->
                            envs
                            |> List.filter(fun env -> env.AggregateId = artifactId)
                            |> decodeTraces
                            |> TaskResult.ofResult)
                GetSourceArtifactRefs =
                    fun artifactType artifactId ->
                        readAllTraces()
                        |> TaskResult.map(fun (envs, _) ->
                            envs
                            |> List.filter(fun env -> env.AggregateId = artifactId)
                            |> List.map(fun env ->
                                ({
                                    ArtifactType = artifactType
                                    ArtifactId = env.AggregateId
                                    Version = max 1 (int env.OccurrenceNumber)
                                    Properties =
                                        Map [ "EventType", env.EventType; "AggregateType", env.AggregateType ]
                                }
                                : ExplainDemand.DemandExplanation.Model.ExplanationSourceArtifactRef)))
                GetCausalChain =
                    fun decisionIds ->
                        let idSet = Set.ofList decisionIds

                        readAllTraces()
                        |> TaskResult.map(fun (_, allTraces) ->
                            allTraces |> List.filter(fun t -> Set.contains t.DecisionId idSet))
            }

        let! (explainCtx: ExplainDemand.Context) =
            ExplainDemand.Context.create expRepo expDeps knowledge expProj readers.ExplanationGovernance explainPorts
            |> TaskResult.mapError(mapAppStartup "ExplainDemand")

        runtime.RegisterStop(fun _ -> task { explainCtx.Dispose() })

        // 12. Learn From Demand (CA-D-010)
        let lrnRepo =
            ModuleRuntime.createRepo<
                LearnFromDemand.DemandLearning.Model.DemandLearning,
                DemandLearningId,
                LearnFromDemand.DemandLearning.Model.DemandLearningEvent
             >
                runtime

        let lrnCodec = Medhavi.Foundation.Codec.json<LearnFromDemand.DemandLearning.Model.DemandLearningEvent>

        let lrnDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "LearnFromDemand"
                LearnFromDemand.DemandLearning.ACL.toArsEventId
                (lrnCodec.Encode >> Result.mapError string)
                traceCodec

        let lrnProj = ModuleRuntime.createProjectionFactory runtime lrnCodec

        let! (learnCtx: LearnFromDemand.Context) =
            LearnFromDemand.Context.create
                lrnRepo
                lrnDeps
                knowledge
                lrnProj
                readers.LearningAnalysis
                enrichedPorts
                evaluateCtx.Queries.GetAll
                detectCtx.Queries.GetAll
                segmentCtx.Queries.GetAll
                forecastCtx.Queries.GetAll
            |> TaskResult.mapError(mapAppStartup "LearnFromDemand")

        runtime.RegisterStop(fun _ -> task { learnCtx.Dispose() })

        let api: DemandModuleApi =
            {
                DemandManagement =
                    {
                        Commands = dmCtx.Commands
                        Queries = adaptQuery DemandId.create dmCtx.Queries.BaseQueries
                    }
                DemandObservation =
                    {
                        Commands = understandCtx.Commands.Observations
                        Queries = adaptQuery DemandObservationId.create understandCtx.ObservationQueries
                    }
                DemandUnderstanding =
                    {
                        Commands = understandCtx.Commands.Understanding
                        Queries = adaptQuery PlanningScopeId.create understandCtx.UnderstandingQueries
                    }
                ForecastDemand =
                    {
                        Commands = forecastCtx.Commands
                        Queries = adaptQuery ForecastPublicationId.create forecastCtx.Queries
                    }
                SenseDemand =
                    {
                        Commands = senseCtx.Commands
                        Queries = adaptQuery DemandBehaviorAssessmentId.create senseCtx.Queries
                    }
                DetectDemandExceptions =
                    {
                        Commands = detectCtx.Commands
                        Queries = adaptQuery DemandExceptionEvidenceId.create detectCtx.Queries
                    }
                SegmentDemand =
                    {
                        Commands = segmentCtx.Commands
                        Queries = adaptQuery PlanningClassificationAssignmentId.create segmentCtx.Queries
                    }
                ClassifyDemand =
                    {
                        Commands = classifyCtx.Commands
                        Queries = adaptQuery DemandBehaviorAssignmentId.create classifyCtx.Queries
                    }
                PrioritizeDemand =
                    {
                        Commands = prioritizeCtx.Commands
                        Queries = adaptQuery PlanningPriorityAssignmentId.create prioritizeCtx.Queries
                    }
                EvaluateDemandQuality =
                    {
                        Commands = evaluateCtx.Commands
                        Queries = adaptQuery ForecastQualityAssessmentId.create evaluateCtx.Queries
                    }
                ExplainDemand =
                    {
                        Commands = explainCtx.Commands
                        Queries = adaptQuery DemandExplanationId.create explainCtx.Queries
                    }
                LearnFromDemand =
                    {
                        Commands = learnCtx.Commands
                        Queries = adaptQuery DemandLearningId.create learnCtx.Queries
                    }
                ModelDemandInterventions =
                    {
                        Commands = interventionCtx.Commands
                        Queries = adaptQuery DemandInterventionImpactId.create interventionCtx.Queries
                    }
                Policies = policyStore.Api
            }

        return
            {
                Name = "Demand"
                Api = api
                Start = runtime.Start
                Health = runtime.Health
                Stop = runtime.Stop
            }
    }
