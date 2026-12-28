module Medhavi.Core.BoundaryHelpers

open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Foundation.Failure

let mapAppErrorToApiError (appError: ApplicationError) : ApiError =
    let code, msg, details = ApplicationError.toBoundaryError appError
    ApiError.create code msg details

let adaptQuery<'Entity, 'DomainId, 'Err>
    (parseId: string -> Result<'DomainId, 'Err>)
    (q: Medhavi.Foundation.Contracts.QueryService<'Entity, 'DomainId>)
    : Medhavi.Contracts.QueryService<'Entity, string> =
    let invalidId rawId err =
        ApplicationError.validation [ "id", $"Invalid identifier '{rawId}': %A{err}" ]
        |> mapAppErrorToApiError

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
