namespace Medhavi.Demand.PrioritizeDemand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment

/// CA-D-006 — Prioritize Demand Parent Capability API
type Capabilities =
    {
        PrioritizeEntity: PrioritizePlanningEntityReq -> Task<Result<PlanningPriorityDto, ApplicationError>>
        OverridePriority: OverridePlanningPriorityReq -> Task<Result<PlanningPriorityDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: PlanningPriorityAssignment.Capabilities) : Capabilities =
        {
            PrioritizeEntity = fun req -> aggregateApi.Prioritize req |> TaskResult.map Projection.mapToDto
            OverridePriority = fun req -> aggregateApi.Override req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : PlanningPriorityApi =
        {
            PrioritizeEntity = internalApi.PrioritizeEntity >> TaskResult.mapError mapAppErrorToApiError
            OverridePriority = internalApi.OverridePriority >> TaskResult.mapError mapAppErrorToApiError
        }
