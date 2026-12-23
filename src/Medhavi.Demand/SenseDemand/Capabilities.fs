namespace Medhavi.Demand.SenseDemand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment

/// CA-D-003 Sense Demand — Capability Parent API
/// Traces to: CA-D-003, FS-D-009, FS-D-010
type Capabilities =
    {
        InitializeBaseline: InitializeBaselineReq -> Task<Result<DemandBehaviorAssessmentDto, ApplicationError>>
        RefreshBaseline: RefreshBaselineReq -> Task<Result<DemandBehaviorAssessmentDto, ApplicationError>>
        EvaluateSignal: EvaluateDemandSignalReq -> Task<Result<DemandBehaviorAssessmentDto, ApplicationError>>
        EvaluateForecastRefresh:
            EvaluateForecastRefreshReq -> Task<Result<ForecastRefreshDecisionDto, ApplicationError>>
    }

module Capabilities =

    let create (aggregateApi: DemandBehaviorAssessment.Capabilities) : Capabilities =
        {
            InitializeBaseline = fun req -> aggregateApi.InitializeBaseline req |> TaskResult.map Projection.mapToDto
            RefreshBaseline = fun req -> aggregateApi.RefreshBaseline req |> TaskResult.map Projection.mapToDto
            EvaluateSignal = fun req -> aggregateApi.EvaluateSignal req |> TaskResult.map Projection.mapToDto
            EvaluateForecastRefresh = aggregateApi.EvaluateForecastRefresh
        }

    let toPublicApi (internalApi: Capabilities) : DemandBehaviorAssessmentApi =
        {
            InitializeBaseline = internalApi.InitializeBaseline >> TaskResult.mapError mapAppErrorToApiError
            RefreshBaseline = internalApi.RefreshBaseline >> TaskResult.mapError mapAppErrorToApiError
            EvaluateSignal = internalApi.EvaluateSignal >> TaskResult.mapError mapAppErrorToApiError
            EvaluateForecastRefresh = internalApi.EvaluateForecastRefresh >> TaskResult.mapError mapAppErrorToApiError
        }
