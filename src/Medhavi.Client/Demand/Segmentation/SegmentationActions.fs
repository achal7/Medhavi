module Medhavi.Client.Demand.Segmentation.SegmentationActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveAssignment (ctx: ActionExecutionContext) : Task<Result<PlanningClassificationDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.SegmentDemand.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let classifyEntity: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.SegmentDemand.Commands
            match! resolveAssignment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let resolvedTarget =
                match existingOpt with
                | Some dto -> Ok(dto.EntityType, dto.EntityId, dto.ClassificationType)
                | None ->
                    match ActionHandler.trySingleTarget ctx with
                    | Some eId ->
                        let eType =
                            match ctx.Payload with
                            | CustomParameters p ->
                                match Map.tryFind "EntityType" p with
                                | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> t
                                | _ -> "Item"
                            | _ -> "Item"

                        let cType =
                            match ctx.Payload with
                            | CustomParameters p ->
                                match Map.tryFind "ClassificationType" p with
                                | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> t
                                | _ -> "ABC"
                            | _ -> "ABC"

                        Ok(eType, eId, cType)
                    | None -> Error "Select a segmentation row to re-classify an entity."

            match resolvedTarget with
            | Error errMsg -> return Error errMsg
            | Ok(entityType, entityId, classificationType) ->
                let revenuePct =
                    match ctx.Payload with
                    | CustomParameters p ->
                        match Map.tryFind "VolumeOrRevenuePercentage" p with
                        | Some(DecimalValue d) -> Some d
                        | _ -> None
                    | _ -> None

                let! histValues =
                    task {
                        let! obs = ctx.Domain.Demand.UnderstandDemand.Observation.Queries.GetAll()

                        let matching =
                            obs
                            |> List.filter(fun o ->
                                o.LifecycleState = "Accepted"
                                && o.Item.Equals(entityId, StringComparison.OrdinalIgnoreCase))
                            |> List.sortBy(fun o -> o.BusinessTime)
                            |> List.map(fun o -> o.Quantity)

                        return if List.isEmpty matching then None else Some matching
                    }

                let req: ClassifyPlanningEntityReq =
                    { EntityType = entityType
                      EntityId = entityId
                      ClassificationType = classificationType
                      VolumeOrRevenuePercentage = revenuePct
                      HistoricalDemandValues = histValues
                      AnalogItemId = None }

                match! api.ClassifyEntity req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Entity '{dto.EntityId}' classified as '{dto.CurrentClassification}' ({dto.ClassificationType}) with {dto.ClassificationConfidence} confidence.",
                                [ SegmentationGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let overrideClassification: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.SegmentDemand.Commands
            match! resolveAssignment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let targetOpt =
                match existingOpt with
                | Some dto -> Some(dto.EntityType, dto.EntityId, dto.ClassificationType)
                | None -> ActionHandler.trySingleTarget ctx |> Option.map(fun eId -> ("Item", eId, "ABC"))

            let newClassOpt =
                match ctx.Payload with
                | CustomParameters p ->
                    match Map.tryFind "NewClassification" p with
                    | Some(StringValue c) when not(String.IsNullOrWhiteSpace c) -> Some(c.Trim())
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

            match targetOpt, newClassOpt, justOpt with
            | None, _, _ -> return Error "Select a segmentation row to override classification."
            | _, None, _ -> return Error "NewClassification is required for planning classification override."
            | _, _, None -> return Error "Justification is required for planning classification override."
            | Some(entityType, entityId, classificationType), Some newClass, Some justification ->
                let req: OverridePlanningClassificationReq =
                    { EntityType = entityType
                      EntityId = entityId
                      ClassificationType = classificationType
                      NewClassification = newClass
                      Justification = justification
                      PlannerId = "Planner-UI" }

                match! api.OverrideClassification req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Planning classification for '{dto.EntityId}' overridden to '{dto.CurrentClassification}'.",
                                [ SegmentationGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [ SegmentationGrid.SegmentationActions.classifyEntity.Id, classifyEntity
      SegmentationGrid.SegmentationActions.overrideClassification.Id, overrideClassification ]
