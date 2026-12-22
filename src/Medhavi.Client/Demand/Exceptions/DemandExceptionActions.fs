module Medhavi.Client.Demand.Exceptions.DemandExceptionActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveEvidence (ctx: ActionExecutionContext) : Task<Result<DemandExceptionEvidenceDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.DetectDemandExceptions.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let evaluateException: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.DetectDemandExceptions.Commands
            match! resolveEvidence ctx with
            | Error msg -> return Error msg
            | Ok dtoOpt ->

            let reqResult: Result<EvaluateDemandExceptionReq, string> =
                match ctx.Payload with
                | CustomParameters p ->
                    let scopeOpt =
                        match Map.tryFind "ScopeId" p with
                        | Some(StringValue s) when not(String.IsNullOrWhiteSpace s) -> Some(s.Trim())
                        | _ -> dtoOpt |> Option.map(fun d -> d.ScopeId) |> Option.orElse ctx.PlanningContext.ScopeId

                    let entityTypeOpt =
                        match Map.tryFind "EntityType" p with
                        | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> Some(t.Trim())
                        | _ -> dtoOpt |> Option.map(fun d -> d.EntityType)

                    let entityIdOpt =
                        match Map.tryFind "EntityId" p with
                        | Some(StringValue e) when not(String.IsNullOrWhiteSpace e) -> Some(e.Trim())
                        | _ -> dtoOpt |> Option.map(fun d -> d.EntityId)

                    let exTypeOpt =
                        match Map.tryFind "ExceptionType" p with
                        | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> Some(t.Trim())
                        | _ -> dtoOpt |> Option.map(fun d -> d.ExceptionType)

                    let metricOpt =
                        match Map.tryFind "TriggeringMetric" p with
                        | Some(StringValue m) when not(String.IsNullOrWhiteSpace m) -> Some(m.Trim())
                        | _ -> dtoOpt |> Option.map(fun d -> d.TriggeringMetric)

                    let valOpt =
                        match Map.tryFind "MetricValue" p with
                        | Some(DecimalValue v) -> Some v
                        | Some(IntValue i) -> Some(decimal i)
                        | _ -> dtoOpt |> Option.map(fun d -> d.MetricValue)

                    match scopeOpt, entityTypeOpt, entityIdOpt, exTypeOpt, metricOpt, valOpt with
                    | Some s, Some et, Some eid, Some ext, Some tm, Some mv ->
                        Ok
                            { ScopeId = s
                              EntityType = et
                              EntityId = eid
                              ExceptionType = ext
                              TriggeringMetric = tm
                              MetricValue = mv
                              HistoricalValues = None }
                    | _ ->
                        Error "ScopeId, EntityType, EntityId, ExceptionType, TriggeringMetric, and MetricValue are required."
                | _ ->
                    match dtoOpt with
                    | Some dto ->
                        Ok
                            { ScopeId = dto.ScopeId
                              EntityType = dto.EntityType
                              EntityId = dto.EntityId
                              ExceptionType = dto.ExceptionType
                              TriggeringMetric = dto.TriggeringMetric
                              MetricValue = dto.MetricValue
                              HistoricalValues = None }
                    | None -> Error "Select a demand exception row or provide evaluation parameters."

            match reqResult with
            | Error errMsg -> return Error errMsg
            | Ok req ->
                match! api.EvaluateException req with
                | Ok (Some evidence) ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Demand exception evaluated: {evidence.ExceptionType} on {evidence.EntityId} ({evidence.Severity}). {evidence.Rationale}",
                                [ DemandExceptionGrid.storeId; DataStoreId.literal "core-exception-store" ]
                            )
                        )
                | Ok None ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Demand exception evaluated for {req.EntityId}: No active violation detected under current threshold policies.",
                                [ DemandExceptionGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [ DemandExceptionGrid.DemandExceptionActions.evaluateException.Id, evaluateException ]
