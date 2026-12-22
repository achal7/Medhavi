module Medhavi.Client.Demand.Classification.DemandBehaviorClassificationActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveAssignment (ctx: ActionExecutionContext) : Task<Result<DemandBehaviorAssignmentDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.ClassifyDemand.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let classifyBehavior: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ClassifyDemand.Commands
            match! resolveAssignment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let targetOpt =
                match existingOpt with
                | Some dto -> Some(dto.ItemId, dto.LocationId, dto.Dimension)
                | None ->
                    let dim =
                        match ctx.Payload with
                        | CustomParameters p ->
                            match Map.tryFind "Dimension" p with
                            | Some(StringValue d) when not(String.IsNullOrWhiteSpace d) -> d
                            | _ -> "StatisticalPattern"
                        | _ -> "StatisticalPattern"

                    match ActionHandler.trySingleTarget ctx with
                    | Some key when key.Contains("@") ->
                        let parts = key.Split('@')
                        Some(parts.[0], parts.[1], dim)
                    | Some key when key.Contains("#") ->
                        let parts = key.Split('#')
                        Some(parts.[0], parts.[1], dim)
                    | _ -> None

            match targetOpt with
            | None -> return Error "Select an Item-Location demand behavior row to classify."
            | Some(itemId, locId, dimension) ->
                let! allObs = ctx.Domain.Demand.UnderstandDemand.Observation.Queries.GetAll()

                let acceptedQuantities =
                    allObs
                    |> List.filter(fun o ->
                        o.LifecycleState = "Accepted"
                        && o.Item.Equals(itemId, StringComparison.OrdinalIgnoreCase)
                        && o.Location.Equals(locId, StringComparison.OrdinalIgnoreCase))
                    |> List.sortBy(fun o -> o.BusinessTime)
                    |> List.map(fun o -> o.Quantity)

                if List.isEmpty acceptedQuantities then
                    return Error $"No Accepted Demand Observations found for {itemId} @ {locId} to classify behavior."
                else
                    let req: ClassifyDemandBehaviorReq =
                        {
                            ItemId = itemId
                            LocationId = locId
                            Dimension = dimension
                            DemandQuantities = acceptedQuantities
                        }

                    match! api.ClassifyBehavior req with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Demand behavior classified for {dto.ItemId} @ {dto.LocationId}: Pattern is '{dto.CurrentClassification}' ({dto.ClassificationConfidence} confidence).",
                                    [ DemandBehaviorClassificationGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
        }

let overrideBehavior: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ClassifyDemand.Commands
            match! resolveAssignment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let targetOpt =
                match existingOpt with
                | Some dto -> Some(dto.ItemId, dto.LocationId, dto.Dimension)
                | None ->
                    match ActionHandler.trySingleTarget ctx with
                    | Some key when key.Contains("@") ->
                        let parts = key.Split('@')
                        Some(parts.[0], parts.[1], "StatisticalPattern")
                    | Some key when key.Contains("#") ->
                        let parts = key.Split('#')
                        Some(parts.[0], parts.[1], "StatisticalPattern")
                    | _ -> None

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
            | None, _, _ -> return Error "Select an Item-Location demand behavior row to override."
            | _, None, _ -> return Error "NewClassification is required to override demand behavior."
            | _, _, None -> return Error "Justification is required to override demand behavior."
            | Some(itemId, locId, dimension), Some newClass, Some justification ->
                let req: OverrideDemandBehaviorReq =
                    {
                        ItemId = itemId
                        LocationId = locId
                        Dimension = dimension
                        NewClassification = newClass
                        Justification = justification
                        PlannerId = "Planner-UI"
                    }

                match! api.OverrideBehavior req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Demand behavior pattern for {dto.ItemId} @ {dto.LocationId} overridden to '{dto.CurrentClassification}'.",
                                [ DemandBehaviorClassificationGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [
        DemandBehaviorClassificationGrid.DemandClassificationActions.classifyBehavior.Id, classifyBehavior
        DemandBehaviorClassificationGrid.DemandClassificationActions.overrideBehavior.Id, overrideBehavior
    ]
