namespace Medhavi.Demand.ForecastDemand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ForecastDemand.ForecastPublication

/// CA-D-002 Forecast Demand — Capability Parent API
/// Traces to: CA-D-002, FS-D-005, FS-D-006, FS-D-007, FS-D-008
type Capabilities =
    {
        InitiateCycle: InitiateForecastCycleReq -> Task<Result<ForecastPublicationDto, ApplicationError>>
        SelectChampionModel: SelectChampionModelReq -> Task<Result<ForecastPublicationDto, ApplicationError>>
        ProduceProjection: ProduceForecastProjectionReq -> Task<Result<ForecastPublicationDto, ApplicationError>>
        ApplyOverride: ApplyPlannerOverrideReq -> Task<Result<ForecastPublicationDto, ApplicationError>>
        Publish: PublishForecastPublicationReq -> Task<Result<ForecastPublicationDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: ForecastPublication.Capabilities) : Capabilities =
        {
            InitiateCycle = fun req -> aggregateApi.InitiateCycle req |> TaskResult.map Projection.mapToDto
            SelectChampionModel = fun req -> aggregateApi.SelectChampionModel req |> TaskResult.map Projection.mapToDto
            ProduceProjection = fun req -> aggregateApi.ProduceProjection req |> TaskResult.map Projection.mapToDto
            ApplyOverride = fun req -> aggregateApi.ApplyOverride req |> TaskResult.map Projection.mapToDto
            Publish = fun req -> aggregateApi.Publish req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : ForecastPublicationApi =
        {
            InitiateCycle = internalApi.InitiateCycle >> TaskResult.mapError mapAppErrorToApiError
            SelectChampionModel = internalApi.SelectChampionModel >> TaskResult.mapError mapAppErrorToApiError
            ProduceProjection = internalApi.ProduceProjection >> TaskResult.mapError mapAppErrorToApiError
            ApplyOverride = internalApi.ApplyOverride >> TaskResult.mapError mapAppErrorToApiError
            Publish = internalApi.Publish >> TaskResult.mapError mapAppErrorToApiError
        }
