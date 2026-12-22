module Medhavi.Client.Demand.Prioritization.PrioritizationActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveAssignment (ctx: ActionExecutionContext) : Task<Result<PlanningPriorityDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.PrioritizeDemand.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let prioritizeEntity: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.PrioritizeDemand.Commands
            match! resolveAssignment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let targetOpt =
                match existingOpt with
                | Some dto -> Some(dto.EntityType, dto.EntityId)
                | None ->
                    ActionHandler.trySingleTarget ctx
                    |> Option.map(fun eId ->
                        let eType =
                            match ctx.Payload with
                            | CustomParameters p ->
                                match Map.tryFind "EntityType" p with
                                | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> t
                                | _ -> "Item"
                            | _ -> "Item"

                        (eType, eId))

            match targetOpt with
            | None -> return Error "Select a planning priority row to prioritize."
            | Some(entityType, entityId) ->
                let tryDecimal key =
                    match ctx.Payload with
                    | CustomParameters p ->
                        match Map.tryFind key p with
                        | Some(DecimalValue d) -> Some d
                        | _ -> None
                    | _ -> None

                let req: PrioritizePlanningEntityReq =
                    { EntityType = entityType
                      EntityId = entityId
                      RevenueContribution = tryDecimal "RevenueContribution"
                      StrategicImportance = tryDecimal "StrategicImportance"
                      RiskExposure = tryDecimal "RiskExposure"
                      ContractualObligation = tryDecimal "ContractualObligation" }

                match! api.PrioritizeEntity req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Planning entity '{dto.EntityId}' prioritized as '{dto.CurrentPriority}' (Composite Score: {dto.PriorityScore:F2}).",
                                [ PrioritizationGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let overridePriority: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.PrioritizeDemand.Commands
            match! resolveAssignment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let targetOpt =
                match existingOpt with
                | Some dto -> Some(dto.EntityType, dto.EntityId)
                | None -> ActionHandler.trySingleTarget ctx |> Option.map(fun eId -> ("Item", eId))

            let newPriorityOpt =
                match ctx.Payload with
                | CustomParameters p ->
                    match Map.tryFind "NewPriority" p with
                    | Some(StringValue pri) when not(String.IsNullOrWhiteSpace pri) -> Some(pri.Trim())
                    | _ -> None
                | ReasonedAction(code, _) when not(String.IsNullOrWhiteSpace code) -> Some(code.Trim())
                | _ -> None

            let justOpt =
                match ctx.Payload with
                | CustomParameters p ->
                    match Map.tryFind "Justification" p with
                    | Some(StringValue j) when not(String.IsNullOrWhiteSpace j) -> Some(j.Trim())
                    | _ -> None
                | ReasonedAction(_, Some comment) when not(String.IsNullOrWhiteSpace comment) -> Some(comment.Trim())
                | _ -> None

            match targetOpt, newPriorityOpt, justOpt with
            | None, _, _ -> return Error "Select a planning priority row to override."
            | _, None, _ -> return Error "NewPriority level is required for priority override."
            | _, _, None -> return Error "Justification is required for priority override."
            | Some(entityType, entityId), Some newPriority, Some justification ->
                let req: OverridePlanningPriorityReq =
                    { EntityType = entityType
                      EntityId = entityId
                      NewPriority = newPriority
                      Justification = justification
                      PlannerId = "Planner-UI" }

                match! api.OverridePriority req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Priority for '{dto.EntityId}' overridden to '{dto.CurrentPriority}'.",
                                [ PrioritizationGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [ PrioritizationGrid.PrioritizationActions.prioritizeEntity.Id, prioritizeEntity
      PrioritizationGrid.PrioritizationActions.overridePriority.Id, overridePriority ]
