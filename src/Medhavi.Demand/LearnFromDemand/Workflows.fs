/// CA-D-010 — Learn From Demand Workflows
/// Traces to: FS-D-017 (Establish Demand Learning Workflow)
module Medhavi.Demand.LearnFromDemand.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.LearnFromDemand.DemandLearning.Model
open Medhavi.Demand.LearnFromDemand.DemandLearning.Projections

/// Dependencies for FS-D-017 Establish Demand Learning workflow & Notification Node
type DemandLearningWorkflowDependencies =
    { QualityAlertCodec: Codec<ForecastQualityAlertNotification>
      ExceptionDetectionCodec: Codec<DemandExceptionDetectionEvidenceNotification>
      LearningEventCodec: Codec<DemandLearningEvent>
      Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      ListQualityAssessments: unit -> Task<ForecastQualityAssessmentDto list>
      ListDemandExceptions: unit -> Task<DemandExceptionEvidenceDto list>
      ListPlanningClassifications: unit -> Task<PlanningClassificationDto list>
      ListForecastPublications: unit -> Task<ForecastPublicationDto list>
      LearningApi: DemandLearningApi }

/// FS-D-017: Automated Establish Demand Learning Workflow
/// Triggered when quality alerts (BN-D-021) or exception detections (BN-D-022) complete;
/// compiles real multi-period evidence across Quality, Overrides, Exceptions, and Classifications
/// and invokes DeriveLearnings once (which derives and persists all learnings atomically).
let createDemandLearningWorkflow
    (deps: DemandLearningWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let deriveForScope (scopeStr: string) =
            task {
                let now = DateTimeOffset.UtcNow
                let windowStart = now.AddDays(-90.0)

                let! allQuality = deps.ListQualityAssessments()
                let! allExceptions = deps.ListDemandExceptions()
                let! allClassifications = deps.ListPlanningClassifications()
                let! allForecasts = deps.ListForecastPublications()

                let qualitySummaries: ForecastQualityAssessmentSummaryDto list =
                    allQuality
                    |> List.filter(fun q -> q.ScopeId = scopeStr)
                    |> List.collect(fun q ->
                        q.Versions
                        |> List.filter(fun v -> v.LifecycleState = "Published")
                        |> List.map(fun v ->
                            { Scope = scopeStr
                              PeriodStart = q.EvaluationPeriodStart
                              PeriodEnd = q.EvaluationPeriodEnd
                              Wape = v.Metrics.Wape
                              ForecastBias = v.Metrics.ForecastBias
                              TrackingSignal = v.Metrics.TrackingSignal |> Option.defaultValue 0.0m
                              ForecastAccuracy = v.Metrics.ForecastAccuracy
                              CompletenessScore = v.Metrics.CompletenessScore }))

                let overrideSummaries: PlannerOverrideSummaryDto list =
                    allForecasts
                    |> List.filter(fun f -> f.PlanningScopeId = scopeStr)
                    |> List.collect(fun f ->
                        f.Overrides
                        |> List.map(fun o ->
                            { PlannerId = o.PlannerId
                              PublicationId = f.PublicationId
                              Scope = scopeStr
                              OverriddenAt = o.Timestamp
                              OriginalValue = o.OriginalValue
                              OverrideValue = o.OverrideValue
                              ActualValue = None
                              ReasonCode = o.Justification }))

                let exceptionSummaries: DemandExceptionSummaryDto list =
                    allExceptions
                    |> List.filter(fun e -> e.ScopeId = scopeStr && not e.IsResolution)
                    |> List.map(fun e ->
                        { ExceptionType = e.ExceptionType
                          EntityType = e.EntityType
                          EntityId = e.EntityId
                          Scope = e.ScopeId
                          Severity = e.Severity
                          TriggeringMetric = e.TriggeringMetric
                          MetricValue = e.MetricValue
                          ThresholdValue = e.ThresholdValue
                          DetectedAt = e.Timestamp })

                let classificationChanges: ClassificationChangeSummaryDto list =
                    allClassifications
                    |> List.collect(fun c ->
                        c.ChangeEvents
                        |> List.map(fun ch ->
                            { EntityType = c.EntityType
                              EntityId = c.EntityId
                              Scope = scopeStr
                              Scheme = c.ClassificationType
                              PreviousClassification = ch.PreviousClassification |> Option.defaultValue "Unclassified"
                              NewClassification = ch.NewClassification
                              ChangedAt = ch.Timestamp }))

                let bundle: HistoricalDemandEvidenceBundleDto =
                    { Scope = scopeStr
                      WindowStart = windowStart
                      WindowEnd = now
                      QualityAssessments = qualitySummaries
                      PlannerOverrides = overrideSummaries
                      DemandExceptions = exceptionSummaries
                      ClassificationChanges = classificationChanges }

                let req: DeriveDemandLearningsReq =
                    { Scope = scopeStr
                      WindowStart = windowStart
                      WindowEnd = now
                      EvidenceBundle = bundle }

                match! deps.LearningApi.DeriveLearnings req with
                | Ok _ -> ()
                | Error err -> eprintfn $"[CA-D-010 FS-D-017] DeriveLearnings failed for '{scopeStr}': {err.Message}"
            }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                if envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id then
                    match deps.QualityAlertCodec.Decode envelope.DataJson with
                    | Ok notif -> do! deriveForScope(PlanningScopeId.value notif.Scope)
                    | Error err -> eprintfn $"[CA-D-010 FS-D-017] BN-D-021 decode failed: {err}"
                elif envelope.EventType = ArsIdentifiers.BusinessNotifications.demandExceptionDetectionEvidence.Id then
                    match deps.ExceptionDetectionCodec.Decode envelope.DataJson with
                    | Ok notif -> do! deriveForScope(PlanningScopeId.value notif.Scope)
                    | Error err -> eprintfn $"[CA-D-010 FS-D-017] BN-D-022 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id
              ArsIdentifiers.BusinessNotifications.demandExceptionDetectionEvidence.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-017 Governed Notification Node: Dispatches BN-D-025 strictly after EV-D-025 exists.
let createDemandLearningNotificationNodeWorkflow
    (deps: DemandLearningWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.LearningEventCodec.Decode envelope.DataJson with
                | Ok(DemandLearningEstablished domainAgg) ->
                    let dto = mapToDto domainAgg

                    let notif: DemandLearningEstablishedNotification =
                        { LearningId = dto.LearningId
                          Scope = domainAgg.Scope
                          LearningType = dto.LearningType
                          LearningStatement = dto.LearningStatement
                          PatternConfidence = dto.PatternConfidence
                          InterventionConfidence = dto.InterventionConfidence
                          SupportingEvidenceCount = dto.SupportingEvidence.Length
                          PolicyVersion = dto.PolicyVersion
                          Timestamp = domainAgg.CreatedAt }

                    match!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.demandLearningEstablished.Id
                            ArsIdentifiers.Capabilities.learnFromDemand.Id
                            ArsIdentifiers.SemanticObjects.demandLearning.Id
                            dto.LearningId
                            notif
                    with
                    | Ok() -> ()
                    | Error err -> eprintfn $"[CA-D-010 NotificationNode] BN-D-025 dispatch error: {err.Message}"
                | Error err -> eprintfn $"[CA-D-010 NotificationNode] EV-D-025 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandLearningEstablished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
