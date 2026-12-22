module Medhavi.Client.Core.Demand.DemandActions

open System
open Medhavi.Contracts.SemanticModel
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ActionExecution
open Medhavi.Client
open Medhavi.Client.Core.Demand

/// Authoritative Application Command Handlers for Enterprise Demand Orders.
let satisfyDemand: ActionHandler =
    ActionHandler.forEachTarget
        "No demand order selected to satisfy."
        [ DemandOrdersGrid.storeId; DataStoreId.literal "core-exception-store" ]
        (ActionHandler.defaultBatchSummary "demand order" "fulfilled and marked satisfied")
        (fun demandId ctx ->
            task {
                let api = ctx.Domain.Core.DemandManagement.Commands

                match!
                    api.Satisfy
                        {
                            DemandId = demandId
                            SatisfactionTime = DateTimeOffset.Now
                        }
                with
                | Ok dto -> return Ok $"Demand '{dto.Id}' fulfilled and marked satisfied."
                | Error err -> return Error err.Message
            })

let cancelDemand: ActionHandler =
    ActionHandler.forEachTarget
        "No demand order selected to cancel."
        [ DemandOrdersGrid.storeId; DataStoreId.literal "core-exception-store" ]
        (ActionHandler.defaultBatchSummary "demand order" "cancelled in enterprise ledger")
        (fun demandId ctx ->
            task {
                let api = ctx.Domain.Core.DemandManagement.Commands

                match!
                    api.Cancel
                        {
                            DemandId = demandId
                            CancellationTime = DateTimeOffset.Now
                            Reason = "Cancelled by planner"
                        }
                with
                | Ok dto -> return Ok $"Demand '{dto.Id}' cancelled in enterprise ledger."
                | Error err -> return Error err.Message
            })

let explainShortage: ActionHandler =
    ActionHandler.forSingleTarget
        "No demand order selected for shortage explanation."
        (fun demandId _ctx -> task { return Ok(ActionExecutionOutcome.ExplainRequested(demandId, "Demand")) })

let all: (ActionDefId * ActionHandler) list =
    [
        DemandOrdersGrid.DemandGridActions.satisfy.Id, satisfyDemand
        DemandOrdersGrid.DemandGridActions.cancel.Id, cancelDemand
        DemandOrdersGrid.DemandGridActions.explainShortage.Id, explainShortage
    ]
