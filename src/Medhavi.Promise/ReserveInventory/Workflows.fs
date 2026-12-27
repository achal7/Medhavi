/// CA-P-003 Reserve Inventory and Capacity Temporarily Workflows.
/// Emits BN-P-008 after EV-P-013 (confirmed) and BN-P-009 after EV-P-015 (expired).
/// Traces to: BW-P-007, BW-P-008, BN-P-008, BN-P-009
module Medhavi.Promise.ReserveInventory.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Promise
open Medhavi.Promise.ReserveInventory.TemporaryReservation.Model

type ReserveInventoryWorkflowDependencies =
    {
        ReservationCodec: Codec<TemporaryReservationDto>
        Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Apis: Capabilities
        DefaultScopeId: string
    }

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

let createReservationWorkflow
    (deps: ReserveInventoryWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let emitAllocationSnapshot
        (token: TemporaryReservationId)
        (occurrence: int64)
        (ts: DateTimeOffset)
        (lines: InventoryAllocationLine list)
        =
        let sourceId = TemporaryReservationId.value token

        let snapshot: InventoryAllocationSnapshot =
            {
                SourceKind = InventoryAllocationSnapshotContract.sourceTemporaryReservation
                SourceId = sourceId
                OccurrenceNumber = occurrence
                EventTimestamp = ts
                Lines = lines
            }

        dispatchNotification
            deps.DispatchEnvelope
            InventoryAllocationSnapshotContract.eventType
            ArsIdentifiers.Capabilities.reserveInventoryAndCapacityTemporarily.Id
            ArsIdentifiers.SemanticObjects.temporaryReservation.Id
            sourceId
            snapshot

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if
                envelope.EventType = ArsIdentifiers.EnterpriseEvents.temporaryHoldCreated.Id
                || envelope.EventType = ArsIdentifiers.EnterpriseEvents.temporaryHoldConfirmed.Id
                || envelope.EventType = ArsIdentifiers.EnterpriseEvents.temporaryHoldReleased.Id
                || envelope.EventType = ArsIdentifiers.EnterpriseEvents.temporaryHoldExpired.Id
            then
                match Medhavi.Foundation.Codec.json<TemporaryReservationEvent>.Decode envelope.DataJson with
                | Ok(TemporaryHoldCreated res) ->
                    let lines =
                        match res.LifecycleState with
                        | Active ->
                            res.InventoryHolds
                            |> List.map(fun h ->
                                {
                                    Item = h.Item
                                    Location = h.Location
                                    Quantity = h.ReservedQuantity
                                })
                        | Confirmed
                        | Released
                        | Expired -> []

                    return!
                        emitAllocationSnapshot
                            res.ReservationToken
                            envelope.OccurrenceNumber
                            envelope.CreatedUtc
                            lines
                | Ok(TemporaryHoldReleased(token, _, _, _)) ->
                    return! emitAllocationSnapshot token envelope.OccurrenceNumber envelope.CreatedUtc []
                | Ok(TemporaryHoldConfirmed(token, confirmTime, _)) ->
                    match! emitAllocationSnapshot token envelope.OccurrenceNumber envelope.CreatedUtc [] with
                    | Error err -> return Error err
                    | Ok() ->
                        let payload =
                            {|
                                ReservationToken = TemporaryReservationId.value token
                                ConfirmedAt = confirmTime
                            |}

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.temporaryReservationConfirmed.Id
                                ArsIdentifiers.Capabilities.reserveInventoryAndCapacityTemporarily.Id
                                ArsIdentifiers.SemanticObjects.temporaryReservation.Id
                                (TemporaryReservationId.value token)
                                payload
                | Ok(TemporaryHoldExpired(token, expirationTime, _)) ->
                    match! emitAllocationSnapshot token envelope.OccurrenceNumber envelope.CreatedUtc [] with
                    | Error err -> return Error err
                    | Ok() ->
                        let payload =
                            {|
                                ReservationToken = TemporaryReservationId.value token
                                ExpiredAt = expirationTime
                            |}

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.temporaryReservationExpired.Id
                                ArsIdentifiers.Capabilities.reserveInventoryAndCapacityTemporarily.Id
                                ArsIdentifiers.SemanticObjects.temporaryReservation.Id
                                (TemporaryReservationId.value token)
                                payload
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(InfrastructureError.Serialization $"Promise.ReserveInventory:{envelope.EventId}: {err}")
                        )
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.EnterpriseEvents.temporaryHoldCreated.Id
            ArsIdentifiers.EnterpriseEvents.temporaryHoldConfirmed.Id
            ArsIdentifiers.EnterpriseEvents.temporaryHoldReleased.Id
            ArsIdentifiers.EnterpriseEvents.temporaryHoldExpired.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
