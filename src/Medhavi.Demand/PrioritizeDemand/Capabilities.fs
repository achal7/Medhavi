/// CA-D-006 — Prioritize Demand Parent Capability API
module Medhavi.Demand.PrioritizeDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment

let create (aggregateApi: Capabilities.AggregateApi) : PlanningPriorityApi =

    let prioritizeEntity (req: PrioritizePlanningEntityReq) : Task<Result<PlanningPriorityDto, ApiError>> =
        aggregateApi.Prioritize req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let overridePriority (req: OverridePlanningPriorityReq) : Task<Result<PlanningPriorityDto, ApiError>> =
        aggregateApi.Override req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { PrioritizeEntity = prioritizeEntity
      OverridePriority = overridePriority }
