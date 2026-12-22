/// CA-D-006 — Prioritize Demand Workflows
/// Traces to: FS-D-013 (Prioritize Planning Entity Workflow)
module Medhavi.Demand.PrioritizeDemand.Workflows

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
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment.Model
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment.Projections

/// Dependencies for FS-D-013 Prioritize Planning Entity workflow & Notification Node
type PlanningPriorityWorkflowDependencies =
    { PlanningClassificationCodec: Codec<PlanningClassificationChangedNotification>
      BehaviorClassificationCodec: Codec<DemandBehaviorClassificationChangedNotification>
      PriorityEventCodec: Codec<PlanningPriorityEvent>
      Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      PriorityApi: PlanningPriorityApi }

/// FS-D-013: Automated Prioritize Planning Entity Workflow
/// Triggered when Planning Classification (BN-D-017) or Demand Behavior Classification (BN-D-019) changes
let createPlanningPriorityWorkflow
    (deps: PlanningPriorityWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let prioritize entityType entityId =
            task {
                // Leave optional metrics as None so PlanningPriorityAssignment.Capabilities enriches via DemandPorts
                let req: PrioritizePlanningEntityReq =
                    { EntityType = entityType
                      EntityId = entityId
                      RevenueContribution = None
                      StrategicImportance = None
                      RiskExposure = None
                      ContractualObligation = None }

                match! deps.PriorityApi.PrioritizeEntity req with
                | Ok _ -> ()
                | Error err -> eprintfn $"[CA-D-006 FS-D-013] PrioritizeEntity failed for '{entityType}:{entityId}': {err.Message}"
            }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                if envelope.EventType = ArsIdentifiers.BusinessNotifications.planningClassificationChanged.Id then
                    match deps.PlanningClassificationCodec.Decode envelope.DataJson with
                    | Ok notif -> do! prioritize notif.EntityType notif.EntityId
                    | Error err -> eprintfn $"[CA-D-006 FS-D-013] BN-D-017 decode failed: {err}"
                elif envelope.EventType = ArsIdentifiers.BusinessNotifications.demandBehaviorClassificationChanged.Id then
                    match deps.BehaviorClassificationCodec.Decode envelope.DataJson with
                    | Ok notif -> do! prioritize "Item" (ItemId.value notif.Item)
                    | Error err -> eprintfn $"[CA-D-006 FS-D-013] BN-D-019 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.planningClassificationChanged.Id
              ArsIdentifiers.BusinessNotifications.demandBehaviorClassificationChanged.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-013 Governed Notification Node: Dispatches BN-D-020 strictly after EV-D-020 exists.
let createPlanningPriorityNotificationNodeWorkflow
    (deps: PlanningPriorityWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let dispatchFromAssignment (assignment: PlanningPriorityAssignment) (evt: PriorityChangeEvent) =
            task {
                let dto = mapToDto assignment

                let notif: PlanningPriorityChangedNotification =
                    { AssignmentId = dto.AssignmentId
                      EntityType = dto.EntityType
                      EntityId = dto.EntityId
                      PreviousPriority = evt.FromPriority |> Option.map(fun p -> p.AsString)
                      NewPriority = dto.CurrentPriority
                      PriorityScore = dto.PriorityScore
                      Rationale = dto.DecisionRationale
                      BusinessValidity = dto.BusinessValidity
                      Timestamp = assignment.LastUpdated }

                match!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.planningPriorityChanged.Id
                        ArsIdentifiers.Capabilities.prioritizeDemand.Id
                        ArsIdentifiers.SemanticObjects.planningPriorityAssignment.Id
                        dto.AssignmentId
                        notif
                with
                | Ok() -> ()
                | Error err -> eprintfn $"[CA-D-006 NotificationNode] BN-D-020 dispatch error: {err.Message}"
            }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.PriorityEventCodec.Decode envelope.DataJson with
                | Ok(PlanningPriorityAssigned(ass, _, evt))
                | Ok(PlanningPriorityOverridden(ass, _, evt)) ->
                    do! dispatchFromAssignment ass evt
                | Error err -> eprintfn $"[CA-D-006 NotificationNode] EV-D-020 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.planningPriorityChanged.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
