namespace Medhavi.Promise

open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts

module AclHelpers =
    let mapAppErrorToApiError (appError: ApplicationError) : ApiError =
        let code, msg, details = ApplicationError.toBoundaryError appError
        ApiError.create code msg details

