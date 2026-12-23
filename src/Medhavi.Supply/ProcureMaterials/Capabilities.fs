namespace Medhavi.Supply.ProcureMaterials

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type ProcureMaterialsApisDependencies =
    {
        RecommendationAggregate: ProcurementRecommendation.Capabilities
        PlanAggregate: ProcurementPlan.Capabilities
    }


type InternalRecommendationApi =
    { Create: CreateProcurementRecommendationReq -> Task<Result<ProcurementRecommendationDto, ApplicationError>> }

type InternalPlanApi =
    { Publish: PublishProcurementPlanReq -> Task<Result<ProcurementPlanDto, ApplicationError>> }

/// Traces to: Supply Intelligence Specification §4.3.2 (CA-S-006, BW-S-060, BW-S-061, BN-S-050, BN-S-051)
type Capabilities =
    { Recommendation: InternalRecommendationApi
      Plan: InternalPlanApi }

module Capabilities =

    let create (deps: ProcureMaterialsApisDependencies) : Capabilities =
        {
            Recommendation =
                { Create =
                    fun req ->
                        deps.RecommendationAggregate.Create req
                        |> TaskResult.map ProcurementRecommendation.Projection.mapRecommendationToDto }
            Plan =
                { Publish =
                    fun req ->
                        deps.PlanAggregate.Publish req
                        |> TaskResult.map ProcurementPlan.Projection.mapPlanToDto }
        }

    let toPublicApi (internalApis: Capabilities) : ProcureMaterialsApis =
        {
            Recommendation =
                { Create = internalApis.Recommendation.Create >> TaskResult.mapError mapAppErrorToApiError }
            Plan =
                { Publish = internalApis.Plan.Publish >> TaskResult.mapError mapAppErrorToApiError }
        }
