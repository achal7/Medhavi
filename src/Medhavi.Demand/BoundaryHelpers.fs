module Medhavi.Demand.BoundaryHelpers

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts

let mapAppErrorToApiError (appError: ApplicationError) : ApiError =
    let code, msg, details = ApplicationError.toBoundaryError appError
    ApiError.create code msg details

let rec iterTaskResult (f: 'T -> TaskResult<unit, 'E>) (items: 'T list) : TaskResult<unit, 'E> =
    task {
        match items with
        | [] -> return Ok()
        | item :: rest ->
            match! f item with
            | Ok() -> return! iterTaskResult f rest
            | Error err -> return Error err
    }

/// Dispatches a strongly typed Business Notification as a canonical Envelope to the store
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
            |> Result.mapError(fun err ->
                ApplicationError.Infrastructure(InfrastructureError.Serialization $"{notificationId}: %A{err}"))
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "D", aggregateType, aggregateId, 1L, capabilityId, json)
        return! dispatch env
    }
