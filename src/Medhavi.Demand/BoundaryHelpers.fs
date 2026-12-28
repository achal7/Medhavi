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

/// Dispatches a strongly typed Business Notification with an explicit producer OccurrenceNumber.
let dispatchNotificationWithOccurrence
    (dispatch: Envelope -> TaskResult<unit, ApplicationError>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (occurrenceNumber: int64)
    (payload: 'T)
    : TaskResult<unit, ApplicationError> =
    taskResult {
        let! json =
            Medhavi.Foundation.Codec.json.Encode payload
            |> Result.mapError(fun err ->
                ApplicationError.Infrastructure(InfrastructureError.Serialization $"{notificationId}: %A{err}"))
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "D", aggregateType, aggregateId, occurrenceNumber, capabilityId, json)
        return! dispatch env
    }

/// Dispatches a strongly typed Business Notification as a canonical Envelope to the store.
let dispatchNotification
    (dispatch: Envelope -> TaskResult<unit, ApplicationError>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (payload: 'T)
    : TaskResult<unit, ApplicationError> =
    dispatchNotificationWithOccurrence dispatch notificationId capabilityId aggregateType aggregateId 1L payload

let adaptQuery<'Entity, 'DomainId, 'Err>
    (parseId: string -> Result<'DomainId, 'Err>)
    (q: Medhavi.Foundation.Contracts.QueryService<'Entity, 'DomainId>)
    : Medhavi.Contracts.QueryService<'Entity, string> =
    let invalidId rawId err =
        ApplicationError.validation [ ("id", $"Invalid identifier '{rawId}': %A{err}") ] |> mapAppErrorToApiError

    {
        GetAll = q.GetAll
        GetById =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.GetById id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(invalidId rawId err)
        Exists =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.Exists id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(invalidId rawId err)
        Filter = q.Filter
        SubscribeApiEvents = q.SubscribeApiEvents
    }

let disposeAll (cleanups: (unit -> unit) list) : unit =
    for fn in cleanups do
        try
            fn()
        with ex ->
            eprintfn $"[Medhavi.Demand] Dispose callback failed: {ex.Message}"

let orDisposeOnError
    (cleanups: (unit -> unit) list)
    (operation: TaskResult<'T, ApplicationError>)
    : TaskResult<'T, ApplicationError> =
    task {
        try
            match! operation with
            | Ok v -> return Ok v
            | Error err ->
                disposeAll cleanups
                return Error err
        with ex ->
            disposeAll cleanups
            return
                Error(
                    ApplicationError.Infrastructure(
                        InfrastructureError.Database $"Unexpected initialization error: {ex.Message}"
                    )
                )
    }
