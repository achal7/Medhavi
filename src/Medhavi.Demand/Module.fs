/// Opaque Bounded-Context Hosting Boundary for Medhavi.Demand.
/// Owns DemandPolicyStore, DemandStatistics, cross-capability wiring, and flat DemandModuleApi ACL.
/// Zero internal Contexts, Policies, Models, or SemanticModel ID parsers leak to Medhavi.Nexus.
module Medhavi.Demand.Module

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
        DefaultPlanningScopeId: string
        DefaultLocationId: string
        DefaultItemId: string
    }

type private MdSnapshotMsg =
    | MdSet of MasterDataCatalogPublishedNotification
    | MdTryGet of AsyncReplyChannel<MasterDataCatalogPublishedNotification option>
    | MdStop of AsyncReplyChannel<unit>

type private PictureMsg =
    | PicSet of EnterprisePicturePublishedNotification
    | PicTryGet of PlanningScopeId * AsyncReplyChannel<EnterprisePicturePublishedNotification option>
    | PicStop of AsyncReplyChannel<unit>

let private createLocalMasterDataReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformDeps) =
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
            (fun env _ctx -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply MdStop |> Async.StartAsTask)

    fun () ->
        task {
            match! agent.PostAndAsyncReply MdTryGet |> Async.StartAsTask with
            | Some snap -> return Ok(Some snap)
            | None ->
                match! platform.EventTransport.ReadStream "category-MasterDataCatalogSnapshot" None None CancellationToken.None with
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
        runtime.RegisterDeferredSubscription
            "Demand.EnterprisePictureSnapshot"
            SubscriptionMode.All
            (fun env _ctx ->
                if env.Envelope.EventType = ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id then
                    match codec.Decode env.Envelope.DataJson with
                    | Ok notif ->
                        agent.Post(PicSet notif)
                        Task.FromResult(Ok())
                    | Error err ->
                        Task.FromResult(
                            Error(
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Serialization $"BN-C-001: {err}"
                                )
                            )
                        )
                else
                    Task.FromResult(Ok()))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply PicStop |> Async.StartAsTask)

    fun (scopeId: PlanningScopeId) ->
        agent.PostAndAsyncReply(fun ch -> PicTryGet(scopeId, ch)) |> Async.StartAsTask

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
    (platform: PlatformDeps)
    : TaskResult<HostedModule<DemandModuleApi>, StartupError> =
    taskResult {
        let moduleName = "Demand"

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

        let mapAppStartup (_cap: string) (err: ApplicationError) =
            StartupError.InfrastructureFailure(moduleName, err)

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
                                InfrastructureError.ExternalService("MasterData", "BN-M-001 catalog snapshot not yet available.")
                            )
                        )
            }

        // Demand owns its own aggregate repos; hoist dmRepo, segRepo, and priRepo above basePorts for local read models (Batch 4).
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

        // Cross-BC ports backed by autonomous local BN-M-001 & BN-C-001 replicated read models.
        let basePorts: DemandPorts =
            {
                IsItemExists =
                    fun id ->
                        taskResult {
                            let! snap = requireMd()
                            let key = ItemId.value id
                            return snap.Items |> List.exists(fun i -> i.ItemId = key)
                        }
                IsLocationExists =
                    fun id ->
                        taskResult {
                            let! snap = requireMd()
                            let key = LocationId.value id
                            return snap.Locations |> List.contains key
                        }
                IsPlanningScopeExists =
                    fun id ->
                        taskResult {
                            let! snap = requireMd()
                            let key = PlanningScopeId.value id
                            return snap.PlanningScopes |> List.contains key
                        }
                SourceReliability =
                    fun src ->
                        task {
                            match! getMasterData() with
                            | Error err -> return Error err
                            | Ok(Some snap) ->
                                match Map.tryFind src snap.SourceReliabilities with
                                | Some score -> return Ok score
                                | None ->
                                    return
                                        Error(
                                            ApplicationError.Domain(
                                                DomainError.notFound("SourceReliability", src)
                                            )
                                        )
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
                GetHistoricalDemands =
                    fun _ _ -> unratifiedPort "GetHistoricalDemands" "Demand historical demand read model"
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
                GetRevenueContribution =
                    fun _ _ -> unratifiedPort "GetRevenueContribution" "External ERP/CRM analytics feed (4_MasterData_Specification §1.3)"
                GetStrategicImportance =
                    fun _ _ -> unratifiedPort "GetStrategicImportance" "External ERP/CRM analytics feed (4_MasterData_Specification §1.3)"
                GetRiskExposure =
                    fun _ _ -> unratifiedPort "GetRiskExposure" "External ERP/CRM analytics feed (4_MasterData_Specification §1.3)"
                GetContractualObligation =
                    fun _ _ -> unratifiedPort "GetContractualObligation" "External ERP/CRM analytics feed (4_MasterData_Specification §1.3)"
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
                GetBaseline =
                    fun _ _ -> unratifiedPort "GetBaseline" "Demand baseline assessment read model"
                IsHighPriority =
                    fun itemId ->
                        taskResult {
                            let! (allAssignments: PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityAssignment list) =
                                priRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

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
                                    single.CurrentPriority = PrioritizeDemand.PlanningPriorityAssignment.Model.PriorityLevel.Critical
                                    || single.CurrentPriority = PrioritizeDemand.PlanningPriorityAssignment.Model.PriorityLevel.High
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
                            let! (allClassifications: SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationAssignment list) =
                                segRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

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
                    fun _ _ _ -> unratifiedPort "TryGetLatestForecastAgeHours" "Demand forecast age read model"
                TryEstimateRefreshWapeImprovement =
                    fun _ _ -> unratifiedPort "TryEstimateRefreshWapeImprovement" "Demand refresh WAPE estimator read model"
                GetPublishedInterventions =
                    fun _ _ _ _ -> unratifiedPort "GetPublishedInterventions" "Demand published interventions read model"
            }

        // 1. Understand Demand (CA-D-001)
        let obsRepo =
            ModuleRuntime.createRepo<
                UnderstandDemand.DemandObservation.Model.DemandObservation,
                DemandObservationId,
                UnderstandDemand.DemandObservation.Model.ObservationEvent
             >
                runtime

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
                    | None -> return! basePorts.GetBaseline itemId locId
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

        // 3. Model Demand Interventions (CA-D-011)
        let ivRepo =
            ModuleRuntime.createRepo<
                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpact,
                DemandInterventionImpactId,
                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpactEvent
             >
                runtime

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

        let getPublishedInterventions
            (itemId: ItemId)
            (locId: LocationId)
            (horizonStart: Timestamp)
            (horizonEnd: Timestamp)
            : TaskResult<PublishedInterventionFact list, ApplicationError> =
            task {
                let! allInterventions = interventionCtx.Queries.GetAll()
                let itemStr = ItemId.value itemId
                let locStr = LocationId.value locId
                let hStart = Timestamp.value horizonStart
                let hEnd = Timestamp.value horizonEnd

                let facts =
                    allInterventions
                    |> List.filter(fun iv ->
                        iv.LifecycleState = "Published"
                        && iv.Item = itemStr
                        && iv.Location = locStr
                        && iv.TemporalValidityStart <= hEnd
                        && iv.TemporalValidityEnd >= hStart)
                    |> List.choose(fun iv ->
                        match
                            DemandInterventionImpactId.create iv.ImpactId,
                            Quantity.create iv.AssessedDemandLift,
                            Timestamp.create iv.TemporalValidityStart,
                            Timestamp.create iv.TemporalValidityEnd
                        with
                        | Ok impactId, Ok liftQty, Ok vStart, Ok vEnd ->
                            Some
                                {
                                    ImpactId = impactId
                                    Item = itemId
                                    Location = locId
                                    AssessedDemandLift = liftQty
                                    LiftConfidence = iv.LiftConfidence
                                    TemporalValidityStart = vStart
                                    TemporalValidityEnd = vEnd
                                }
                        | _ -> None)

                return Ok facts
            }

        let forecastPorts =
            { enrichedPorts with
                GetPublishedInterventions = getPublishedInterventions
            }

        // 4. Forecast Demand (CA-D-002)
        let fcRepo =
            ModuleRuntime.createRepo<
                ForecastDemand.ForecastPublication.Model.ForecastPublication,
                ForecastPublicationId,
                ForecastDemand.ForecastPublication.Model.ForecastPublicationEvent
             >
                runtime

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
                forecastPorts
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "ForecastDemand")

        runtime.RegisterStop(fun _ -> task { forecastCtx.Dispose() })

        // 5. Evaluate Demand Quality (CA-D-007) — created before SenseDemand so WAPE trend uses read model (no store.ReadAll).
        let eqRepo =
            ModuleRuntime.createRepo<
                EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityAssessment,
                ForecastQualityAssessmentId,
                EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityEvent
             >
                runtime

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

        let tryGetLatestForecastAgeHours
            (itemId: ItemId)
            (locId: LocationId)
            (asOf: Timestamp)
            : TaskResult<int option, ApplicationError> =
            task {
                let! pubs = forecastCtx.Queries.GetAll()
                let itemStr = ItemId.value itemId
                let locStr = LocationId.value locId

                let matchingTimes =
                    pubs
                    |> List.choose(fun p ->
                        match p.PublicationTime with
                        | Some pubTime when
                            p.LifecycleState = "Published"
                            && (p.Lines |> List.exists(fun l -> l.ItemId = itemStr && l.LocationId = locStr))
                            ->
                            Some pubTime
                        | _ -> None)

                match matchingTimes with
                | [] -> return Ok None
                | times ->
                    let latest = List.max times
                    let ageHours = int((Timestamp.value asOf - latest).TotalHours)
                    return Ok(Some(max 0 ageHours))
            }

        // Fixed WAPE trend: reads Demand's own EvaluateDemandQuality read model (zero store.ReadAll)
        // and reports positive improvement only when latest WAPE improved (prevWape - latestWape > 0).
        let tryEstimateRefreshWapeImprovement
            (_itemId: ItemId)
            (_locId: LocationId)
            : TaskResult<decimal option, ApplicationError> =
            task {
                let! assessments = evaluateCtx.Queries.GetAll()

                let publishedVersions =
                    assessments
                    |> List.collect(fun (a: ForecastQualityAssessmentDto) -> a.Versions)
                    |> List.filter(fun (v: ForecastQualityAssessmentVersionDto) -> v.LifecycleState = "Published")
                    |> List.sortByDescending(fun (v: ForecastQualityAssessmentVersionDto) -> v.VersionNumber)

                match publishedVersions with
                | latest :: prev :: _ when prev.Metrics.Wape > latest.Metrics.Wape ->
                    return Ok(Some(prev.Metrics.Wape - latest.Metrics.Wape))
                | _ -> return Ok None
            }

        let sensePorts =
            { enrichedPorts with
                TryGetLatestForecastAgeHours = tryGetLatestForecastAgeHours
                TryEstimateRefreshWapeImprovement = tryEstimateRefreshWapeImprovement
            }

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
                sensePorts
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

                    return
                        decodeTraces envs
                        |> Result.map(fun traces -> (envs, traces))
                | Error pf -> return Error pf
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
