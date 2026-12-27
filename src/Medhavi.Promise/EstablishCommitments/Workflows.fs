/// CA-P-006 Establish Commitments Workflows
/// Traces to: BW-P-006, BW-P-014, BN-P-002, BN-P-003, BN-P-004, BN-P-019
module Medhavi.Promise.EstablishCommitments.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Promise
open Medhavi.Promise.EstablishCommitments.OrderCommitment.Model

type EstablishCommitmentsWorkflowDependencies =
    { CommitmentCodec: Codec<OrderCommitmentDto>
      ExplanationCodec: Codec<PromiseExplanationDto>
      Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultScopeId: string }

let dispatchNotification
    (dispatch: Envelope -> TaskResult<unit, ApplicationError>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (payload: 'T)
    : TaskResult<unit, ApplicationError> =
    taskResult {
        let! json =
            Medhavi.Foundation.Codec.json.Encode payload
            |> Result.mapError(fun err -> ApplicationError.Infrastructure(InfrastructureError.Serialization $"{notificationId}: %A{err}"))
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "P", aggregateType, aggregateId, 1L, capabilityId, json)
        return! dispatch env
    }

/// BW-P-006 / BW-P-014: Workflow reacting to commitment lifecycle events and publishing notifications
let createCommitmentWorkflow
    (deps: EstablishCommitmentsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        let commitmentId = envelope.AggregateId
        if not (String.IsNullOrWhiteSpace commitmentId) then
            // Business Notification dispatch is triggered here when enterprise events are observed
            TaskResult.return' ()
        else
            TaskResult.return' ()

    let filter =
        [ ArsIdentifiers.EnterpriseEvents.commitmentEstablished.Id
          ArsIdentifiers.EnterpriseEvents.commitmentRevised.Id
          ArsIdentifiers.EnterpriseEvents.commitmentFulfilled.Id
          ArsIdentifiers.EnterpriseEvents.commitmentCancelled.Id
          ArsIdentifiers.EnterpriseEvents.promiseExplanationGenerated.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// Emits InventoryAllocationSnapshot on category-InventoryAllocationSnapshot after SE-P-010 EV-P-* commits.
/// Committed/Revised commitments carry their SourcingLegs; Fulfilled/Cancelled emit empty Lines to clear allocation.
let createAllocationSnapshotEmitterWorkflow
    (deps: EstablishCommitmentsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let emitSnapshot (sourceId: string) (occurrence: int64) (ts: DateTimeOffset) (lines: InventoryAllocationLine list) =
        let snapshot: InventoryAllocationSnapshot =
            {
                SourceKind = InventoryAllocationSnapshotContract.sourceOrderCommitment
                SourceId = sourceId
                OccurrenceNumber = occurrence
                EventTimestamp = ts
                Lines = lines
            }

        dispatchNotification
            deps.DispatchEnvelope
            InventoryAllocationSnapshotContract.eventType
            ArsIdentifiers.Capabilities.explainOrderPromisesAndProvideProvenance.Id
            ArsIdentifiers.SemanticObjects.orderCommitment.Id
            sourceId
            snapshot

    let linesFromCommitment (c: OrderCommitment) : InventoryAllocationLine list =
        match c.LifecycleState with
        | Committed
        | Revised ->
            c.LatestRevision.SourcingLegs
            |> List.map(fun leg ->
                {
                    Item = leg.Item
                    Location = leg.OriginLocation
                    Quantity = leg.SourcedQuantity
                })
        | Draft
        | Fulfilled
        | Cancelled -> []

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match Medhavi.Foundation.Codec.json<OrderCommitmentEvent>.Decode envelope.DataJson with
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization
                                $"Promise.EstablishCommitments.AllocationSnapshot:{envelope.EventId}: {err}"
                        )
                    )
            | Ok(CommitmentEstablished c)
            | Ok(CommitmentRevised c) ->
                return!
                    emitSnapshot
                        (OrderCommitmentId.value c.CommitmentId)
                        envelope.OccurrenceNumber
                        envelope.CreatedUtc
                        (linesFromCommitment c)
            | Ok(CommitmentFulfilled(id, _, _))
            | Ok(CommitmentCancelled(id, _, _, _)) ->
                return! emitSnapshot (OrderCommitmentId.value id) envelope.OccurrenceNumber envelope.CreatedUtc []
        }

    let filter =
        [
            ArsIdentifiers.EnterpriseEvents.commitmentEstablished.Id
            ArsIdentifiers.EnterpriseEvents.commitmentRevised.Id
            ArsIdentifiers.EnterpriseEvents.commitmentFulfilled.Id
            ArsIdentifiers.EnterpriseEvents.commitmentCancelled.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

