/// CA-D-009 — Explain Demand Workflows
/// Traces to: FS-D-016 (Establish Demand Explanation Workflow)
module Medhavi.Demand.ExplainDemand.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ExplainDemand.DemandExplanation
open Medhavi.Demand.ExplainDemand.DemandExplanation.Model

/// Dependencies for FS-D-016 Establish Demand Explanation workflow & Notification Node
type DemandExplanationWorkflowDependencies =
    {
        ForecastPublishedCodec: Codec<ForecastPublishedNotification>
        QualityAlertCodec: Codec<ForecastQualityAlertNotification>
        CriticalBehaviorCodec: Codec<CriticalDemandBehaviorNotification>
        ExceptionDetectionCodec: Codec<DemandExceptionDetectionEvidenceNotification>
        ExplanationEventCodec: Codec<DemandExplanationEvent>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        ExplanationApi: ExplainDemand.Capabilities
    }

/// FS-D-016: Automated Establish Demand Explanation Workflow
/// Triggered by governed forecast publications (BN-D-011), quality alerts (BN-D-021),
/// critical demand behavior (BN-D-016), or demand exception detections (BN-D-022).
let createDemandExplanationWorkflow
    (deps: DemandExplanationWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let submit req : TaskResult<unit, ApplicationError> =
        task {
            match! deps.ExplanationApi.EstablishExplanation req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let buildEnvelopeRef artifactType artifactId version (props: (string * string) list) : PreservedEvidenceRefDto =
        {
            ArtifactType = artifactType
            ArtifactId = artifactId
            Version = version
            Properties = Map.ofList props
        }

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                match deps.ForecastPublishedCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let evRef =
                        buildEnvelopeRef
                            ArsIdentifiers.SemanticObjects.forecastPublication.Id
                            notif.PublicationId
                            notif.VersionNumber
                            [
                                "PlanningScopeId", PlanningScopeId.value notif.PlanningScopeId
                                "ChampionModelId", notif.ChampionModelId
                                "LineCount", string notif.LineCount
                            ]

                    return!
                        submit
                            {
                                ExplainedArtifactType = ArsIdentifiers.SemanticObjects.forecastPublication.Id
                                ExplainedArtifactId = notif.PublicationId
                                Version = max 1 notif.VersionNumber
                                TemplateVersion = None
                                WhatIfAssumption = None
                                EvidenceRefs = [ evRef ]
                            }
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-009.BN-D-011:{envelope.EventId}: {err}"
                            )
                        )

            elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id then
                match deps.QualityAlertCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let evRef =
                        buildEnvelopeRef
                            ArsIdentifiers.SemanticObjects.forecastQualityAssessment.Id
                            notif.AssessmentId
                            notif.VersionNumber
                            [
                                "Scope", PlanningScopeId.value notif.Scope
                                "QualityState", notif.QualityState
                                "Wape", sprintf "%.2f" notif.Wape
                                "ForecastBias", sprintf "%.2f" notif.ForecastBias
                            ]

                    return!
                        submit
                            {
                                ExplainedArtifactType = ArsIdentifiers.SemanticObjects.forecastQualityAssessment.Id
                                ExplainedArtifactId = notif.AssessmentId
                                Version = max 1 notif.VersionNumber
                                TemplateVersion = None
                                WhatIfAssumption = None
                                EvidenceRefs = [ evRef ]
                            }
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-009.BN-D-021:{envelope.EventId}: {err}"
                            )
                        )

            elif envelope.EventType = ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id then
                match deps.CriticalBehaviorCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let targetId = $"{ItemId.value notif.Item}-{LocationId.value notif.Location}"

                    let evRef =
                        buildEnvelopeRef
                            ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                            targetId
                            (max 1 (int envelope.OccurrenceNumber))
                            [
                                "Item", ItemId.value notif.Item
                                "Location", LocationId.value notif.Location
                                "Direction", notif.Direction
                                "DeviationMagnitude", sprintf "%.2f" notif.DeviationMagnitude
                                "ActionRequired", notif.ActionRequired
                            ]

                    return!
                        submit
                            {
                                ExplainedArtifactType = ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                                ExplainedArtifactId = targetId
                                Version = max 1 (int envelope.OccurrenceNumber)
                                TemplateVersion = None
                                WhatIfAssumption = None
                                EvidenceRefs = [ evRef ]
                            }
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-009.BN-D-016:{envelope.EventId}: {err}"
                            )
                        )

            elif envelope.EventType = ArsIdentifiers.BusinessNotifications.demandExceptionDetectionEvidence.Id then
                match deps.ExceptionDetectionCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let evRef =
                        buildEnvelopeRef
                            ArsIdentifiers.ExternalSemanticObjects.coreException.Id
                            notif.EvidenceId
                            (max 1 (int envelope.OccurrenceNumber))
                            [
                                "ExceptionType", notif.ExceptionType
                                "Severity", notif.Severity
                                "TriggeringMetric", notif.TriggeringMetric
                                "MetricValue", sprintf "%.2f" notif.MetricValue
                            ]

                    return!
                        submit
                            {
                                ExplainedArtifactType = ArsIdentifiers.ExternalSemanticObjects.coreException.Id
                                ExplainedArtifactId = notif.EvidenceId
                                Version = max 1 (int envelope.OccurrenceNumber)
                                TemplateVersion = None
                                WhatIfAssumption = None
                                EvidenceRefs = [ evRef ]
                            }
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-009.BN-D-022:{envelope.EventId}: {err}"
                            )
                        )
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.BusinessNotifications.forecastPublished.Id
            ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id
            ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id
            ArsIdentifiers.BusinessNotifications.demandExceptionDetectionEvidence.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-016 Governed Notification Node: Dispatches BN-D-024 strictly after EV-D-024 exists.
let createDemandExplanationNotificationNodeWorkflow
    (deps: DemandExplanationWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ExplanationEventCodec.Decode envelope.DataJson with
            | Ok(DemandExplanationEstablished domainAgg) ->
                let dto = Projection.mapToDto domainAgg

                let notif: DemandExplanationEstablishedNotification =
                    {
                        ExplanationId = dto.ExplanationId
                        ExplainedArtifactType = dto.ExplainedArtifactType
                        ExplainedArtifactId = dto.ExplainedArtifactId
                        Version = dto.Version
                        TemplateVersion = dto.TemplateVersion
                        PlannerSummary = dto.MultiLevelRenderings.PlannerSummary
                        ExplainabilityScore = dto.ExplainabilityScore
                        Timestamp = domainAgg.CreatedAt
                    }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.demandExplanationEstablished.Id
                        ArsIdentifiers.Capabilities.explainDemand.Id
                        ArsIdentifiers.SemanticObjects.demandExplanation.Id
                        dto.ExplanationId
                        notif
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-009.EV-D-024:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.demandExplanationEstablished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
