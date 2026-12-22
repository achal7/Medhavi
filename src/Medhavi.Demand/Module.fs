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

    let applyEnv (env: EnvelopedEvent) : Result<unit, PortFailure> =
        if env.Envelope.EventType = MasterDataNotificationContracts.catalogPublished.NotificationId then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(MdSet snap)
                Ok()
            | Error err -> Error(PortFailure.SerializationFailure("BN-M-001", string err))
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
            | Some snap -> return Some snap
            | None ->
                match! platform.EventTransport.ReadStream "category-MasterDataCatalogSnapshot" None None CancellationToken.None with
                | Ok events ->
                    for ev in events do
                        applyEnv ev |> ignore
                    return! agent.PostAndAsyncReply MdTryGet |> Async.StartAsTask
                | Error _ -> return None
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
                if env.Envelope.EventType = "BN-C-001" then
                    match codec.Decode env.Envelope.DataJson with
                    | Ok notif ->
                        agent.Post(PicSet notif)
                        Task.FromResult(Ok())
                    | Error err ->
                        Task.FromResult(Error(PortFailure.SerializationFailure("BN-C-001", string err)))
                else
                    Task.FromResult(Ok()))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply PicStop |> Async.StartAsTask)

    fun (scopeId: PlanningScopeId) ->
        agent.PostAndAsyncReply(fun ch -> PicTryGet(scopeId, ch)) |> Async.StartAsTask

let private adaptQuery<'Entity, 'DomainId, 'Err>
    (parseId: string -> Result<'DomainId, 'Err>)
    (q: Medhavi.Foundation.Contracts.QueryService<'Entity, 'DomainId>)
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

        let mapAppStartup (cap: string) (err: ApplicationError) =
            StartupError.InfrastructureFailure(moduleName, PortFailure.Unavailable(cap, err.Message))

        let unratifiedPort (portName: string) (blocker: string) : 'T =
            raise(
                InvalidOperationException(
                    $"[{moduleName}] Port '{portName}' requires ratified upstream provider ({blocker}); refusing fabricated default."
                )
            )

        let requireMd () =
            task {
                match! getMasterData() with
                | Some snap -> return Ok snap
                | None ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.ExternalService("MasterData", "BN-M-001 catalog snapshot not yet available.")
                            )
                        )
            }

        // Demand owns its own aggregate repo; hoisted before basePorts so GetPictureDemandFacts resolves BN-C-001 refs locally.
        let dmRepo =
            ModuleRuntime.createRepo<Medhavi.SemanticModel.Demand, DemandId, DemandManagement.Model.DemandEvent> runtime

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
                            | Some snap ->
                                match Map.tryFind src snap.SourceReliabilities with
                                | Some score -> return score
                                | None ->
                                    return
                                        raise(
                                            InvalidOperationException(
                                                $"[{moduleName}] SourceReliability not registered for source '{src}' in MasterData catalog (BR-M-007)."
                                            )
                                        )
                            | None ->
                                return
                                    raise(
                                        InvalidOperationException(
                                            $"[{moduleName}] MasterData BN-M-001 snapshot unavailable while resolving SourceReliability('{src}')."
                                        )
                                    )
                        }
                GetHistoricalDemands = fun _ _ -> TaskResult.return' []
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
                GetTotalSeriesCount = fun _ -> TaskResult.return' 0
                GetRevenueContribution = fun _ _ -> task { return None }
                GetStrategicImportance = fun _ _ -> task { return None }
                GetRiskExposure = fun _ _ -> task { return None }
                GetContractualObligation = fun _ _ -> task { return None }
                GetExpectedDataCount =
                    fun _ fromTime toTime ->
                        task {
                            let span = (Timestamp.value toTime) - (Timestamp.value fromTime)
                            return max 1 (int span.TotalDays)
                        }
                GetPictureDemandFacts =
                    fun scopeId ->
                        task {
                            match! getPicture scopeId with
                            | None -> return { PictureVersion = 0; Demands = [] }
                            | Some pic ->
                                let! facts =
                                    pic.DemandReferences
                                    |> List.map(fun demandId ->
                                        task {
                                            match! dmRepo.Get demandId with
                                            | Ok(Some(d: Medhavi.SemanticModel.Demand)) ->
                                                return
                                                    Some
                                                        {
                                                            DemandId = d.Id
                                                            Item = d.Item
                                                            Location = d.Location
                                                            Quantity = d.Quantity
                                                            NeedWindowPreferred = d.NeedWindow.Preferred
                                                            NeedWindowLatest = d.NeedWindow.LatestAcceptable
                                                        }
                                            | _ -> return None
                                        })
                                    |> Task.WhenAll

                                return
                                    {
                                        PictureVersion = pic.Version
                                        Demands = facts |> Array.choose id |> Array.toList
                                    }
                        }
                GetBaseline = fun _ _ -> TaskResult.return' None
                IsHighPriority = fun _ -> TaskResult.return' false
                GetAnalogItem = fun _ -> TaskResult.return' None
                IsScenarioAdjustmentActive =
                    fun _ -> task { return unratifiedPort "IsScenarioAdjustmentActive" "O3 Scenario ratification" }
                TryGetLatestForecastAgeHours = fun _ _ _ -> task { return None }
                TryEstimateRefreshWapeImprovement = fun _ _ -> task { return None }
                GetPublishedInterventions = fun _ _ _ _ -> task { return [] }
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

        let! (understandCtx: UnderstandDemand.Context.UnderstandDemandContext) =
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

        let! (dmCtx: DemandManagement.Context.DemandManagementContext) =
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

        let! (interventionCtx: ModelDemandInterventions.Context.DemandInterventionContext) =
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
            : Task<PublishedInterventionFact list> =
            task {
                let! allInterventions = interventionCtx.Queries.GetAll()
                let itemStr = ItemId.value itemId
                let locStr = LocationId.value locId
                let hStart = Timestamp.value horizonStart
                let hEnd = Timestamp.value horizonEnd

                return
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

        let! (forecastCtx: ForecastDemand.Context.ForecastDemandContext) =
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

        let! (evaluateCtx: EvaluateDemandQuality.Context.ForecastQualityContext) =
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

        let tryGetLatestForecastAgeHours (itemId: ItemId) (locId: LocationId) (asOf: Timestamp) : Task<int option> =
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
                | [] -> return None
                | times ->
                    let latest = List.max times
                    let ageHours = int((Timestamp.value asOf - latest).TotalHours)
                    return Some(max 0 ageHours)
            }

        // Fixed WAPE trend: reads Demand's own EvaluateDemandQuality read model (zero store.ReadAll)
        // and reports positive improvement only when latest WAPE improved (prevWape - latestWape > 0).
        let tryEstimateRefreshWapeImprovement (_itemId: ItemId) (_locId: LocationId) : Task<decimal option> =
            task {
                let! assessments = evaluateCtx.Queries.GetAll()

                let publishedVersions =
                    assessments
                    |> List.collect(fun (a: ForecastQualityAssessmentDto) -> a.Versions)
                    |> List.filter(fun (v: ForecastQualityAssessmentVersionDto) -> v.LifecycleState = "Published")
                    |> List.sortByDescending(fun (v: ForecastQualityAssessmentVersionDto) -> v.VersionNumber)

                match publishedVersions with
                | latest :: prev :: _ when prev.Metrics.Wape > latest.Metrics.Wape ->
                    return Some(prev.Metrics.Wape - latest.Metrics.Wape)
                | _ -> return None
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

        let! (senseCtx: SenseDemand.Context.SenseDemandContext) =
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

        // 7. Segment Demand (CA-D-004)
        let segRepo =
            ModuleRuntime.createRepo<
                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationAssignment,
                PlanningClassificationAssignmentId,
                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationEvent
             >
                runtime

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

        let! (segmentCtx: SegmentDemand.Context.PlanningClassificationContext) =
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

        let! (classifyCtx: ClassifyDemand.Context.DemandBehaviorClassificationContext) =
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

        // 9. Prioritize Demand (CA-D-006)
        let priRepo =
            ModuleRuntime.createRepo<
                PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityAssignment,
                PlanningPriorityAssignmentId,
                PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityEvent
             >
                runtime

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

        let! (prioritizeCtx: PrioritizeDemand.Context.PlanningPriorityContext) =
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

        let! (detectCtx: DetectDemandExceptions.Context.DemandExceptionContext) =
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

        let readAllTraces () : Task<Envelope list * DecisionTrace list> =
            task {
                match! platform.EventTransport.ReadAll None None CancellationToken.None with
                | Ok envelopes ->
                    let envs = envelopes |> List.map(fun ee -> ee.Envelope)

                    let traces =
                        envs
                        |> List.choose(fun env ->
                            Envelope.tryGetMetadata "decisionTrace" env
                            |> Option.bind(fun json -> traceCodec.Decode json |> Result.toOption))

                    return (envs, traces)
                | Error pf ->
                    return
                        raise(
                            InvalidOperationException(
                                $"[Demand.ExplainDemand] Failed to read decision traces: {pf.Message}"
                            )
                        )
            }

        let explainPorts: ExplainDemand.DemandExplanation.Ports.ExplainDemandPorts =
            {
                GetDecisionTraces =
                    fun _ artifactId ->
                        task {
                            let! envs, _ = readAllTraces()

                            return
                                envs
                                |> List.filter(fun env -> env.AggregateId = artifactId)
                                |> List.choose(fun env ->
                                    Envelope.tryGetMetadata "decisionTrace" env
                                    |> Option.bind(fun json -> traceCodec.Decode json |> Result.toOption))
                        }
                GetSourceArtifactRefs =
                    fun artifactType artifactId ->
                        task {
                            let! envs, _ = readAllTraces()

                            return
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
                                    : ExplainDemand.DemandExplanation.Model.ExplanationSourceArtifactRef))
                        }
                GetCausalChain =
                    fun decisionIds ->
                        task {
                            let! _, allTraces = readAllTraces()
                            let idSet = Set.ofList decisionIds
                            return allTraces |> List.filter(fun t -> Set.contains t.DecisionId idSet)
                        }
            }

        let! (explainCtx: ExplainDemand.Context.DemandExplanationContext) =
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

        let! (learnCtx: LearnFromDemand.Context.DemandLearningContext) =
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
