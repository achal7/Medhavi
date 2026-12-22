/// CA-D-003 Sense Demand — Capability Parent API
/// Traces to: CA-D-003, FS-D-009, FS-D-010
module Medhavi.Demand.SenseDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment

let create (aggregateApi: Capabilities.AggregateApi) : DemandBehaviorAssessmentApi =

    let initializeBaseline (req: InitializeBaselineReq) : Task<Result<DemandBehaviorAssessmentDto, ApiError>> =
        aggregateApi.InitializeBaseline req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let refreshBaseline (req: RefreshBaselineReq) : Task<Result<DemandBehaviorAssessmentDto, ApiError>> =
        aggregateApi.RefreshBaseline req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let evaluateSignal (req: EvaluateDemandSignalReq) : Task<Result<DemandBehaviorAssessmentDto, ApiError>> =
        aggregateApi.EvaluateSignal req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let evaluateForecastRefresh (req: EvaluateForecastRefreshReq) : Task<Result<ForecastRefreshDecisionDto, ApiError>> =
        aggregateApi.EvaluateForecastRefresh req
        |> TaskResult.mapError mapAppErrorToApiError

    { InitializeBaseline = initializeBaseline
      RefreshBaseline = refreshBaseline
      EvaluateSignal = evaluateSignal
      EvaluateForecastRefresh = evaluateForecastRefresh }
