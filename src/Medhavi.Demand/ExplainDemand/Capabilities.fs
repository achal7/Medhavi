/// CA-D-009 — Explain Demand Parent Capability API
module Medhavi.Demand.ExplainDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ExplainDemand.DemandExplanation

let create (aggregateApi: Capabilities.AggregateApi) : DemandExplanationApi =

    let establishExplanation (req: EstablishDemandExplanationReq) : Task<Result<DemandExplanationDto, ApiError>> =
        aggregateApi.Establish req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { EstablishExplanation = establishExplanation }
