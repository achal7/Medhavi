/// CA-S-012 Explain Supply Decisions Workflows (BW-S-110, FS-S-110)
module Medhavi.Supply.ExplainSupplyDecisions.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.Supply
open Medhavi.Supply
open Medhavi.Supply.ExplainSupplyDecisions.SupplyExplanation.Model

type SupplyExplanationWorkflowDependencies =
    {
        Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
        DispatchNotification: SupplyExplanationNotification -> TaskResult<unit, ApplicationError>
        Apis: Capabilities
    }

/// BW-S-110: Automated Supply Explanation Workflow
/// Triggered per PO-S-130 when Supply Plan, Quality Assessment, Exception, or Procurement Recommendation is published
let createSupplyExplanationWorkflow
    (deps: SupplyExplanationWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let artifactId = envelope.AggregateId

            if not(String.IsNullOrWhiteSpace artifactId) then
                let req: RecordSupplyExplanationReq =
                    {
                        ExplainedArtifactType = envelope.AggregateType
                        ExplainedArtifactId = artifactId
                        ExplainedArtifactVersion = envelope.OccurrenceNumber
                        TemplateVersion = Some "v1.0"
                        IsNegativeExplanation = false
                        NegativeAlternativeId = None
                        NegativeAlternativeType = None
                        NegativeReasonCategory = None
                        WhatIfAssumption = None
                        EvidenceRefs = []
                    }

                match! deps.Apis.Explanation.RecordExplanation req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.EnterpriseEvents.supplyPlanPublished.Id
            ArsIdentifiers.EnterpriseEvents.procurementRecommendationCreated.Id
            ArsIdentifiers.EnterpriseEvents.supplyQualityAssessmentPublished.Id
            ArsIdentifiers.EnterpriseEvents.supplyExceptionAssessmentUpdated.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-110 Notification Node: Dispatches BN-S-110 after EV-S-110 Supply Explanation Recorded exists
let createNotificationNodeWorkflow
    (deps: SupplyExplanationWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match Medhavi.Foundation.Codec.json<SupplyExplanationEvent>.Decode envelope.DataJson with
            | Ok (SupplyExplanationRecorded exp) ->
                let notification: SupplyExplanationNotification =
                    {
                        ExplanationId = SupplyExplanationId.value exp.Id
                        ExplainedArtifactType = exp.ExplainedArtifactType
                        ExplainedArtifactId = exp.ExplainedArtifactId
                        ExplainedArtifactVersion = exp.ExplainedArtifactVersion
                        IsNegativeExplanation = exp.IsNegativeExplanation
                        ExplanationConfidence = exp.Confidence.ConfidenceLevel.AsString
                        PublishedAt = Timestamp.value exp.CompositionTimestamp
                    }

                return! deps.DispatchNotification notification
            | Error decodeErr ->
                return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BW-S-110.SupplyExplanationEvent:{envelope.EventId}: {decodeErr}"))
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.supplyExplanationRecorded.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
