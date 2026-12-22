/// CA-D-008 — Detect Demand Exceptions Parent Capability API
module Medhavi.Demand.DetectDemandExceptions.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence

let create (aggregateApi: Capabilities.AggregateApi) : DemandExceptionApi =

    let evaluateException
        (req: EvaluateDemandExceptionReq)
        : Task<Result<DemandExceptionEvidenceDto option, ApiError>> =
        aggregateApi.Evaluate req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { EvaluateException = evaluateException }
