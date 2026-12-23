namespace Medhavi.Supply.ManageCapacity

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type InternalPositionApi =
    { Update: UpdateCapacityPositionReq -> Task<Result<CapacityPositionAssessmentDto, ApplicationError>> }

type InternalHealthApi =
    { Publish: PublishCapacityHealthReq -> Task<Result<CapacityHealthAssessmentDto, ApplicationError>> }

/// CA-S-004 Manage Capacity — Capability Parent API
/// Traces to: CR-S-011, CR-S-012, FS-S-030, FS-S-031, BW-S-030, BW-S-031
type Capabilities =
    { Position: InternalPositionApi
      Health: InternalHealthApi }

module Capabilities =
    let create
        (positionAggApi: CapacityPosition.Capabilities)
        (healthAggApi: CapacityHealth.Capabilities)
        : Capabilities =
        {
            Position = { Update = fun req -> positionAggApi.Update req |> TaskResult.map CapacityPosition.Projection.mapToDto }
            Health = { Publish = fun req -> healthAggApi.Publish req |> TaskResult.map CapacityHealth.Projection.mapToDto }
        }

    let toPublicApi (internalApis: Capabilities) : ManageCapacityApis =
        {
            Position = { Update = internalApis.Position.Update >> TaskResult.mapError mapAppErrorToApiError }
            Health = { Publish = internalApis.Health.Publish >> TaskResult.mapError mapAppErrorToApiError }
        }
