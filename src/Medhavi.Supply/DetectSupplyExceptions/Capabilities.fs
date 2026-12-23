namespace Medhavi.Supply.DetectSupplyExceptions

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers
open Medhavi.Supply.DetectSupplyExceptions.SupplyExceptionAssessment

type DetectSupplyExceptionsApis = { Exceptions: SupplyExceptionApi }

type InternalExceptionsApi =
    { EvaluateException: EvaluateSupplyExceptionReq -> Task<Result<SupplyExceptionAssessmentDto, ApplicationError>> }

/// CA-S-011 Detect Supply Exceptions — Capability Parent API
/// Traces to: CR-S-023, FS-S-100, BW-S-100, BN-S-100, BN-S-101, BN-S-102
type Capabilities = { Exceptions: InternalExceptionsApi }

module Capabilities =
    let create (aggApi: SupplyExceptionAssessment.Capabilities) : Capabilities =
        { Exceptions = { EvaluateException = fun req -> aggApi.Evaluate req |> TaskResult.map Projection.mapToDto } }

    let toPublicApi (internalApis: Capabilities) : DetectSupplyExceptionsApis =
        { Exceptions = { EvaluateException = internalApis.Exceptions.EvaluateException >> TaskResult.mapError mapAppErrorToApiError } }

