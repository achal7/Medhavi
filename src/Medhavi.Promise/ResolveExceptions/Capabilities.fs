namespace Medhavi.Promise.ResolveExceptions

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Promise
open Medhavi.Promise.AclHelpers

/// CA-P-009 Resolve Exceptions — Parent Capabilities
type Capabilities =
    { Exception: PromiseExceptionApi }

module Capabilities =
    let create
        (exceptionAggApi: PromiseExceptionAssessment.Capabilities)
        : Capabilities =

        let raise (req: RaisePromiseExceptionReq) : Task<Result<PromiseExceptionAssessmentDto, ApiError>> =
            exceptionAggApi.RaiseException req
            |> TaskResult.map PromiseExceptionAssessment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let resolve (req: ResolvePromiseExceptionReq) : Task<Result<PromiseExceptionAssessmentDto, ApiError>> =
            exceptionAggApi.ResolveException req
            |> TaskResult.map PromiseExceptionAssessment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let exceptionApi: PromiseExceptionApi =
            { RaiseException = raise
              ResolveException = resolve }

        { Exception = exceptionApi }

