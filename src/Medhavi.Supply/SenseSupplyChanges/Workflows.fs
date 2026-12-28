/// BW-S-085 / FS-S-085 — Sense Supply Changes Business Workflow
/// Traces to: CR-S-021, BW-S-085, FS-S-085
module Medhavi.Supply.SenseSupplyChanges.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Supply
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply
open Medhavi.Supply.ArsIdentifiers
open Medhavi.Supply.SenseSupplyChanges.SupplyChangeAssessment.Model

type SenseSupplyChangesWorkflowDependencies =
    { Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultScopeId: string }

/// FS-S-085 / BW-S-085: Senses incoming supply change events & telemetry pings
let createSupplyChangeSensingWorkflow
    (deps: SenseSupplyChangesWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let entityId = envelope.AggregateId
            if not (String.IsNullOrWhiteSpace entityId) then
                let entityType, changeType =
                    if envelope.EventType = BusinessNotifications.supplierCommitmentChanged.Id
                       || envelope.EventType = EnterpriseEvents.supplierCommitmentChanged.Id then
                        "Supplier", "DeliveryDelay"
                    elif envelope.EventType = BusinessNotifications.capacityPositionAssessmentChanged.Id
                         || envelope.EventType = EnterpriseEvents.capacityPositionAssessmentChanged.Id then
                        "PhysicalResource", "CapacityReduction"
                    elif envelope.EventType = BusinessNotifications.supplyUnderstandingPublished.Id
                         || envelope.EventType = EnterpriseEvents.supplyUnderstandingPublished.Id then
                        "Item", "QuantityReduction"
                    else
                        "Supplier", "QuantityReduction"

                let assessmentId = sprintf "SCA-%s-%d" entityId envelope.OccurrenceNumber

                let req: AssessSupplyChangeReq =
                    { AssessmentId = assessmentId
                      PlanningScopeId = deps.DefaultScopeId
                      MonitoredEntityType = entityType
                      MonitoredEntityId = entityId
                      ChangeType = changeType
                      SignalId = sprintf "SIG-%s" (envelope.EventId.ToString())
                      SourceId = envelope.CapabilityId
                      SourceType = "EnterpriseTelemetry"
                      SourceReliabilityPrior = 0.95m
                      ObservedQuantity = 0.0m
                      ObservedDate = DateTimeOffset.UtcNow
                      SignalGenerationTime = DateTimeOffset.UtcNow
                      Classification = "Planned"
                      ExpectedDuration = None
                      CorrelatedChangeIds = []
                      StoppageConfirmed = false
                      Timestamp = DateTimeOffset.UtcNow }

                match! deps.Apis.Assess req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            else
                return Ok()
        }

    let filter =
        [ BusinessNotifications.supplyUnderstandingPublished.Id
          BusinessNotifications.supplierCommitmentChanged.Id
          BusinessNotifications.capacityPositionAssessmentChanged.Id
          EnterpriseEvents.supplyUnderstandingPublished.Id
          EnterpriseEvents.supplierCommitmentChanged.Id
          EnterpriseEvents.capacityPositionAssessmentChanged.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-085 Notification Node: Dispatches BN-S-080 strictly after EV-S-080 exists
let createNotificationNodeWorkflow
    (deps: SenseSupplyChangesWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = EnterpriseEvents.supplyChangeAssessmentUpdated.Id then
                match Medhavi.Foundation.Codec.json<SupplyChangeEvent>.Decode envelope.DataJson with
                | Ok(SupplyChangeAssessmentCreated agg)
                | Ok(SupplyChangeAssessmentUpdated(agg, _))
                | Ok(SupplyChangeAssessmentArchived(agg, _)) ->
                    let notif: SupplyChangeAssessmentUpdatedNotification =
                        { NotificationId = Guid.NewGuid().ToString()
                          ReferencedEventId = string envelope.EventId
                          PlanningScopeId = agg.PlanningScopeId
                          SupplyEntityType = string agg.MonitoredEntityType
                          SupplyEntityIdentifier = agg.MonitoredEntityId
                          ChangeType = string agg.ChangeType
                          ChangeState = string agg.CurrentEpistemicState
                          Materiality = string agg.Materiality
                          Confidence = string agg.AssessmentConfidence
                          ChangeDescription = agg.ChangeDescription
                          ChangeClassification = string agg.ChangeClassification
                          DaysVariance = agg.DaysVariance
                          DetectionTime = Timestamp.value agg.DetectionTime
                          IsActive = (agg.LifecycleState = SupplyChangeLifecycleState.Active)
                          CorrelatedChangeIds = agg.CorrelatedChangeIds |> List.map SupplyChangeAssessmentId.value
                          Timestamp = Timestamp.value agg.UpdatedTimestamp }

                    return!
                        dispatchNotificationWithOccurrence
                            deps.DispatchEnvelope
                            BusinessNotifications.supplyChangeAssessmentUpdatedNotification.Id
                            Capabilities.senseSupplyChanges.Id
                            "SupplyChangeAssessment"
                            envelope.AggregateId
                            envelope.OccurrenceNumber
                            notif
                | Error decodeErr ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-S-009.SupplyChangeEvent:{envelope.EventId}: {decodeErr}"
                            )
                        )
            else
                return Ok()
        }

    let filter =
        [ EnterpriseEvents.supplyChangeAssessmentUpdated.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
