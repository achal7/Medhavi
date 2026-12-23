module Medhavi.Client.Demand.Learning.DemandLearningActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveLearning (ctx: ActionExecutionContext) : Task<Result<DemandLearningDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.LearnFromDemand.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let deriveLearnings: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.LearnFromDemand.Commands

            let scopeOpt =
                match ctx.Payload with
                | CustomParameters p ->
                    match Map.tryFind "Scope" p with
                    | Some(StringValue s) when not(String.IsNullOrWhiteSpace s) -> Some(s.Trim())
                    | _ -> ctx.PlanningContext.ScopeId
                | _ -> ctx.PlanningContext.ScopeId

            match scopeOpt with
            | None -> return Error "No planning scope configured in PlanningContext to derive learnings."
            | Some scope ->
                let! allQualities = ctx.Domain.Demand.EvaluateDemandQuality.Queries.GetAll()
                let! allPubs = ctx.Domain.Demand.ForecastDemand.Queries.GetAll()
                let! allExceptions = ctx.Domain.Demand.DetectDemandExceptions.Queries.GetAll()
                let! allClassifications = ctx.Domain.Demand.SegmentDemand.Queries.GetAll()

                let qualitySummaries: ForecastQualityAssessmentSummaryDto list =
                    allQualities
                    |> List.filter(fun q -> q.ScopeId = scope)
                    |> List.map(fun q ->
                        {
                            Scope = q.ScopeId
                            PeriodStart = q.EvaluationPeriodStart
                            PeriodEnd = q.EvaluationPeriodEnd
                            Wape = q.LatestMetrics.Wape
                            ForecastBias = q.LatestMetrics.ForecastBias
                            TrackingSignal = q.LatestMetrics.TrackingSignal //|> Option.defaultValue 0.0m
                            ForecastAccuracy = q.LatestMetrics.ForecastAccuracy
                            CompletenessScore = q.LatestMetrics.CompletenessScore
                        })

                let overrideSummaries: PlannerOverrideSummaryDto list =
                    allPubs
                    |> List.filter(fun p -> p.PlanningScopeId = scope)
                    |> List.collect(fun p ->
                        p.Overrides
                        |> List.map(fun ov ->
                            {
                                PlannerId = ov.PlannerId
                                PublicationId = p.PublicationId
                                Scope = p.PlanningScopeId
                                OverriddenAt = ov.Timestamp
                                OriginalValue = ov.OriginalValue
                                OverrideValue = ov.OverrideValue
                                ActualValue = None
                                ReasonCode = ov.Justification
                            }))

                let exceptionSummaries: DemandExceptionSummaryDto list =
                    allExceptions
                    |> List.filter(fun ex -> ex.ScopeId = scope)
                    |> List.map(fun ex ->
                        {
                            ExceptionType = ex.ExceptionType
                            EntityType = ex.EntityType
                            EntityId = ex.EntityId
                            Scope = ex.ScopeId
                            Severity = ex.Severity
                            TriggeringMetric = ex.TriggeringMetric
                            MetricValue = ex.MetricValue
                            ThresholdValue = ex.ThresholdValue
                            DetectedAt = ex.Timestamp
                        })

                let classChanges: ClassificationChangeSummaryDto list =
                    allClassifications
                    |> List.collect(fun c ->
                        c.ChangeEvents
                        |> List.map(fun evt ->
                            {
                                EntityType = c.EntityType
                                EntityId = c.EntityId
                                Scope = scope
                                Scheme = c.ClassificationType
                                PreviousClassification =
                                    evt.PreviousClassification |> Option.defaultValue "Unclassified"
                                NewClassification = evt.NewClassification
                                ChangedAt = evt.Timestamp
                            }))

                let allStarts =
                    (qualitySummaries |> List.map(fun q -> q.PeriodStart))
                    @ (overrideSummaries |> List.map(fun o -> o.OverriddenAt))
                    @ (exceptionSummaries |> List.map(fun e -> e.DetectedAt))
                    @ (classChanges |> List.map(fun c -> c.ChangedAt))

                let allEnds =
                    (qualitySummaries |> List.map(fun q -> q.PeriodEnd))
                    @ (overrideSummaries |> List.map(fun o -> o.OverriddenAt))
                    @ (exceptionSummaries |> List.map(fun e -> e.DetectedAt))
                    @ (classChanges |> List.map(fun c -> c.ChangedAt))

                let wStart =
                    if List.isEmpty allStarts then
                        ctx.PlanningContext.Horizon.Start
                    else
                        List.min allStarts

                let wEnd =
                    let rawEnd =
                        if List.isEmpty allEnds then
                            ctx.PlanningContext.Horizon.End
                        else
                            List.max allEnds

                    if rawEnd > wStart then rawEnd else wStart.AddDays(1.0)

                let evidenceBundle: HistoricalDemandEvidenceBundleDto =
                    {
                        Scope = scope
                        WindowStart = wStart
                        WindowEnd = wEnd
                        QualityAssessments = qualitySummaries
                        PlannerOverrides = overrideSummaries
                        DemandExceptions = exceptionSummaries
                        ClassificationChanges = classChanges
                    }

                let req: DeriveDemandLearningsReq =
                    {
                        Scope = scope
                        WindowStart = wStart
                        WindowEnd = wEnd
                        EvidenceBundle = evidenceBundle
                    }

                match! api.DeriveLearnings req with
                | Ok learnings ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Derived {learnings.Length} learning insights for scope '{scope}' from live Quality ({qualitySummaries.Length}), Overrides ({overrideSummaries.Length}), Exceptions ({exceptionSummaries.Length}), and Classification ({classChanges.Length}) evidence.",
                                [ DemandLearningGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let recordLearning: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.LearnFromDemand.Commands

            match! resolveLearning ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

                let reqResult: Result<RecordDemandLearningReq, string> =
                    match existingOpt with
                    | Some dto ->
                        Ok
                            {
                                LearningId = dto.LearningId
                                Scope = dto.Scope
                                LearningType = dto.LearningType
                                LearningStatement = dto.LearningStatement
                                PatternConfidence = dto.PatternConfidence
                                InterventionConfidence = dto.InterventionConfidence
                                SupportingEvidence = dto.SupportingEvidence
                                ImprovementOpportunities = dto.ImprovementOpportunities
                                PolicyVersion = dto.PolicyVersion
                            }
                    | None ->
                        match ctx.Payload with
                        | CustomParameters p ->
                            let scopeOpt =
                                match Map.tryFind "Scope" p with
                                | Some(StringValue s) when not(String.IsNullOrWhiteSpace s) -> Some(s.Trim())
                                | _ -> ctx.PlanningContext.ScopeId

                            let lTypeOpt =
                                match Map.tryFind "LearningType" p with
                                | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> Some(t.Trim())
                                | _ -> None

                            let stmtOpt =
                                match Map.tryFind "LearningStatement" p with
                                | Some(StringValue st) when not(String.IsNullOrWhiteSpace st) -> Some(st.Trim())
                                | _ -> None

                            let patConfOpt =
                                match Map.tryFind "PatternConfidence" p with
                                | Some(DecimalValue d) -> Some d
                                | _ -> None

                            let intConfOpt =
                                match Map.tryFind "InterventionConfidence" p with
                                | Some(DecimalValue d) -> Some d
                                | _ -> None

                            match scopeOpt, lTypeOpt, stmtOpt, patConfOpt, intConfOpt with
                            | Some sc, Some lt, Some st, Some pc, Some ic ->
                                let lId =
                                    ActionHandler.trySingleTarget ctx
                                    |> Option.defaultValue($"LRN-{Guid.NewGuid().ToString().Substring(0, 8)}")

                                Ok
                                    {
                                        LearningId = lId
                                        Scope = sc
                                        LearningType = lt
                                        LearningStatement = st
                                        PatternConfidence = pc
                                        InterventionConfidence = ic
                                        SupportingEvidence = []
                                        ImprovementOpportunities = []
                                        PolicyVersion = "PO-D-048:v1"
                                    }
                            | _ ->
                                Error
                                    "Scope, LearningType, LearningStatement, PatternConfidence, and InterventionConfidence are required."
                        | _ ->
                            Error "Select an existing learning insight or provide full learning details via the form."

                match reqResult with
                | Error msg -> return Error msg
                | Ok req ->
                    match! api.RecordLearning req with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Learning insight '{dto.LearningId}' permanently recorded for '{dto.Scope}'.",
                                    [ DemandLearningGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [
        DemandLearningGrid.DemandLearningActions.deriveLearnings.Id, deriveLearnings
        DemandLearningGrid.DemandLearningActions.recordLearning.Id, recordLearning
    ]
