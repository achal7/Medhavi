namespace Medhavi.Demand.EvaluateDemandQuality

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment

/// CA-D-007 — Evaluate Demand Quality Parent Capability API
type Capabilities =
    {
        EvaluateQuality: EvaluateForecastQualityReq -> Task<Result<ForecastQualityAssessmentDto, ApplicationError>>
        PublishAssessment:
            PublishForecastQualityAssessmentReq -> Task<Result<ForecastQualityAssessmentDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: ForecastQualityAssessment.Capabilities) : Capabilities =
        {
            EvaluateQuality = fun req -> aggregateApi.Evaluate req |> TaskResult.map Projection.mapToDto
            PublishAssessment = fun req -> aggregateApi.Publish req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : ForecastQualityApi =
        {
            EvaluateQuality = internalApi.EvaluateQuality >> TaskResult.mapError mapAppErrorToApiError
            PublishAssessment = internalApi.PublishAssessment >> TaskResult.mapError mapAppErrorToApiError
        }
