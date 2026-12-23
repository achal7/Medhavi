namespace Medhavi.Supply.EvaluateSupplyQuality

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type EvaluateSupplyQualityApis =
    {
        Evaluate: EvaluateSupplyQualityReq -> Task<Result<SupplyQualityAssessmentDto, ApiError>>
    }

/// CA-S-010 — Evaluate Supply Quality Capability API
/// Traces to: CR-S-022, FS-S-090, BN-S-090
type Capabilities =
    {
        Evaluate: EvaluateSupplyQualityReq -> Task<Result<SupplyQualityAssessmentDto, ApplicationError>>
    }

module Capabilities =
    let create (aggApi: SupplyQualityAssessment.Capabilities) : Capabilities =
        let evaluate (req: EvaluateSupplyQualityReq) : Task<Result<SupplyQualityAssessmentDto, ApplicationError>> =
            taskResult {
                let! domainAgg = aggApi.Evaluate req

                match SupplyQualityAssessment.Projection.mapToDto domainAgg with
                | Some dto ->
                    return dto
                | None ->
                    return!
                        TaskResult.fail(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization "Failed to map SupplyQualityAssessment to DTO"
                            )
                        )
            }

        { Evaluate = evaluate }

    let toPublicApi (internalApis: Capabilities) : EvaluateSupplyQualityApis =
        { Evaluate = internalApis.Evaluate >> TaskResult.mapError mapAppErrorToApiError }
