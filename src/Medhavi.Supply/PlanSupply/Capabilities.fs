namespace Medhavi.Supply.PlanSupply

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type PlanSupplyApis =
    { Plan: SupplyPlanApi }

type InternalPlanApi =
    { Generate: GenerateSupplyPlanReq -> Task<Result<SupplyPlanDto, ApplicationError>>
      Evaluate: EvaluateSupplyPlanReq -> Task<Result<SupplyPlanDto, ApplicationError>>
      Publish: PublishSupplyPlanReq -> Task<Result<SupplyPlanDto, ApplicationError>> }

/// CA-S-002 Plan Supply — Capability Parent API
/// Traces to: CR-S-005, CR-S-006, CR-S-007, FS-S-010, FS-S-011, FS-S-012, BW-S-010, BW-S-011, BW-S-012
type Capabilities =
    { Plan: InternalPlanApi }

module Capabilities =
    let create (planAggApi: SupplyPlan.Capabilities) : Capabilities =
        { Plan =
            { Generate = fun req -> planAggApi.Generate req |> TaskResult.map SupplyPlan.Projection.mapToDto
              Evaluate = fun req -> planAggApi.Evaluate req |> TaskResult.map SupplyPlan.Projection.mapToDto
              Publish = fun req -> planAggApi.Publish req |> TaskResult.map SupplyPlan.Projection.mapToDto } }

    let toPublicApi (internalApis: Capabilities) : PlanSupplyApis =
        { Plan =
            { Generate = internalApis.Plan.Generate >> TaskResult.mapError mapAppErrorToApiError
              Evaluate = internalApis.Plan.Evaluate >> TaskResult.mapError mapAppErrorToApiError
              Publish = internalApis.Plan.Publish >> TaskResult.mapError mapAppErrorToApiError } }
