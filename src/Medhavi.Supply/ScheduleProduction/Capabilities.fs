namespace Medhavi.Supply.ScheduleProduction

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers


type InternalScheduleApi =
    { Create: CreateProductionScheduleReq -> Task<Result<ProductionScheduleDto, ApplicationError>> }

type InternalPublishedBaselineApi =
    { Publish: PublishProductionScheduleReq -> Task<Result<PublishedProductionScheduleDto, ApplicationError>> }

/// High-level Capability Composition and Command API for Schedule Production
/// Traces to: Supply Intelligence Specification §4.3.1 (CA-S-007, BW-S-070, BW-S-071, BN-S-060, BN-S-061)
type Capabilities =
    { Schedule: InternalScheduleApi
      PublishedBaseline: InternalPublishedBaselineApi }

module Capabilities =

    let create
        (scheduleAggApi: ProductionSchedule.Capabilities)
        (publishedAggApi: PublishedProductionSchedule.Capabilities)
        : Capabilities =
        {
            Schedule = { Create = fun req -> scheduleAggApi.Create req |> TaskResult.map ProductionSchedule.Projection.toDto }
            PublishedBaseline = { Publish = fun req -> publishedAggApi.Publish req |> TaskResult.map PublishedProductionSchedule.Projection.toDto }
        }

    let toPublicApi (internalApis: Capabilities) : ScheduleProductionApis =
        {
            Schedule = { Create = internalApis.Schedule.Create >> TaskResult.mapError mapAppErrorToApiError }
            PublishedBaseline = { Publish = internalApis.PublishedBaseline.Publish >> TaskResult.mapError mapAppErrorToApiError }
        }
