module Medhavi.Demand.BoundaryHelpers

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts

let mapAppErrorToApiError (appError: ApplicationError) : ApiError =
    let code, msg, details = ApplicationError.toBoundaryError appError
    ApiError.create code msg details

/// Dispatches a strongly typed Business Notification as a canonical Envelope to the store
let dispatchNotification
    (dispatch: Envelope -> Task<unit>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (payload: 'T)
    : TaskResult<unit, ApiError> =
    taskResult {
        let! json =
            Medhavi.Foundation.Codec.json.Encode payload
            |> Result.mapError(fun err ->
                ApiError.infrastructureError $"Notification encoding failed: %A{err}")
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "D", aggregateType, aggregateId, 1L, capabilityId, json)

        do!
            dispatch env
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun ex ->
                ApiError.infrastructureError $"Notification dispatch failed: %A{ex}")
    }
