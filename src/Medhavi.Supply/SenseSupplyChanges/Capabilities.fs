namespace Medhavi.Supply.SenseSupplyChanges

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type SenseSupplyChangesApis =
    {
        Assess: AssessSupplyChangeReq -> Task<Result<SupplyChangeAssessmentDto, ApiError>>
        Archive: ArchiveSupplyChangeReq -> Task<Result<SupplyChangeAssessmentDto, ApiError>>
    }

/// CA-S-009 — Sense Supply Changes Capability API
/// Traces to: CR-S-021, FS-S-085, BN-S-080
type Capabilities =
    {
        Assess: AssessSupplyChangeReq -> Task<Result<SupplyChangeAssessmentDto, ApplicationError>>
        Archive: ArchiveSupplyChangeReq -> Task<Result<SupplyChangeAssessmentDto, ApplicationError>>
    }

module Capabilities =
    let create (aggApi: SupplyChangeAssessment.Capabilities) : Capabilities =
        {
            Assess = fun req -> aggApi.Assess req |> TaskResult.map SupplyChangeAssessment.Projection.mapToDto
            Archive = fun req -> aggApi.Archive req |> TaskResult.map SupplyChangeAssessment.Projection.mapToDto
        }

    let toPublicApi (internalApis: Capabilities) : SenseSupplyChangesApis =
        {
            Assess = internalApis.Assess >> TaskResult.mapError mapAppErrorToApiError
            Archive = internalApis.Archive >> TaskResult.mapError mapAppErrorToApiError
        }
