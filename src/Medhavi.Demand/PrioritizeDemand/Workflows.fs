/// CA-D-006 — Prioritize Demand Workflows
/// Traces to: FS-D-013 (Prioritize Planning Entity Workflow)
module Medhavi.Demand.PrioritizeDemand.Workflows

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
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment.Model

/// Dependencies for FS-D-013 Prioritize Planning Entity workflow & Notification Node
type PlanningPriorityWorkflowDependencies =
    {
        PlanningClassificationCodec: Codec<PlanningClassificationChangedNotification>
        BehaviorClassificationCodec: Codec<DemandBehaviorClassificationChangedNotification>
        PriorityEventCodec: Codec<PlanningPriorityEvent>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        PriorityApi: PrioritizeDemand.Capabilities
    }

/// FS-D-013: Automated Prioritize Planning Entity Workflow
/// Triggered when Planning Classification (BN-D-017) or Demand Behavior Classification (BN-D-019) changes
let createPlanningPriorityWorkflow
    (deps: PlanningPriorityWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let prioritize entityType entityId : TaskResult<unit, ApplicationError> =
        task {
            // Leave optional metrics as None so PlanningPriorityAssignment.Capabilities enriches via DemandPorts
            let req: PrioritizePlanningEntityReq =
                {
                    EntityType = entityType
                    EntityId = entityId
                    RevenueContribution = None
                    StrategicImportance = None
                    RiskExposure = None
                    ContractualObligation = None
                }

            match! deps.PriorityApi.PrioritizeEntity req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = ArsIdentifiers.BusinessNotifications.planningClassificationChanged.Id then
                match deps.PlanningClassificationCodec.Decode envelope.DataJson with
                | Ok notif -> return! prioritize notif.EntityType notif.EntityId
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-006.BN-D-017:{envelope.EventId}: {err}"
                            )
                        )
            elif envelope.EventType = ArsIdentifiers.BusinessNotifications.demandBehaviorClassificationChanged.Id then
                match deps.BehaviorClassificationCodec.Decode envelope.DataJson with
                | Ok notif -> return! prioritize "Item" (ItemId.value notif.Item)
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-006.BN-D-019:{envelope.EventId}: {err}"
                            )
                        )
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.BusinessNotifications.planningClassificationChanged.Id
            ArsIdentifiers.BusinessNotifications.demandBehaviorClassificationChanged.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-013 Governed Notification Node: Dispatches BN-D-020 strictly after EV-D-020 exists.
let createPlanningPriorityNotificationNodeWorkflow
    (deps: PlanningPriorityWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let dispatchFromAssignment
        (occurrenceNumber: int64)
        (assignment: PlanningPriorityAssignment)
        (evt: PriorityChangeEvent)
        : TaskResult<unit, ApplicationError> =
        let dto = Projection.mapToDto assignment

        let notif: PlanningPriorityChangedNotification =
            {
                AssignmentId = dto.AssignmentId
                EntityType = dto.EntityType
                EntityId = dto.EntityId
                PreviousPriority = evt.FromPriority |> Option.map(fun p -> p.AsString)
                NewPriority = dto.CurrentPriority
                PriorityScore = dto.PriorityScore
                Rationale = dto.DecisionRationale
                BusinessValidity = dto.BusinessValidity
                Timestamp = assignment.LastUpdated
            }

        dispatchNotificationWithOccurrence
            deps.DispatchEnvelope
            ArsIdentifiers.BusinessNotifications.planningPriorityChanged.Id
            ArsIdentifiers.Capabilities.prioritizeDemand.Id
            ArsIdentifiers.SemanticObjects.planningPriorityAssignment.Id
            dto.AssignmentId
            occurrenceNumber
            notif

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.PriorityEventCodec.Decode envelope.DataJson with
            | Ok(PlanningPriorityAssigned(ass, _, evt))
            | Ok(PlanningPriorityOverridden(ass, _, evt)) ->
                return! dispatchFromAssignment envelope.OccurrenceNumber ass evt
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-006.EV-D-020:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.planningPriorityChanged.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
