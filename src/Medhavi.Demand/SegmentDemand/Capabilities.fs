namespace Medhavi.Demand.SegmentDemand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment

/// CA-D-004 — Segment Demand Parent Capability API
type Capabilities =
    {
        ClassifyEntity: ClassifyPlanningEntityReq -> Task<Result<PlanningClassificationDto, ApplicationError>>
        OverrideClassification:
            OverridePlanningClassificationReq -> Task<Result<PlanningClassificationDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: PlanningClassificationAssignment.Capabilities) : Capabilities =
        {
            ClassifyEntity = fun req -> aggregateApi.Classify req |> TaskResult.map Projection.mapToDto
            OverrideClassification = fun req -> aggregateApi.Override req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : PlanningClassificationApi =
        {
            ClassifyEntity = internalApi.ClassifyEntity >> TaskResult.mapError mapAppErrorToApiError
            OverrideClassification = internalApi.OverrideClassification >> TaskResult.mapError mapAppErrorToApiError
        }
