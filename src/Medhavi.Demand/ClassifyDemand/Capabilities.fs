/// CA-D-005 — Classify Demand Parent Capability API
/// Maps child aggregate domain entities to public DTOs
module Medhavi.Demand.ClassifyDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment

let create (aggregateApi: Capabilities.AggregateApi) : DemandBehaviorClassificationApi =

    let classifyBehavior (req: ClassifyDemandBehaviorReq) : Task<Result<DemandBehaviorAssignmentDto, ApiError>> =
        aggregateApi.Classify req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let overrideBehavior (req: OverrideDemandBehaviorReq) : Task<Result<DemandBehaviorAssignmentDto, ApiError>> =
        aggregateApi.Override req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { ClassifyBehavior = classifyBehavior
      OverrideBehavior = overrideBehavior }
