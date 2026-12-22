module Medhavi.Client.Demand.Forecast.ForecastActions

open System
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let initiateCycle: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ForecastDemand.Commands

            let scopeIdOpt, hStartOpt, hEndOpt, reasonOpt =
                match ctx.Payload with
                | CustomParameters p ->
                    let s =
                        match Map.tryFind "PlanningScopeId" p with
                        | Some(StringValue v) when not(String.IsNullOrWhiteSpace v) -> Some v
                        | _ -> ctx.PlanningContext.ScopeId
                    let hs =
                        match Map.tryFind "HorizonStart" p with
                        | Some(DateTimeValue d) -> Some d
                        | _ -> Some ctx.PlanningContext.Horizon.Start
                    let he =
                        match Map.tryFind "HorizonEnd" p with
                        | Some(DateTimeValue d) -> Some d
                        | _ -> Some ctx.PlanningContext.Horizon.End
                    let r =
                        match Map.tryFind "InitiationReason" p with
                        | Some(StringValue v) when not(String.IsNullOrWhiteSpace v) -> Some(v.Trim())
                        | _ -> None
                    s, hs, he, r
                | _ -> ctx.PlanningContext.ScopeId, Some ctx.PlanningContext.Horizon.Start, Some ctx.PlanningContext.Horizon.End, None

            match scopeIdOpt, hStartOpt, hEndOpt, reasonOpt with
            | None, _, _, _ -> return Error "PlanningScopeId is required to initiate a forecast cycle."
            | _, _, _, None -> return Error "InitiationReason is required to initiate a forecast cycle."
            | Some scopeId, Some hs, Some he, Some reason ->
                if he <= hs then
                    return Error "HorizonEnd must be strictly after HorizonStart."
                else
                    match!
                        api.InitiateCycle
                            { PlanningScopeId = scopeId
                              HorizonStart = hs
                              HorizonEnd = he
                              InitiationReason = reason }
                    with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Forecast cycle '{dto.PublicationId}' initiated for scope '{dto.PlanningScopeId}'.",
                                    [ ForecastGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
            | _ -> return Error "Valid HorizonStart and HorizonEnd dates are required."
        }

let produceProjection: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ForecastDemand.Commands

            match ActionHandler.trySingleTarget ctx with
            | None -> return Error "No forecast publication selected to produce projection."
            | Some pubId ->
                match! api.ProduceProjection { PublicationId = pubId } with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Forecast projection produced for '{dto.PublicationId}' ({dto.Lines.Length} lines, Status: {dto.GenerationStatus}).",
                                [ ForecastGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let applyOverride: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ForecastDemand.Commands

            match ActionHandler.trySingleTarget ctx with
            | None -> return Error "No forecast publication selected to apply override."
            | Some pubId ->
                match ctx.Payload with
                | CustomParameters p ->
                    let itemOpt =
                        match Map.tryFind "ItemId" p with
                        | Some(StringValue v) when not(String.IsNullOrWhiteSpace v) -> Some(v.Trim())
                        | _ -> None
                    let locOpt =
                        match Map.tryFind "LocationId" p with
                        | Some(StringValue v) when not(String.IsNullOrWhiteSpace v) -> Some(v.Trim())
                        | _ -> None
                    let bucketOpt =
                        match Map.tryFind "BucketStart" p with
                        | Some(DateTimeValue d) -> Some d
                        | _ -> None
                    let newValOpt =
                        match Map.tryFind "NewValue" p with
                        | Some(DecimalValue d) -> Some d
                        | Some(IntValue i) -> Some(decimal i)
                        | _ -> None
                    let justOpt =
                        match Map.tryFind "Justification" p with
                        | Some(StringValue j) when not(String.IsNullOrWhiteSpace j) -> Some(j.Trim())
                        | _ -> None
                    let mgrApproved =
                        match Map.tryFind "IsDemandManagerApproved" p with
                        | Some(BooleanValue b) -> b
                        | _ -> false

                    match itemOpt, locOpt, bucketOpt, newValOpt, justOpt with
                    | Some item, Some loc, Some bucket, Some newVal, Some just ->
                        match!
                            api.ApplyOverride
                                { PublicationId = pubId
                                  ItemId = item
                                  LocationId = loc
                                  BucketStart = bucket
                                  NewValue = newVal
                                  Justification = just
                                  PlannerId = "Planner-UI"
                                  IsDemandManagerApproved = mgrApproved }
                        with
                        | Ok dto ->
                            return
                                Ok(
                                    ActionExecutionOutcome.Completed(
                                        $"Planner override applied on '{dto.PublicationId}' for {item} @ {loc} ({dto.Overrides.Length} overrides recorded).",
                                        [ ForecastGrid.storeId ]
                                    )
                                )
                        | Error err -> return Error err.Message
                    | _ ->
                        return Error "ItemId, LocationId, BucketStart, NewValue, and Justification are all required for ApplyOverride."
                | _ -> return Error "Override parameters are required."
        }

let publishForecast: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ForecastDemand.Commands
            match ActionHandler.trySingleTarget ctx with
            | Some pubId ->
                let req: PublishForecastPublicationReq = { PublicationId = pubId }

                match! api.Publish req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Forecast publication '{dto.PublicationId}' (v{dto.VersionNumber}) successfully published to planning horizon.",
                                [ ForecastGrid.storeId; DataStoreId.literal "demand-quality-store" ]
                            )
                        )
                | Error err -> return Error err.Message
            | None -> return Error "No forecast publication selected to publish."
        }

let selectChampionModel: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ForecastDemand.Commands
            match ActionHandler.trySingleTarget ctx with
            | Some pubId ->
                let modelIdOpt =
                    match ctx.Payload with
                    | CustomParameters p ->
                        match Map.tryFind "ChampionModelId" p with
                        | Some (StringValue m) when not (String.IsNullOrWhiteSpace m) -> Some (m.Trim())
                        | _ -> None
                    | ReasonedAction(code, _) when not (String.IsNullOrWhiteSpace code) -> Some (code.Trim())
                    | _ -> None

                match modelIdOpt with
                | None -> return Error "ChampionModelId must be explicitly selected."
                | Some modelId ->
                    let (wapeOpt, periodsOpt) =
                        match ctx.Payload with
                        | CustomParameters p ->
                            let w =
                                match Map.tryFind "WapeImprovementPercentage" p with
                                | Some (DecimalValue d) -> Some d
                                | _ -> None
                            let n =
                                match Map.tryFind "EvaluationPeriodsCount" p with
                                | Some (IntValue i) -> Some i
                                | _ -> None
                            (w, n)
                        | _ -> (None, None)

                    let req: SelectChampionModelReq =
                        { PublicationId = pubId
                          ChampionModelId = modelId
                          WapeImprovementPercentage = wapeOpt
                          EvaluationPeriodsCount = periodsOpt }

                    match! api.SelectChampionModel req with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Champion model '{dto.ChampionModelId}' selected for forecast publication '{dto.PublicationId}'.",
                                    [ ForecastGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
            | None -> return Error "No forecast publication selected to choose champion model."
        }

let all: (ActionDefId * ActionHandler) list =
    [ ForecastGrid.ForecastActions.publishForecast.Id, publishForecast
      ForecastGrid.ForecastActions.selectChampionModel.Id, selectChampionModel
      ForecastGrid.ForecastActions.initiateCycle.Id, initiateCycle
      ForecastGrid.ForecastActions.produceProjection.Id, produceProjection
      ForecastGrid.ForecastActions.applyOverride.Id, applyOverride ]
