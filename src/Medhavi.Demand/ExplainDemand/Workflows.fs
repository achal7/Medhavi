/// CA-D-009 — Explain Demand Workflows
/// Traces to: FS-D-016 (Establish Demand Explanation Workflow)
module Medhavi.Demand.ExplainDemand.Workflows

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
open Medhavi.Demand.ExplainDemand.DemandExplanation.Model
open Medhavi.Demand.ExplainDemand.DemandExplanation.Projections

/// Dependencies for FS-D-016 Establish Demand Explanation workflow & Notification Node
type DemandExplanationWorkflowDependencies =
    { ForecastPublishedCodec: Codec<ForecastPublishedNotification>
      QualityAlertCodec: Codec<ForecastQualityAlertNotification>
      CriticalBehaviorCodec: Codec<CriticalDemandBehaviorNotification>
      ExceptionDetectionCodec: Codec<DemandExceptionDetectionEvidenceNotification>
      ExplanationEventCodec: Codec<DemandExplanationEvent>
      Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      ExplanationApi: DemandExplanationApi }

/// FS-D-016: Automated Establish Demand Explanation Workflow
/// Triggered by governed forecast publications (BN-D-011), quality alerts (BN-D-021),
/// critical demand behavior (BN-D-016), or demand exception detections (BN-D-022).
let createDemandExplanationWorkflow
    (deps: DemandExplanationWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let submit req =
            task {
                match! deps.ExplanationApi.EstablishExplanation req with
                | Ok _ -> ()
                | Error err -> eprintfn $"[CA-D-009 FS-D-016] EstablishExplanation failed for '{req.ExplainedArtifactId}': {err.Message}"
            }

        let buildEnvelopeRef artifactType artifactId version (props: (string * string) list) : PreservedEvidenceRefDto =
            { ArtifactType = artifactType
              ArtifactId = artifactId
              Version = version
              Properties = Map.ofList props }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                if envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                    match deps.ForecastPublishedCodec.Decode envelope.DataJson with
                    | Ok notif ->
                        let evRef =
                            buildEnvelopeRef
                                ArsIdentifiers.SemanticObjects.forecastPublication.Id
                                notif.PublicationId
                                notif.VersionNumber
                                [ "PlanningScopeId", PlanningScopeId.value notif.PlanningScopeId
                                  "ChampionModelId", notif.ChampionModelId
                                  "LineCount", string notif.LineCount ]

                        do!
                            submit
                                { ExplainedArtifactType = ArsIdentifiers.SemanticObjects.forecastPublication.Id
                                  ExplainedArtifactId = notif.PublicationId
                                  Version = max 1 notif.VersionNumber
                                  TemplateVersion = None
                                  WhatIfAssumption = None
                                  EvidenceRefs = [ evRef ] }
                    | Error err -> eprintfn $"[CA-D-009 FS-D-016] BN-D-011 decode failed: {err}"

                elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id then
                    match deps.QualityAlertCodec.Decode envelope.DataJson with
                    | Ok notif ->
                        let evRef =
                            buildEnvelopeRef
                                ArsIdentifiers.SemanticObjects.forecastQualityAssessment.Id
                                notif.AssessmentId
                                notif.VersionNumber
                                [ "Scope", PlanningScopeId.value notif.Scope
                                  "QualityState", notif.QualityState
                                  "Wape", sprintf "%.2f" notif.Wape
                                  "ForecastBias", sprintf "%.2f" notif.ForecastBias ]

                        do!
                            submit
                                { ExplainedArtifactType = ArsIdentifiers.SemanticObjects.forecastQualityAssessment.Id
                                  ExplainedArtifactId = notif.AssessmentId
                                  Version = max 1 notif.VersionNumber
                                  TemplateVersion = None
                                  WhatIfAssumption = None
                                  EvidenceRefs = [ evRef ] }
                    | Error err -> eprintfn $"[CA-D-009 FS-D-016] BN-D-021 decode failed: {err}"

                elif envelope.EventType = ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id then
                    match deps.CriticalBehaviorCodec.Decode envelope.DataJson with
                    | Ok notif ->
                        let targetId = $"{ItemId.value notif.Item}-{LocationId.value notif.Location}"

                        let evRef =
                            buildEnvelopeRef
                                ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                                targetId
                                (max 1 (int envelope.OccurrenceNumber))
                                [ "Item", ItemId.value notif.Item
                                  "Location", LocationId.value notif.Location
                                  "Direction", notif.Direction
                                  "DeviationMagnitude", sprintf "%.2f" notif.DeviationMagnitude
                                  "ActionRequired", notif.ActionRequired ]

                        do!
                            submit
                                { ExplainedArtifactType = ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                                  ExplainedArtifactId = targetId
                                  Version = max 1 (int envelope.OccurrenceNumber)
                                  TemplateVersion = None
                                  WhatIfAssumption = None
                                  EvidenceRefs = [ evRef ] }
                    | Error err -> eprintfn $"[CA-D-009 FS-D-016] BN-D-016 decode failed: {err}"

                elif envelope.EventType = ArsIdentifiers.BusinessNotifications.demandExceptionDetectionEvidence.Id then
                    match deps.ExceptionDetectionCodec.Decode envelope.DataJson with
                    | Ok notif ->
                        let evRef =
                            buildEnvelopeRef
                                ArsIdentifiers.ExternalSemanticObjects.coreException.Id
                                notif.EvidenceId
                                (max 1 (int envelope.OccurrenceNumber))
                                [ "ExceptionType", notif.ExceptionType
                                  "Severity", notif.Severity
                                  "TriggeringMetric", notif.TriggeringMetric
                                  "MetricValue", sprintf "%.2f" notif.MetricValue ]

                        do!
                            submit
                                { ExplainedArtifactType = ArsIdentifiers.ExternalSemanticObjects.coreException.Id
                                  ExplainedArtifactId = notif.EvidenceId
                                  Version = max 1 (int envelope.OccurrenceNumber)
                                  TemplateVersion = None
                                  WhatIfAssumption = None
                                  EvidenceRefs = [ evRef ] }
                    | Error err -> eprintfn $"[CA-D-009 FS-D-016] BN-D-022 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.forecastPublished.Id
              ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id
              ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id
              ArsIdentifiers.BusinessNotifications.demandExceptionDetectionEvidence.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-016 Governed Notification Node: Dispatches BN-D-024 strictly after EV-D-024 exists.
let createDemandExplanationNotificationNodeWorkflow
    (deps: DemandExplanationWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.ExplanationEventCodec.Decode envelope.DataJson with
                | Ok(DemandExplanationEstablished domainAgg) ->
                    let dto = mapToDto domainAgg

                    let notif: DemandExplanationEstablishedNotification =
                        { ExplanationId = dto.ExplanationId
                          ExplainedArtifactType = dto.ExplainedArtifactType
                          ExplainedArtifactId = dto.ExplainedArtifactId
                          Version = dto.Version
                          TemplateVersion = dto.TemplateVersion
                          PlannerSummary = dto.MultiLevelRenderings.PlannerSummary
                          ExplainabilityScore = dto.ExplainabilityScore
                          Timestamp = domainAgg.CreatedAt }

                    match!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.demandExplanationEstablished.Id
                            ArsIdentifiers.Capabilities.explainDemand.Id
                            ArsIdentifiers.SemanticObjects.demandExplanation.Id
                            dto.ExplanationId
                            notif
                    with
                    | Ok() -> ()
                    | Error err -> eprintfn $"[CA-D-009 NotificationNode] BN-D-024 dispatch error: {err.Message}"
                | Error err -> eprintfn $"[CA-D-009 NotificationNode] EV-D-024 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandExplanationEstablished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
