/// CA-D-007 — Evaluate Demand Quality Parent Capability API
module Medhavi.Demand.EvaluateDemandQuality.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment

let create (aggregateApi: Capabilities.AggregateApi) : ForecastQualityApi =

    let evaluateQuality (req: EvaluateForecastQualityReq) : Task<Result<ForecastQualityAssessmentDto, ApiError>> =
        aggregateApi.Evaluate req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let publishAssessment
        (req: PublishForecastQualityAssessmentReq)
        : Task<Result<ForecastQualityAssessmentDto, ApiError>> =
        aggregateApi.Publish req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { EvaluateQuality = evaluateQuality
      PublishAssessment = publishAssessment }
