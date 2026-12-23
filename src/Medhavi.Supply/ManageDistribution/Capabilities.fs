namespace Medhavi.Supply.ManageDistribution

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type InternalRecommendationApi =
    { Create: CreateDistributionRecommendationReq -> Task<Result<DistributionRecommendationDto, ApplicationError>> }

type InternalPlanApi =
    { Publish: PublishDistributionPlanReq -> Task<Result<DistributionPlanDto, ApplicationError>> }

/// CA-S-008 — Manage Distribution Capability Parent API
/// Traces to: CR-S-019, CR-S-020, FS-S-080, FS-S-081, BN-S-070, BN-S-071
type Capabilities =
    { Recommendation: InternalRecommendationApi
      Plan: InternalPlanApi }

module Capabilities =
    let create
        (recAggApi: DistributionRecommendation.Capabilities)
        (planAggApi: DistributionPlan.Capabilities)
        : Capabilities =
        {
            Recommendation = { Create = fun req -> recAggApi.Create req |> TaskResult.map DistributionRecommendation.Projection.toDto }
            Plan = { Publish = fun req -> planAggApi.Publish req |> TaskResult.map DistributionPlan.Projection.toDto }
        }

    let toPublicApi (internalApis: Capabilities) : ManageDistributionApis =
        {
            Recommendation = { Create = internalApis.Recommendation.Create >> TaskResult.mapError mapAppErrorToApiError }
            Plan = { Publish = internalApis.Plan.Publish >> TaskResult.mapError mapAppErrorToApiError }
        }
