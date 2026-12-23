namespace Medhavi.Demand.ClassifyDemand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment

/// CA-D-005 — Classify Demand Parent Capability API
type Capabilities =
    {
        ClassifyBehavior: ClassifyDemandBehaviorReq -> Task<Result<DemandBehaviorAssignmentDto, ApplicationError>>
        OverrideBehavior: OverrideDemandBehaviorReq -> Task<Result<DemandBehaviorAssignmentDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: DemandBehaviorAssignment.Capabilities) : Capabilities =
        {
            ClassifyBehavior = fun req -> aggregateApi.Classify req |> TaskResult.map Projection.mapToDto
            OverrideBehavior = fun req -> aggregateApi.Override req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : DemandBehaviorClassificationApi =
        {
            ClassifyBehavior = internalApi.ClassifyBehavior >> TaskResult.mapError mapAppErrorToApiError
            OverrideBehavior = internalApi.OverrideBehavior >> TaskResult.mapError mapAppErrorToApiError
        }
