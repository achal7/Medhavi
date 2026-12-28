module Medhavi.Demand.LocalFactProviders

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.ReplicaRuntime
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Demand

type LocalReadDependencies =
    {
        MasterDataReplica: ReplicaHandle<VersionedSnapshot<ExternalReadModels.MasterDataRefSlice> option>
        PictureReplica: ReplicaHandle<Map<PlanningScopeId, VersionedSnapshot<ExternalReadModels.DemandPictureSlice>>>
        BusinessAttributes: EntityBusinessAttributes.ValidatedDocument
        ObservationRepo:
            Repository<
                UnderstandDemand.DemandObservation.Model.DemandObservation,
                DemandObservationId,
                UnderstandDemand.DemandObservation.Model.ObservationEvent
             >
        DemandRepo: Repository<Medhavi.SemanticModel.Demand, DemandId, DemandManagement.Model.DemandEvent>
        InterventionRepo:
            Repository<
                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpact,
                DemandInterventionImpactId,
                ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpactEvent
             >
        ForecastRepo:
            Repository<
                ForecastDemand.ForecastPublication.Model.ForecastPublication,
                ForecastPublicationId,
                ForecastDemand.ForecastPublication.Model.ForecastPublicationEvent
             >
        QualityRepo:
            Repository<
                EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityAssessment,
                ForecastQualityAssessmentId,
                EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityEvent
             >
        ClassificationRepo:
            Repository<
                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationAssignment,
                PlanningClassificationAssignmentId,
                SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationEvent
             >
        PriorityRepo:
            Repository<
                PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityAssignment,
                PlanningPriorityAssignmentId,
                PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityEvent
             >
    }

let private unratifiedPort (portName: string) (blocker: string) : TaskResult<'T, ApplicationError> =
    TaskResult.fail(
        ApplicationError.Infrastructure(
            InfrastructureError.UnratifiedDependency(
                portName,
                $"Requires ratified upstream provider ({blocker}); refusing fabricated default."
            )
        )
    )

/// Uses obsRepo directly with the typed ObservationLifecycleState.Accepted DU (no DTO magic string).
let createObservationBaseline
    (obsRepo:
        Repository<
            UnderstandDemand.DemandObservation.Model.DemandObservation,
            DemandObservationId,
            UnderstandDemand.DemandObservation.Model.ObservationEvent
         >)
    : GetBaseline =
    fun itemId locId ->
        taskResult {
            let! (allObs: UnderstandDemand.DemandObservation.Model.DemandObservation list) =
                obsRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

            let acceptedQuantities =
                allObs
                |> List.filter(fun o ->
                    o.LifecycleState = UnderstandDemand.DemandObservation.Model.ObservationLifecycleState.Accepted
                    && o.Item = itemId
                    && o.Location = locId)
                |> List.sortBy(fun o -> o.BusinessTime)
                |> List.map(fun o -> Quantity.value o.Quantity)

            if List.length acceptedQuantities >= 2 then
                let bp =
                    SenseDemand.DemandBehaviorAssessment.Algorithms.BaselineDerivation.deriveBaseline acceptedQuantities

                return Some(bp.ExpectedLevel, bp.StandardDeviation)
            else
                match DemandStatistics.compute acceptedQuantities with
                | Some stats -> return Some(stats.AverageDemand, stats.DemandStdDev)
                | None -> return None
        }

let createDemandPorts (deps: LocalReadDependencies) : DemandPorts =
    let requireMd () = ExternalReadModels.requireMasterData deps.MasterDataReplica

    let lookupAttr selector entityType entityId =
        EntityBusinessAttributes.lookup requireMd deps.BusinessAttributes selector entityType entityId

    {
        IsItemExists = fun id -> requireMd() |> TaskResult.map(fun slice -> Set.contains id slice.Items)
        IsLocationExists = fun id -> requireMd() |> TaskResult.map(fun slice -> Set.contains id slice.Locations)
        IsPlanningScopeExists =
            fun id -> requireMd() |> TaskResult.map(fun slice -> Set.contains id slice.PlanningScopes)
        SourceReliability =
            fun src ->
                requireMd()
                |> TaskResult.bind(fun slice ->
                    ExternalReadModels.tryActiveSourceReliability slice.DataSources src |> TaskResult.ofResult)
        GetHistoricalObservations =
            fun scopeId lookbackWindow asOf ->
                // Note: SE-D-001 DemandObservation is enterprise-wide (has no PlanningScopeId);
                // validate scope exists in BN-M-001 v4 and filter strictly to Accepted observations within [asOf - lookbackWindow, asOf].
                // Scope-membership filtering waits on PR 4 ratified SE-C-010/PictureFacts contract.
                taskResult {
                    if lookbackWindow <= TimeSpan.Zero then
                        return!
                            TaskResult.fail(
                                ApplicationError.Validation
                                    [ ("LookbackWindow", "Lookback window must be strictly positive.") ]
                            )
                    else
                        let! (slice: ExternalReadModels.MasterDataRefSlice) = requireMd()

                        if not(Set.contains scopeId slice.PlanningScopes) then
                            return!
                                TaskResult.fail(
                                    ApplicationError.Domain(
                                        DomainError.notFound("PlanningScope", PlanningScopeId.value scopeId)
                                    )
                                )
                        else
                            let! cutoff =
                                (Timestamp.value asOf).Subtract lookbackWindow
                                |> Timestamp.create
                                |> Result.mapError(fun e -> ApplicationError.Validation [ ("LookbackWindow", $"{e}") ])
                                |> TaskResult.ofResult

                            let! (allObs: UnderstandDemand.DemandObservation.Model.DemandObservation list) =
                                deps.ObservationRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            return
                                allObs
                                |> List.filter(fun o ->
                                    o.LifecycleState =
                                        UnderstandDemand.DemandObservation.Model.ObservationLifecycleState.Accepted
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
                ExternalReadModels.tryGetPicture deps.PictureReplica scopeId
                |> TaskResult.bind(function
                    | Some(version, pic) -> TaskResult.return'(version, pic.DemandReferences)
                    | None ->
                        TaskResult.fail(
                            ApplicationError.Domain(
                                DomainError.notFound("EnterprisePicture", PlanningScopeId.value scopeId)
                            )
                        ))
        GetRevenueContribution = lookupAttr(fun r -> r.RevenueContribution)
        GetStrategicImportance = lookupAttr(fun r -> r.StrategicImportance)
        GetRiskExposure = lookupAttr(fun r -> r.RiskExposure)
        GetContractualObligation = lookupAttr(fun r -> r.ContractualObligation)
        GetPictureDemandFacts =
            fun scopeId ->
                // Single dmRepo.GetAll() snapshot + O(log N) Map lookup avoids unbounded Task.WhenAll mailbox storms.
                ExternalReadModels.tryGetPicture deps.PictureReplica scopeId
                |> TaskResult.bind(function
                    | None -> TaskResult.return' { PictureVersion = 0; Demands = [] }
                    | Some(version, pic) ->
                        taskResult {
                            let! (allDemands: Medhavi.SemanticModel.Demand list) =
                                deps.DemandRepo.GetAll()
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let byId = allDemands |> List.map(fun d -> (d.Id, d)) |> Map.ofList

                            let facts =
                                pic.DemandReferences
                                |> List.choose(fun demandId ->
                                    Map.tryFind demandId byId
                                    |> Option.map(fun d ->
                                        {
                                            DemandId = d.Id
                                            Item = d.Item
                                            Location = d.Location
                                            Quantity = d.Quantity
                                            NeedWindowPreferred = d.NeedWindow.Preferred
                                            NeedWindowLatest = d.NeedWindow.LatestAcceptable
                                        }))

                            return
                                {
                                    PictureVersion = version
                                    Demands = facts
                                }
                        })
        GetBaseline = createObservationBaseline deps.ObservationRepo
        IsHighPriority =
            fun itemId ->
                taskResult {
                    let! (allAssignments:
                        PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityAssignment list) =
                        deps.PriorityRepo.GetAll()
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
                        deps.ClassificationRepo.GetAll()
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
                        | [ analog ] ->
                            let! (slice: ExternalReadModels.MasterDataRefSlice) = requireMd()

                            if Set.contains analog slice.Items then
                                return Some analog
                            else
                                return!
                                    TaskResult.fail(
                                        ApplicationError.Domain(DomainError.notFound("AnalogItem", ItemId.value analog))
                                    )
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
        IsScenarioAdjustmentActive = fun _ -> unratifiedPort "IsScenarioAdjustmentActive" "O3 Scenario ratification"
        TryGetLatestForecastAgeHours =
            fun itemId locId asOf ->
                taskResult {
                    let! (pubs: ForecastDemand.ForecastPublication.Model.ForecastPublication list) =
                        deps.ForecastRepo.GetAll()
                        |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                    let matchingTimes =
                        pubs
                        |> List.collect(fun p ->
                            if
                                p.CurrentState
                                <> ForecastDemand.ForecastPublication.Model.ForecastPublicationState.Published
                            then
                                []
                            else
                                p.Versions
                                |> List.choose(fun v ->
                                    if
                                        v.GenerationStatus =
                                            ForecastDemand.ForecastPublication.Model
                                                .ForecastPublicationState.Published
                                        && (v.Lines |> List.exists(fun l -> l.Item = itemId && l.Location = locId))
                                    then
                                        v.PublicationTime
                                    else
                                        None))

                    match matchingTimes with
                    | [] -> return None
                    | times ->
                        let latest = List.max times
                        let ageHours = int(((Timestamp.value asOf) - (Timestamp.value latest)).TotalHours)
                        return Some(max 0 ageHours)
                }
        TryEstimateRefreshWapeImprovement =
            fun _itemId _locId ->
                // Note: SE-D-008 ForecastQualityAssessment is keyed by (Scope, PeriodStart, PeriodEnd),
                // not per (Item, Location). Compare Published versions strictly within the same AssessmentId
                // so unrelated scopes/periods are never subtracted from each other.
                taskResult {
                    let! (assessments:
                        EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityAssessment list) =
                        deps.QualityRepo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                    let candidateDeltas =
                        assessments
                        |> List.choose(fun a ->
                            let publishedInAssessment =
                                a.Versions
                                |> List.filter(fun v ->
                                    v.LifecycleState =
                                        EvaluateDemandQuality.ForecastQualityAssessment.Model.VersionState.Published)
                                |> List.sortByDescending(fun v -> v.VersionNumber)

                            match publishedInAssessment with
                            | latest :: prev :: _ when prev.Metrics.Wape > latest.Metrics.Wape ->
                                Some(
                                    (a.EvaluationPeriodEnd, a.LastUpdated, a.AssessmentId),
                                    prev.Metrics.Wape - latest.Metrics.Wape
                                )
                            | _ -> None)

                    match candidateDeltas with
                    | [] -> return None
                    | deltas -> return deltas |> List.maxBy fst |> snd |> Some
                }
        GetPublishedInterventions =
            fun itemId locId horizonStart horizonEnd ->
                taskResult {
                    let! (allInterventions:
                        ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpact list) =
                        deps.InterventionRepo.GetAll()
                        |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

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
        GetPublishedInterventionsBatch =
            fun itemLocations horizonStart horizonEnd ->
                if List.isEmpty itemLocations then
                    TaskResult.return' []
                else
                    taskResult {
                        let keySet = Set.ofList itemLocations

                        let! (allInterventions:
                            ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpact list) =
                            deps.InterventionRepo.GetAll()
                            |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                        return
                            allInterventions
                            |> List.filter(fun iv ->
                                iv.LifecycleState =
                                    ModelDemandInterventions.DemandInterventionImpact
                                        .Model.InterventionLifecycleState.Published
                                && Set.contains (iv.Item, iv.Location) keySet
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

// =============================================================================
// Incremental Watermark Trace Index for ExplainDemand (CA-D-009)
// Reads only new events since LastPosition — eliminates 3x global ReadAll + 4x decodes.
// =============================================================================

type private IndexedRefEntry =
    {
        EventId: EventId
        EventType: string
        AggregateType: string
        AggregateId: string
        OccurrenceNumber: int64
    }

type private TraceIndexState =
    {
        LastPosition: Position option
        RefsByKey: Map<string * string, IndexedRefEntry list>
        TracesByKey: Map<string * string, DecisionTrace list>
        TraceErrorsByKey: Map<string * string, ApplicationError>
        TracesByDecisionId: Map<string, DecisionTrace>
    }

module private TraceIndexState =
    let empty: TraceIndexState =
        {
            LastPosition = None
            RefsByKey = Map.empty
            TracesByKey = Map.empty
            TraceErrorsByKey = Map.empty
            TracesByDecisionId = Map.empty
        }

/// Enterprise events stamp capability name as AggregateType; notification nodes stamp SE-* IDs.
let private candidateAggregateTypes (artifactType: string) : string list =
    if String.IsNullOrWhiteSpace artifactType then
        []
    elif artifactType = ArsIdentifiers.SemanticObjects.forecastPublication.Id then
        [ artifactType; "ForecastDemand" ]
    elif artifactType = ArsIdentifiers.SemanticObjects.forecastQualityAssessment.Id then
        [ artifactType; "EvaluateDemandQuality" ]
    elif artifactType = ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id then
        [ artifactType; "SenseDemand" ]
    elif
        artifactType = "DemandExceptionEvidence"
        || artifactType = ArsIdentifiers.ExternalSemanticObjects.coreException.Id
    then
        [
            "DemandExceptionEvidence"
            ArsIdentifiers.ExternalSemanticObjects.coreException.Id
            "DetectDemandExceptions"
        ]
    else
        [ artifactType ]

let private prependValue (key: 'K) (value: 'V) (map: Map<'K, 'V list>) : Map<'K, 'V list> =
    let existing = Map.tryFind key map |> Option.defaultValue []
    Map.add key (value :: existing) map

let createExplainDemandPorts
    (eventTransport: EnvelopeStoreOps)
    (traceCodec: Codec<DecisionTrace>)
    : ExplainDemand.DemandExplanation.Ports.ExplainDemandPorts * (unit -> unit) =
    let gate = new SemaphoreSlim(1, 1)
    let indexCts = new CancellationTokenSource()
    let mutable isDisposed = false
    let mutable state = TraceIndexState.empty

    let indexEnvelope (acc: TraceIndexState) (ee: EnvelopedEvent) : TraceIndexState =
        let env = ee.Envelope
        let key = (env.AggregateType, env.AggregateId)

        let refEntry: IndexedRefEntry =
            {
                EventId = env.EventId
                EventType = env.EventType
                AggregateType = env.AggregateType
                AggregateId = env.AggregateId
                OccurrenceNumber = env.OccurrenceNumber
            }

        let withRef =
            { acc with
                LastPosition = Some ee.Position
                RefsByKey = prependValue key refEntry acc.RefsByKey
            }

        match Envelope.tryGetMetadata "decisionTrace" env with
        | None -> withRef
        | Some json ->
            match traceCodec.Decode json with
            | Ok trace ->
                { withRef with
                    TracesByKey = prependValue key trace withRef.TracesByKey
                    TracesByDecisionId = Map.add trace.DecisionId trace withRef.TracesByDecisionId
                }
            | Error err ->
                let appErr =
                    ApplicationError.Infrastructure(
                        InfrastructureError.Serialization
                            $"Demand.DecisionTrace decode failed for EventId='{env.EventId}': {err}"
                    )

                eprintfn
                    $"[ExplainDemand] Indexed unreadable decisionTrace on EventId='{env.EventId}', AggregateType='{env.AggregateType}': {err}"

                { withRef with
                    TraceErrorsByKey =
                        if Map.containsKey key withRef.TraceErrorsByKey then
                            withRef.TraceErrorsByKey
                        else
                            Map.add key appErr withRef.TraceErrorsByKey
                }

    let refresh () : TaskResult<TraceIndexState, ApplicationError> =
        task {
            if isDisposed || indexCts.IsCancellationRequested then
                return Error(ApplicationError.cancelled "ExplainDemand trace index has been stopped.")
            else
                let mutable acquired = false

                try
                    try
                        do! gate.WaitAsync(indexCts.Token)
                        acquired <- true

                        if isDisposed || indexCts.IsCancellationRequested then
                            return Error(ApplicationError.cancelled "ExplainDemand trace index has been stopped.")
                        else
                            match! eventTransport.ReadAll state.LastPosition None indexCts.Token with
                            | Ok newEvents ->
                                let nextState = newEvents |> List.fold indexEnvelope state
                                state <- nextState
                                return Ok nextState
                            | Error pf -> return Error(ApplicationError.Infrastructure pf)
                    with
                    | :? OperationCanceledException ->
                        return Error(ApplicationError.cancelled "ExplainDemand trace index refresh cancelled.")
                    | :? ObjectDisposedException ->
                        return Error(ApplicationError.cancelled "ExplainDemand trace index has been stopped.")
                finally
                    if acquired then
                        try
                            gate.Release() |> ignore
                        with :? ObjectDisposedException ->
                            ()
        }

    let stop () =
        if not isDisposed then
            isDisposed <- true
            indexCts.Cancel()

            try
                gate.Wait(TimeSpan.FromSeconds(1.0)) |> ignore
            with _ ->
                ()

            gate.Dispose()
            indexCts.Dispose()

    let toRefVersion (entry: IndexedRefEntry) : Result<int, ApplicationError> =
        if entry.OccurrenceNumber > int64 Int32.MaxValue then
            Error(
                ApplicationError.Infrastructure(
                    InfrastructureError.Serialization
                        $"ExplainDemand occurrence number {entry.OccurrenceNumber} overflows Int32 for EventId='{entry.EventId}'."
                )
            )
        else
            Ok(max 1 (int entry.OccurrenceNumber))

    let ports: ExplainDemand.DemandExplanation.Ports.ExplainDemandPorts =
        {
            GetDecisionTraces =
                fun artifactType artifactId ->
                    refresh()
                    |> TaskResult.bind(fun idx ->
                        let keys = candidateAggregateTypes artifactType |> List.map(fun at -> (at, artifactId))

                        let firstErr = keys |> List.tryPick(fun k -> Map.tryFind k idx.TraceErrorsByKey)

                        match firstErr with
                        | Some err -> TaskResult.fail err
                        | None ->
                            keys
                            |> List.collect(fun k ->
                                Map.tryFind k idx.TracesByKey |> Option.defaultValue [] |> List.rev)
                            |> TaskResult.return')
            GetSourceArtifactRefs =
                fun artifactType artifactId ->
                    refresh()
                    |> TaskResult.bind(fun idx ->
                        let entries =
                            candidateAggregateTypes artifactType
                            |> List.collect(fun at ->
                                Map.tryFind (at, artifactId) idx.RefsByKey |> Option.defaultValue [] |> List.rev)

                        entries
                        |> List.fold
                            (fun accRes entry ->
                                match accRes with
                                | Error e -> Error e
                                | Ok acc ->
                                    toRefVersion entry
                                    |> Result.map(fun version ->
                                        ({
                                            ArtifactType = artifactType
                                            ArtifactId = entry.AggregateId
                                            Version = version
                                            Properties =
                                                Map
                                                    [
                                                        "EventType", entry.EventType
                                                        "AggregateType", entry.AggregateType
                                                    ]
                                        }
                                        : ExplainDemand.DemandExplanation.Model.ExplanationSourceArtifactRef)
                                        :: acc))
                            (Ok [])
                        |> Result.map List.rev
                        |> TaskResult.ofResult)
            GetCausalChain =
                fun decisionIds ->
                    refresh()
                    |> TaskResult.map(fun idx ->
                        decisionIds |> List.distinct |> List.choose(fun id -> Map.tryFind id idx.TracesByDecisionId))
        }

    (ports, stop)
