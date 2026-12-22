/// CA-P-003 Reserve Inventory and Capacity Temporarily Workflows.
/// Emits BN-P-008 after EV-P-013 (confirmed) and BN-P-009 after EV-P-015 (expired).
/// Traces to: BW-P-007, BW-P-008, BN-P-008, BN-P-009
module Medhavi.Promise.ReserveInventory.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Medhavi.Promise.ArsIdentifiers
open Medhavi.Promise.ReserveInventory.TemporaryReservation.Model
open Capabilities

type ReserveInventoryWorkflowDependencies =
    {
        ReservationCodec: Codec<TemporaryReservationDto>
        Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
        DispatchEnvelope: Envelope -> Task<unit>
        Apis: ReserveInventoryApis
        DefaultScopeId: string
    }

let dispatchNotification
    (dispatch: Envelope -> Task<unit>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (payload: 'T)
    : TaskResult<unit, ApplicationError> =
    taskResult {
        let! json =
            Medhavi.Foundation.Codec.json.Encode payload
            |> Result.mapError(fun err -> Infrastructure(Serialization(sprintf "Notification encoding failed: %A" err)))
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "P", aggregateType, aggregateId, 1L, capabilityId, json)

        do!
            dispatch env
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun ex -> Infrastructure(EventStore(sprintf "Notification dispatch failed: %A" ex)))
    }

let private requireDispatch (label: string) (res: TaskResult<unit, ApplicationError>) : Task<unit> =
    task {
        match! res with
        | Ok() -> return ()
        | Error err ->
            return raise(InvalidOperationException($"[Promise.ReserveInventory] {label} failed: {err.Message}"))
    }

let createReservationWorkflow
    (deps: ReserveInventoryWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                if
                    envelope.EventType = ArsIdentifiers.EnterpriseEvents.temporaryHoldConfirmed.Id
                    || envelope.EventType = ArsIdentifiers.EnterpriseEvents.temporaryHoldExpired.Id
                then
                    match Medhavi.Foundation.Codec.json<TemporaryReservationEvent>.Decode envelope.DataJson with
                    | Ok(TemporaryHoldConfirmed(token, confirmTime, _)) ->
                        let payload =
                            {|
                                ReservationToken = TemporaryReservationId.value token
                                ConfirmedAt = confirmTime
                            |}

                        do!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.temporaryReservationConfirmed.Id
                                ArsIdentifiers.Capabilities.reserveInventoryAndCapacityTemporarily.Id
                                ArsIdentifiers.SemanticObjects.temporaryReservation.Id
                                (TemporaryReservationId.value token)
                                payload
                            |> requireDispatch "BN-P-008 dispatch"
                    | Ok(TemporaryHoldExpired(token, expirationTime, _)) ->
                        let payload =
                            {|
                                ReservationToken = TemporaryReservationId.value token
                                ExpiredAt = expirationTime
                            |}

                        do!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.temporaryReservationExpired.Id
                                ArsIdentifiers.Capabilities.reserveInventoryAndCapacityTemporarily.Id
                                ArsIdentifiers.SemanticObjects.temporaryReservation.Id
                                (TemporaryReservationId.value token)
                                payload
                            |> requireDispatch "BN-P-009 dispatch"
                    | Ok _ -> ()
                    | Error err ->
                        return
                            raise(
                                InvalidOperationException(
                                    $"[Promise.ReserveInventory] Event decode failed for '{envelope.EventId}': {err}"
                                )
                            )
            }

        let filter =
            [
                ArsIdentifiers.EnterpriseEvents.temporaryHoldCreated.Id
                ArsIdentifiers.EnterpriseEvents.temporaryHoldConfirmed.Id
                ArsIdentifiers.EnterpriseEvents.temporaryHoldReleased.Id
                ArsIdentifiers.EnterpriseEvents.temporaryHoldExpired.Id
            ]
            |> EnvelopeFilter.EventTypes

        try
            let! sub = deps.Subscribe filter processEnvelope ct
            return Ok sub
        with ex ->
            return Error(Infrastructure(EventStore($"Failed to subscribe reservation workflow: {ex.Message}")))
    }
