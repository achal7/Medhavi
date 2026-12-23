namespace Medhavi.Demand.DetectDemandExceptions

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence

/// CA-D-008 — Detect Demand Exceptions Parent Capability API
type Capabilities =
    {
        EvaluateException:
            EvaluateDemandExceptionReq -> Task<Result<DemandExceptionEvidenceDto option, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: DemandExceptionEvidence.Capabilities) : Capabilities =
        {
            EvaluateException = fun req -> aggregateApi.Evaluate req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : DemandExceptionApi =
        {
            EvaluateException = internalApi.EvaluateException >> TaskResult.mapError mapAppErrorToApiError
        }
