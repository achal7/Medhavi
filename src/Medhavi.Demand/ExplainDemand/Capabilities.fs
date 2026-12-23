namespace Medhavi.Demand.ExplainDemand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ExplainDemand.DemandExplanation

/// CA-D-009 — Explain Demand Parent Capability API
type Capabilities =
    {
        EstablishExplanation: EstablishDemandExplanationReq -> Task<Result<DemandExplanationDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: DemandExplanation.Capabilities) : Capabilities =
        {
            EstablishExplanation = fun req -> aggregateApi.Establish req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : DemandExplanationApi =
        {
            EstablishExplanation = internalApi.EstablishExplanation >> TaskResult.mapError mapAppErrorToApiError
        }
