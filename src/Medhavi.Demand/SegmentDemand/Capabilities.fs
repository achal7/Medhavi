/// CA-D-004 — Segment Demand Parent Capability API
/// Maps child aggregate domain entities to public DTOs
module Medhavi.Demand.SegmentDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment

let create (aggregateApi: Capabilities.AggregateApi) : PlanningClassificationApi =

    let classifyEntity (req: ClassifyPlanningEntityReq) : Task<Result<PlanningClassificationDto, ApiError>> =
        aggregateApi.Classify req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let overrideClassification
        (req: OverridePlanningClassificationReq)
        : Task<Result<PlanningClassificationDto, ApiError>> =
        aggregateApi.Override req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { ClassifyEntity = classifyEntity
      OverrideClassification = overrideClassification }
