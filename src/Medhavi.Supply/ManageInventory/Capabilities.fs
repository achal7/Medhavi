namespace Medhavi.Supply.ManageInventory

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers
open Medhavi.Supply.ManageInventory

type InternalPositionApi =
    { Update: UpdateInventoryPositionReq -> Task<Result<InventoryPositionAssessmentDto, ApplicationError>> }

type InternalPolicyApi =
    { Update: UpdateInventoryPolicyReq -> Task<Result<InventoryPolicyAssignmentDto, ApplicationError>> }

type InternalHealthApi =
    { Publish: PublishInventoryHealthReq -> Task<Result<InventoryHealthAssessmentDto, ApplicationError>> }

/// CA-S-003 Manage Inventory — Capability Parent API
/// Traces to: CR-S-008, CR-S-009, CR-S-010, FS-S-020, FS-S-021, FS-S-022, BW-S-020, BW-S-021, BW-S-022
type Capabilities =
    { Position: InternalPositionApi
      Policy: InternalPolicyApi
      Health: InternalHealthApi }

module Capabilities =
    let create
        (positionAggApi: InventoryPosition.Capabilities)
        (policyAggApi: InventoryPolicy.Capabilities)
        (healthAggApi: InventoryHealth.Capabilities)
        : Capabilities =
        {
            Position = { Update = fun req -> positionAggApi.Update req |> TaskResult.map InventoryPosition.Projection.mapToDto }
            Policy = { Update = fun req -> policyAggApi.Update req |> TaskResult.map InventoryPolicy.Projection.mapToDto }
            Health = { Publish = fun req -> healthAggApi.Publish req |> TaskResult.map InventoryHealth.Projection.mapToDto }
        }

    let toPublicApi (internalApis: Capabilities) : ManageInventoryApis =
        {
            Position = { Update = internalApis.Position.Update >> TaskResult.mapError mapAppErrorToApiError }
            Policy = { Update = internalApis.Policy.Update >> TaskResult.mapError mapAppErrorToApiError }
            Health = { Publish = internalApis.Health.Publish >> TaskResult.mapError mapAppErrorToApiError }
        }

