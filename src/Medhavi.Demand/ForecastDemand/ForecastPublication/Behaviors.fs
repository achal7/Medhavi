/// Forecast Demand Aggregate Behaviors
/// Traces to: AB-D-005, AB-D-006, AB-D-007, AB-D-008, AB-D-009 (Specification Chapter 4.3.1)
module Medhavi.Demand.ForecastDemand.ForecastPublication.Behaviors

open System
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Contracts.Decision
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Demand
open Model
open Policies
open Rules
open Decisions
open Algorithms

let private buildTrace policyId policyVersion decisionId decisionOutcome state events summary =
    buildDecisionWithTrace
        evolve
        state
        events
        decisionId
        []
        ArsIdentifiers.Capabilities.forecastDemand.Id
        decisionOutcome
        policyId
        policyVersion
        [ ArsIdentifiers.SemanticObjects.forecastPublication.Id ]
        (Some summary)

/// AB-D-005: Initiate Forecast Cycle
let initiateCycle: Decide<ForecastPublication, InitiateForecastCycleCmd, ForecastPublicationEvent> =
    fun (cmd: InitiateForecastCycleCmd) (state: ForecastPublication option) ->
        result {
            match state with
            | Some _ ->
                return!
                    Error(
                        DomainError.conflict(
                            "Forecast Publication cycle already exists for this ID",
                            ArsIdentifiers.Capabilities.forecastDemand.Id
                        )
                    )
            | None ->
                let initialVersion: ForecastPublicationVersion =
                    { VersionNumber = 1
                      Lines = []
                      Assumptions = []
                      Overrides = []
                      ConfidenceIndex = 0.0m
                      CompletenessScore = 0.0m
                      ChampionModelId = "AutoSelect"
                      GenerationContextId = ForecastPublicationId.value cmd.PublicationId
                      CycleInitiationTime = cmd.InitiationTime
                      CycleInitiationReason = cmd.InitiationReason
                      GenerationStatus = Initialized
                      PublicationTime = None }

                let initialPub: ForecastPublication =
                    { PublicationId = cmd.PublicationId
                      PlanningScope = cmd.PlanningScope
                      HorizonStart = cmd.HorizonStart
                      HorizonEnd = cmd.HorizonEnd
                      Versions = [ initialVersion ]
                      CurrentState = Initialized }

                let events = [ ForecastCycleEstablished initialPub ]

                let decision: DecisionOutcome<string> =
                    { Outcome = "ForecastCycleEstablished"
                      Evaluations = [] }

                return
                    buildTrace
                        None
                        None
                        ArsIdentifiers.Capabilities.forecastDemand.Id
                        decision
                        None
                        events
                        (sprintf
                            "Forecast cycle established for planning scope %s"
                            (PlanningScopeId.value cmd.PlanningScope))
        }

/// AB-D-006: Select Champion Forecasting Model
let selectChampionModel
    (governancePolicy: ForecastModelGovernancePolicy)
    (modelParamsPolicy: ForecastModelParametersPolicy)
    : Decide<ForecastPublication, SelectChampionModelCmd, ForecastPublicationEvent> =
    fun (cmd: SelectChampionModelCmd) (state: ForecastPublication option) ->
        result {
            match state with
            | None ->
                return!
                    Error(DomainError.notFound("ForecastPublication", ForecastPublicationId.value cmd.PublicationId))
            | Some current when current.CurrentState = Published || current.CurrentState = Superseded ->
                return!
                    Error(
                        DomainError.conflict(
                            "BR-D-108: Published or Superseded Forecast Publication cannot modify champion model",
                            ArsIdentifiers.Capabilities.forecastDemand.Id
                        )
                    )
            | Some current ->
                let activeVersion = current.Versions |> List.head

                let (wapeOpt, periodsOpt) =
                    match cmd.WapeImprovementPercentage, cmd.EvaluationPeriodsCount with
                    | Some w, Some p -> (Some w, Some p)
                    | _ ->
                        match
                            evaluateChallengerHoldout
                                activeVersion.ChampionModelId
                                cmd.ChampionModelId
                                cmd.HistoricalSeries
                                governancePolicy.MinEvaluationPeriods
                                modelParamsPolicy
                        with
                        | Some(w, p) -> (Some w, Some p)
                        | None -> (cmd.WapeImprovementPercentage, cmd.EvaluationPeriodsCount)

                let input: ChampionModelSelectionInput =
                    { CandidateModelId = cmd.ChampionModelId
                      WapeImprovementPercentage = wapeOpt
                      EvaluationPeriodsCount = periodsOpt
                      Policy = governancePolicy }

                let! decision =
                    Decisions.selectChampionModel Rules.championModelRules input activeVersion.ChampionModelId

                let updatedVersion =
                    { activeVersion with
                        ChampionModelId = decision.Outcome.SelectedModelId }

                let updatedPub =
                    { current with
                        Versions = updatedVersion :: current.Versions.Tail }

                let events = [ ChampionModelSelected(updatedPub, decision.Outcome.SelectedModelId) ]

                return
                    buildTrace
                        (Some governancePolicy.PolicyId)
                        (Some governancePolicy.Version)
                        ArsIdentifiers.Decisions.selectChampionModel.Id
                        decision
                        (Some current)
                        events
                        decision.Outcome.Rationale
        }

/// AB-D-007: Produce Forecast Projection
let produceProjection
    (unforecastablePolicy: UnforecastableSeriesPolicy)
    (modelParamsPolicy: ForecastModelParametersPolicy)
    : Decide<ForecastPublication, ProduceForecastProjectionCmd, ForecastPublicationEvent> =
    fun (cmd: ProduceForecastProjectionCmd) (state: ForecastPublication option) ->
        result {
            match state with
            | None ->
                return!
                    Error(DomainError.notFound("ForecastPublication", ForecastPublicationId.value cmd.PublicationId))
            | Some current when current.CurrentState = Published || current.CurrentState = Superseded ->
                return!
                    Error(
                        DomainError.conflict(
                            "BR-D-108: Published or Superseded Forecast Publication is immutable",
                            ArsIdentifiers.Capabilities.forecastDemand.Id
                        )
                    )
            | Some current ->
                let! activeVersion =
                    match current.Versions with
                    | [] ->
                        Error(
                            DomainError.conflict(
                                $"ForecastPublication '{ForecastPublicationId.value current.PublicationId}' has no active version.",
                                ArsIdentifiers.Capabilities.forecastDemand.Id
                            )
                        )
                    | v :: _ -> Ok v

                let horizonSteps = max 1 cmd.Buckets.Length

                let buildSeriesLines (seriesKey: string, dataPoints: HistoricalDemandDataPoint list) : Result<ForecastLine list, DomainError> =
                    if dataPoints.IsEmpty then
                        Ok []
                    else
                        let firstPoint = dataPoints.Head
                        let values = dataPoints |> List.map(fun dp -> Quantity.value dp.Quantity)
                        let zeroCount = values |> List.filter(fun v -> v = 0.0m) |> List.length

                        let sparsity =
                            if values.Length > 0 then
                                (decimal zeroCount / decimal values.Length) * 100.0m
                            else
                                0.0m

                        let input: SeriesForecastabilityInput =
                            { HistoricalDataPointCount = values.Length
                              SparsityZeroPercentage = sparsity
                              Policy = unforecastablePolicy }

                        result {
                            let! forecastabilityDecision =
                                Decisions.evaluateSeriesForecastability Rules.seriesForecastabilityRules input

                            let (isForecastable, fallbackMethodName) =
                                if forecastabilityDecision.Outcome.IsForecastable then
                                    (true, None)
                                else
                                    (false, Some(sprintf "%A" unforecastablePolicy.DefaultFallbackMethod))

                            let projections = forecastSeries values horizonSteps cmd.ChampionModelId modelParamsPolicy

                            let! lines =
                                cmd.Buckets
                                |> List.mapi(fun bucketIdx bucket -> (bucketIdx, bucket))
                                |> List.fold
                                    (fun accRes (bucketIdx, bucket) ->
                                        result {
                                            let! acc = accRes

                                            let (meanVal, lowerVal, upperVal) =
                                                if bucketIdx < projections.Length then
                                                    projections.[bucketIdx]
                                                else
                                                    (0.0m, 0.0m, 0.0m)

                                            let statisticalMean = max 0.0m meanVal

                                            let matchingInterventions =
                                                cmd.PublishedInterventions
                                                |> List.filter(fun iv ->
                                                    iv.Item = firstPoint.Item
                                                    && iv.Location = firstPoint.Location
                                                    && iv.TemporalValidityStart <= bucket.End
                                                    && iv.TemporalValidityEnd >= bucket.Start)

                                            let totalLift =
                                                matchingInterventions
                                                |> List.sumBy(fun iv -> Quantity.value iv.AssessedDemandLift)
                                                |> max 0.0m

                                            let finalMean = statisticalMean + totalLift
                                            let finalLower = max 0.0m lowerVal + totalLift
                                            let finalUpper = max 0.0m upperVal + totalLift

                                            let mapQtyErr field err =
                                                DomainError.validation $"Invalid {field} quantity: %A{err}"

                                            let! originalMeanOpt =
                                                if totalLift > 0.0m then
                                                    Quantity.create statisticalMean
                                                    |> Result.map Some
                                                    |> Result.mapError(mapQtyErr "OriginalMean")
                                                else
                                                    Ok None

                                            let provenance =
                                                if List.isEmpty matchingInterventions then
                                                    cmd.ChampionModelId
                                                else
                                                    let refs =
                                                        matchingInterventions
                                                        |> List.map(fun iv -> DemandInterventionImpactId.value iv.ImpactId)
                                                        |> String.concat "+"
                                                    $"{cmd.ChampionModelId} + Intervention({refs})"

                                            let! lowerQty = Quantity.create finalLower |> Result.mapError(mapQtyErr "Lower")
                                            let! upperQty = Quantity.create finalUpper |> Result.mapError(mapQtyErr "Upper")
                                            let! meanQty = Quantity.create finalMean |> Result.mapError(mapQtyErr "Mean")

                                            let interval: PredictionInterval =
                                                { Lower = lowerQty
                                                  Upper = upperQty
                                                  ConfidenceLevel = modelParamsPolicy.PredictionIntervalConfidence }

                                            let line =
                                                { LineId = sprintf "%s-B%d" seriesKey bucketIdx
                                                  Item = firstPoint.Item
                                                  Location = firstPoint.Location
                                                  Bucket = bucket
                                                  Mean = meanQty
                                                  Interval = Some interval
                                                  ConfidenceScore = if isForecastable then 0.85m else 0.40m
                                                  ModelProvenance = provenance
                                                  IsOverride = false
                                                  OriginalMean = originalMeanOpt
                                                  UnforecastableFlag = not isForecastable
                                                  UnforecastableReason =
                                                    if not isForecastable then
                                                        Some forecastabilityDecision.Outcome.Rationale
                                                    else
                                                        None
                                                  FallbackMethod = fallbackMethodName }

                                            return line :: acc
                                        })
                                    (Ok [])

                            return List.rev lines
                        }

                let! allLines =
                    cmd.HistoricalData
                    |> Map.toList
                    |> List.fold
                        (fun accRes entry ->
                            result {
                                let! acc = accRes
                                let! lines = buildSeriesLines entry
                                return List.rev lines @ acc
                            })
                        (Ok [])
                    |> Result.map List.rev

                let totalSeries = max 1 (cmd.HistoricalData.Count)
                let validForecasts = allLines |> List.filter(fun l -> not l.UnforecastableFlag) |> List.length
                let completeness = (decimal validForecasts / decimal(max 1 allLines.Length)) * 100.0m

                let avgConfidence =
                    if allLines.IsEmpty then
                        0.0m
                    else
                        (allLines |> List.sumBy(fun l -> l.ConfidenceScore)) / decimal allLines.Length

                let updatedVersion =
                    { activeVersion with
                        Lines = allLines
                        ConfidenceIndex = avgConfidence
                        CompletenessScore = completeness
                        GenerationStatus = Generated }

                let updatedPub =
                    { current with
                        Versions = updatedVersion :: current.Versions.Tail
                        CurrentState = Generated }

                let events = [ ForecastProjectionProduced updatedPub ]

                let decision: DecisionOutcome<string> =
                    { Outcome = "ForecastProjectionProduced"
                      Evaluations = [] }

                return
                    buildTrace
                        (Some modelParamsPolicy.PolicyId)
                        (Some modelParamsPolicy.Version)
                        ArsIdentifiers.Decisions.generateForecastForSeries.Id
                        decision
                        (Some current)
                        events
                        (sprintf
                            "Forecast projection produced for %d lines with completeness %.1f%% and confidence %.2f"
                            allLines.Length
                            completeness
                            avgConfidence)
        }

/// AB-D-008: Apply Planner Override
let applyPlannerOverride
    (overridePolicy: ForecastOverrideAuthorizationPolicy)
    : Decide<ForecastPublication, ApplyPlannerOverrideCmd, ForecastPublicationEvent> =
    fun (cmd: ApplyPlannerOverrideCmd) (state: ForecastPublication option) ->
        result {
            match state with
            | None ->
                return!
                    Error(DomainError.notFound("ForecastPublication", ForecastPublicationId.value cmd.PublicationId))
            | Some current when
                current.CurrentState <> Generated
                && current.CurrentState <> Overridden
                && current.CurrentState <> Ready ->
                return!
                    Error(
                        DomainError.conflict(
                            sprintf
                                "BR-D-108 / DE-D-005: Overrides apply only to populated Draft publications (current state: %A)"
                                current.CurrentState,
                            ArsIdentifiers.Capabilities.forecastDemand.Id
                        )
                    )
            | Some current ->
                let activeVersion = current.Versions |> List.head

                let targetLineOpt =
                    activeVersion.Lines
                    |> List.tryFind(fun l ->
                        l.Item = cmd.Item && l.Location = cmd.Location && l.Bucket.Start = cmd.BucketStart)

                match targetLineOpt with
                | None ->
                    return!
                        Error(
                            DomainError.notFound(
                                "ForecastLine",
                                sprintf
                                    "%s-%s-%A"
                                    (ItemId.value cmd.Item)
                                    (LocationId.value cmd.Location)
                                    cmd.BucketStart
                            )
                        )
                | Some targetLine ->
                    let originalQty = Quantity.value targetLine.Mean
                    let newQty = Quantity.value cmd.NewValue

                    let input: OverrideEvaluationInput =
                        { OriginalValue = originalQty
                          OverrideValue = newQty
                          Justification = cmd.Justification
                          IsDemandManagerApproved = cmd.IsDemandManagerApproved
                          Policy = overridePolicy }

                    let! decision = Decisions.evaluateForecastOverride Rules.overrideEvaluationRules input

                    if not decision.Outcome.IsAccepted then
                        return!
                            Error(
                                DomainError.conflict(
                                    decision.Outcome.Rationale,
                                    ArsIdentifiers.Capabilities.forecastDemand.Id
                                )
                            )
                    else
                        let overrideEntity: ForecastOverride =
                            { OverrideId = sprintf "OVR-%s-%A" targetLine.LineId cmd.OverrideTime
                              Item = cmd.Item
                              Location = cmd.Location
                              BucketStart = cmd.BucketStart
                              OriginalValue = targetLine.Mean
                              OverrideValue = cmd.NewValue
                              PlannerId = cmd.PlannerId
                              Justification = cmd.Justification
                              Timestamp = cmd.OverrideTime }

                        let updatedLines =
                            activeVersion.Lines
                            |> List.map(fun l ->
                                if l.LineId = targetLine.LineId then
                                    { l with
                                        Mean = cmd.NewValue
                                        IsOverride = true
                                        OriginalMean = Some(l.OriginalMean |> Option.defaultValue l.Mean) }
                                else
                                    l)

                        let updatedVersion =
                            { activeVersion with
                                Lines = updatedLines
                                Overrides = overrideEntity :: activeVersion.Overrides
                                GenerationStatus = Overridden }

                        let updatedPub =
                            { current with
                                Versions = updatedVersion :: current.Versions.Tail
                                CurrentState = Overridden }

                        let events = [ ForecastOverrideRecorded(updatedPub, overrideEntity) ]

                        return
                            buildTrace
                                (Some overridePolicy.PolicyId)
                                (Some overridePolicy.Version)
                                ArsIdentifiers.Decisions.evaluateForecastOverride.Id
                                decision
                                (Some current)
                                events
                                decision.Outcome.Rationale
        }

/// AB-D-009: Publish Forecast Publication
let publishPublication
    (governancePolicy: ForecastPublicationGovernancePolicy)
    : Decide<ForecastPublication, PublishForecastPublicationCmd, ForecastPublicationEvent> =
    fun (cmd: PublishForecastPublicationCmd) (state: ForecastPublication option) ->
        result {
            match state with
            | None ->
                return!
                    Error(DomainError.notFound("ForecastPublication", ForecastPublicationId.value cmd.PublicationId))
            | Some current when current.CurrentState = Published || current.CurrentState = Superseded ->
                return!
                    Error(
                        DomainError.conflict(
                            sprintf
                                "BR-D-108: ForecastPublication cannot be published from terminal state %A"
                                current.CurrentState,
                            ArsIdentifiers.Capabilities.forecastDemand.Id
                        )
                    )
            | Some current ->
                let activeVersion = current.Versions |> List.head

                let allSignedOff =
                    activeVersion.Assumptions
                    |> List.forall(fun a -> a.SignoffStatus = Approved)

                let input: PublicationApprovalInput =
                    { CompletenessScore = activeVersion.CompletenessScore
                      ConfidenceIndex = activeVersion.ConfidenceIndex
                      LineCount = activeVersion.Lines.Length
                      AllAssumptionsSignedOff = allSignedOff
                      Policy = governancePolicy }

                let! decision = Decisions.evaluatePublicationApproval Rules.publicationApprovalRules input

                match decision.Outcome.SelectedAlternative with
                | Decisions.PublishAutomatically ->
                    let updatedVersion =
                        { activeVersion with
                            GenerationStatus = Published
                            PublicationTime = Some cmd.PublicationTime }

                    let updatedPub =
                        { current with
                            Versions = updatedVersion :: current.Versions.Tail
                            CurrentState = Published }

                    let events =
                        [ ForecastPublicationPublished(updatedPub, activeVersion.VersionNumber, cmd.PublicationTime) ]

                    return
                        buildTrace
                            (Some governancePolicy.PolicyId)
                            (Some governancePolicy.Version)
                            ArsIdentifiers.Decisions.approveForecastPublication.Id
                            decision
                            (Some current)
                            events
                            decision.Outcome.Rationale

                | Decisions.RequirePlannerApproval reason ->
                    let updatedVersion =
                        { activeVersion with
                            GenerationStatus = Ready }

                    let updatedPub =
                        { current with
                            Versions = updatedVersion :: current.Versions.Tail
                            CurrentState = Ready }

                    let events = [ ForecastPublicationApprovalRequested(updatedPub, reason) ]

                    return
                        buildTrace
                            (Some governancePolicy.PolicyId)
                            (Some governancePolicy.Version)
                            ArsIdentifiers.Decisions.approveForecastPublication.Id
                            decision
                            (Some current)
                            events
                            decision.Outcome.Rationale

                | Decisions.SuppressPublication reason ->
                    let events = [ ForecastPublicationSuppressed(current, reason) ]

                    return
                        buildTrace
                            (Some governancePolicy.PolicyId)
                            (Some governancePolicy.Version)
                            ArsIdentifiers.Decisions.approveForecastPublication.Id
                            decision
                            (Some current)
                            events
                            decision.Outcome.Rationale
        }

/// AB-D-009 / BR-D-107: Supersede an existing Published Forecast Publication when a newer version is released
let supersedePublication: Decide<ForecastPublication, SupersedeForecastPublicationCmd, ForecastPublicationEvent> =
    fun (cmd: SupersedeForecastPublicationCmd) (state: ForecastPublication option) ->
        result {
            match state with
            | None ->
                return!
                    Error(DomainError.notFound("ForecastPublication", ForecastPublicationId.value cmd.PublicationId))
            | Some current when current.CurrentState <> Published ->
                return!
                    Error(
                        DomainError.conflict(
                            sprintf "Only Published ForecastPublications can be superseded (state: %A)" current.CurrentState,
                            ArsIdentifiers.Capabilities.forecastDemand.Id
                        )
                    )
            | Some current ->
                let activeVersion = current.Versions |> List.head

                let updatedVersion =
                    { activeVersion with
                        GenerationStatus = Superseded }

                let updatedPub =
                    { current with
                        Versions = updatedVersion :: current.Versions.Tail
                        CurrentState = Superseded }

                let events =
                    [ ForecastPublicationSuperseded(updatedPub, cmd.SupersededByPublicationId) ]

                let decision: DecisionOutcome<string> =
                    { Outcome = "Superseded"
                      Evaluations = [] }

                return
                    buildTrace
                        None
                        None
                        ArsIdentifiers.Capabilities.forecastDemand.Id
                        decision
                        (Some current)
                        events
                        (sprintf
                            "Superseded by ForecastPublication %s under BR-D-107"
                            (ForecastPublicationId.value cmd.SupersededByPublicationId))
        }
