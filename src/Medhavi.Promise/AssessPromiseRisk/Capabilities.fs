namespace Medhavi.Promise.AssessPromiseRisk

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Promise
open Medhavi.Promise.AclHelpers

/// CA-P-007 Assess Promise Risk and Resilience — Parent Capabilities
type Capabilities = { Risk: PromiseRiskApi }

module Capabilities =
    let create (riskAggApi: PromiseRiskAssessment.Capabilities) : Capabilities =
        let assess (req: AssessCommitmentRiskReq) : Task<Result<PromiseRiskAssessmentDto, ApiError>> =
            riskAggApi.Assess req
            |> TaskResult.map PromiseRiskAssessment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let escalate (req: EscalateRiskBreachReq) : Task<Result<PromiseRiskAssessmentDto, ApiError>> =
            riskAggApi.Escalate req
            |> TaskResult.map PromiseRiskAssessment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let riskApi: PromiseRiskApi =
            { Assess = assess
              Escalate = escalate }

        { Risk = riskApi }

