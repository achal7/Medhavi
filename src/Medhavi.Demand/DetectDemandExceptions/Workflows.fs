/// CA-D-008 — Detect Demand Exceptions Workflows
/// Traces to: FS-D-015 (Detect Demand Exception Evidence Workflow)
module Medhavi.Demand.DetectDemandExceptions.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.Model

/// Dependencies for FS-D-015 Detect Demand Exception Evidence workflow & Notification Node
type DemandExceptionWorkflowDependencies =
    {
        QualityAlertCodec: Codec<ForecastQualityAlertNotification>
        CriticalBehaviorCodec: Codec<CriticalDemandBehaviorNotification>
        ExceptionEventCodec: Codec<DemandExceptionEvent>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        ListQualityAssessments: unit -> Task<ForecastQualityAssessmentDto list>
        ExceptionApi: DetectDemandExceptions.Capabilities
        DefaultScopeId: string
    }

/// FS-D-015: Automated Detect Demand Exception Evidence Workflow
/// Triggered when forecast quality alerts (BN-D-021) or critical demand behavior (BN-D-016) arrive
let createDemandExceptionWorkflow
    (deps: DemandExceptionWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let submitException req : TaskResult<unit, ApplicationError> =
        task {
            match! deps.ExceptionApi.EvaluateException req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id then
                match deps.QualityAlertCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let scopeStr = PlanningScopeId.value notif.Scope
                    let! scopeAssessments = deps.ListQualityAssessments()

                    let priorVersions =
                        scopeAssessments
                        |> List.filter(fun a -> a.ScopeId = scopeStr)
                        |> List.collect(fun a -> a.Versions)
                        |> List.filter(fun v -> v.LifecycleState = "Published")

                    let wapeHistory =
                        priorVersions
                        |> List.map(fun v -> v.Metrics.Wape)
                        |> function
                            | [] -> None
                            | xs -> Some xs

                    let biasHistory =
                        priorVersions
                        |> List.map(fun v -> v.Metrics.ForecastBias)
                        |> function
                            | [] -> None
                            | xs -> Some xs

                    let tsHistory =
                        priorVersions
                        |> List.choose(fun v -> v.Metrics.TrackingSignal)
                        |> function
                            | [] -> None
                            | xs -> Some xs

                    let requests =
                        [
                            yield
                                {
                                    ScopeId = scopeStr
                                    EntityType = "PlanningScope"
                                    EntityId = scopeStr
                                    ExceptionType = "ForecastAccuracyDegraded"
                                    TriggeringMetric = "Wape"
                                    MetricValue = notif.Wape
                                    HistoricalValues = wapeHistory
                                }
                            yield
                                {
                                    ScopeId = scopeStr
                                    EntityType = "PlanningScope"
                                    EntityId = scopeStr
                                    ExceptionType = "ForecastBiasElevated"
                                    TriggeringMetric = "ForecastBias"
                                    MetricValue = notif.ForecastBias
                                    HistoricalValues = biasHistory
                                }
                            match notif.TrackingSignal with
                            | Some ts ->
                                yield
                                    {
                                        ScopeId = scopeStr
                                        EntityType = "PlanningScope"
                                        EntityId = scopeStr
                                        ExceptionType = "TrackingSignalDrift"
                                        TriggeringMetric = "TrackingSignal"
                                        MetricValue = ts
                                        HistoricalValues = tsHistory
                                    }
                            | None -> ()
                        ]

                    return! iterTaskResult submitException requests
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-008.BN-D-021:{envelope.EventId}: {err}"
                            )
                        )

            elif envelope.EventType = ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id then
                match deps.CriticalBehaviorCodec.Decode envelope.DataJson with
                | Ok notif ->
                    return!
                        submitException
                            {
                                ScopeId = deps.DefaultScopeId
                                EntityType = "Item"
                                EntityId = ItemId.value notif.Item
                                ExceptionType = "DemandBehaviorCritical"
                                TriggeringMetric = "DeviationMagnitudeSigma"
                                MetricValue = notif.DeviationMagnitude
                                HistoricalValues = None
                            }
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-008.BN-D-016:{envelope.EventId}: {err}"
                            )
                        )
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id
            ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-015 Governed Notification Node: Dispatches BN-D-022 / BN-D-023 strictly after EV-D-022 exists.
let createDemandExceptionNotificationNodeWorkflow
    (deps: DemandExceptionWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let dispatchRecord bnId isResolution (record: DemandExceptionEvidenceRecord) : TaskResult<unit, ApplicationError> =
        let aggId = DemandExceptionEvidenceId.value record.EvidenceId

        if not isResolution then
            match record.Severity with
            | None ->
                TaskResult.ofResult(
                    Error(
                        ApplicationError.Validation
                            [
                                (aggId,
                                 $"Cannot emit BN-D-022 for evidence '{aggId}': Severity is missing (refusing fabricated default).")
                            ]
                    )
                )
            | Some sev ->
                let notif: DemandExceptionDetectionEvidenceNotification =
                    {
                        EvidenceId = aggId
                        ExceptionType = record.ExceptionType.AsString
                        EntityType = record.PlanningEntityType
                        EntityId = record.PlanningEntityId
                        Scope = record.Scope
                        Severity = sev.AsString
                        TriggeringMetric = record.TriggeringMetric
                        MetricValue = record.MetricValue
                        ThresholdValue = record.ThresholdValue
                        Rationale = record.Rationale
                        Timestamp = record.Timestamp
                    }

                dispatchNotification
                    deps.DispatchEnvelope
                    bnId
                    ArsIdentifiers.Capabilities.detectDemandExceptions.Id
                    ArsIdentifiers.ExternalSemanticObjects.coreException.Id
                    aggId
                    notif
        else
            let notif: DemandExceptionResolutionEvidenceNotification =
                {
                    EvidenceId = aggId
                    ExceptionType = record.ExceptionType.AsString
                    EntityType = record.PlanningEntityType
                    EntityId = record.PlanningEntityId
                    Scope = record.Scope
                    ResolutionMetric = record.TriggeringMetric
                    MetricValue = record.MetricValue
                    ThresholdValue = record.ThresholdValue
                    Rationale = record.Rationale
                    Timestamp = record.Timestamp
                }

            dispatchNotification
                deps.DispatchEnvelope
                bnId
                ArsIdentifiers.Capabilities.detectDemandExceptions.Id
                ArsIdentifiers.ExternalSemanticObjects.coreException.Id
                aggId
                notif

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ExceptionEventCodec.Decode envelope.DataJson with
            | Ok(DemandExceptionDetected(_, record)) ->
                return!
                    dispatchRecord ArsIdentifiers.BusinessNotifications.demandExceptionDetectionEvidence.Id false record
            | Ok(DemandExceptionResolved(_, record)) ->
                return!
                    dispatchRecord ArsIdentifiers.BusinessNotifications.demandExceptionResolutionEvidence.Id true record
            | Ok(DemandExceptionNoEvidence _) -> return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-008.EV-D-022:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.demandExceptionEvidenceEvaluated.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
