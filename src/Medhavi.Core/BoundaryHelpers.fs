module Medhavi.Core.BoundaryHelpers

open Medhavi.Contracts
open Medhavi.Foundation.Failure

let mapAppErrorToApiError (appError: ApplicationError) : ApiError =
    let code, msg, details = ApplicationError.toBoundaryError appError
    ApiError.create code msg details
