/// CA-D-002 Forecast Demand — Capability Parent API
/// Traces to: CA-D-002, FS-D-005, FS-D-006, FS-D-007, FS-D-008
module Medhavi.Demand.ForecastDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ForecastDemand.ForecastPublication

let create (aggregateApi: Capabilities.AggregateApi) : ForecastPublicationApi =

    let initiateCycle (req: InitiateForecastCycleReq) : Task<Result<ForecastPublicationDto, ApiError>> =
        aggregateApi.InitiateCycle req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let selectChampionModel (req: SelectChampionModelReq) : Task<Result<ForecastPublicationDto, ApiError>> =
        aggregateApi.SelectChampionModel req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let produceProjection (req: ProduceForecastProjectionReq) : Task<Result<ForecastPublicationDto, ApiError>> =
        aggregateApi.ProduceProjection req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let applyOverride (req: ApplyPlannerOverrideReq) : Task<Result<ForecastPublicationDto, ApiError>> =
        aggregateApi.ApplyOverride req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let publish (req: PublishForecastPublicationReq) : Task<Result<ForecastPublicationDto, ApiError>> =
        aggregateApi.Publish req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { InitiateCycle = initiateCycle
      SelectChampionModel = selectChampionModel
      ProduceProjection = produceProjection
      ApplyOverride = applyOverride
      Publish = publish }
