module Medhavi.Nexus.Api.TraceabilityEndpoints

open System
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Routing
open Microsoft.Extensions.DependencyInjection
open Medhavi.Contracts.Traceability
open Medhavi.Nexus.Services.TraceabilityQueryAdapter

let private tryParseIntParam (raw: string) (minVal: int) (defaultVal: int) (name: string) : Result<int, string> =
    if String.IsNullOrWhiteSpace raw then
        Ok defaultVal
    else
        match Int32.TryParse raw with
        | true, v when v >= minVal -> Ok v
        | _ -> Error $"Invalid query parameter '{name}': expected integer >= {minVal}, got '{raw}'."

let private tryParseDateParam (raw: string) (name: string) : Result<DateTimeOffset option, string> =
    if String.IsNullOrWhiteSpace raw then
        Ok None
    else
        match DateTimeOffset.TryParse raw with
        | true, dt -> Ok(Some dt)
        | _ -> Error $"Invalid query parameter '{name}': expected ISO-8601 timestamp, got '{raw}'."

let mapTraceabilityEndpoints (app: IEndpointRouteBuilder) : IEndpointRouteBuilder =
    app.MapGet(
        "/api/traceability/events",
        Func<HttpContext, System.Threading.Tasks.Task<IResult>>(fun ctx ->
            task {
                let queryService = ctx.RequestServices.GetService<TraceabilityQueryService>()

                if isNull(box queryService) then
                    return Results.StatusCode(503)
                else
                    let toNonEmptyOpt (s: string) =
                        if String.IsNullOrWhiteSpace s then None else Some(s.Trim())

                    let search = toNonEmptyOpt(ctx.Request.Query["search"].ToString())
                    let corrId = toNonEmptyOpt(ctx.Request.Query["correlationId"].ToString())
                    let aggId = toNonEmptyOpt(ctx.Request.Query["aggregateId"].ToString())
                    let bc = toNonEmptyOpt(ctx.Request.Query["context"].ToString())
                    let sevOpt = toNonEmptyOpt(ctx.Request.Query["severity"].ToString())

                    let sevRes =
                        match sevOpt with
                        | None -> Ok None
                        | Some s -> parseSeverity s |> Result.map (fun _ -> Some s)

                    let limitRes = tryParseIntParam (ctx.Request.Query["limit"].ToString()) 1 5000 "limit"
                    let skipRes = tryParseIntParam (ctx.Request.Query["skip"].ToString()) 0 0 "skip"
                    let startRes = tryParseDateParam (ctx.Request.Query["startTime"].ToString()) "startTime"
                    let endRes = tryParseDateParam (ctx.Request.Query["endTime"].ToString()) "endTime"

                    match sevRes, limitRes, skipRes, startRes, endRes with
                    | Ok validSev, Ok limit, Ok skip, Ok startTime, Ok endTime ->
                        let query: TelemetryFilterQuery =
                            { SearchTerm = search
                              CorrelationId = corrId
                              AggregateId = aggId
                              BoundedContext = bc
                              MinimumSeverity = validSev
                              StartTime = startTime
                              EndTime = endTime
                              Limit = min 10000 limit
                              Skip = skip }

                        let! result = queryService.QueryTelemetry query
                        return Results.Ok result
                    | _ ->
                        let errors =
                            [ match sevRes with Error e -> yield e | Ok _ -> ()
                              match limitRes with Error e -> yield e | Ok _ -> ()
                              match skipRes with Error e -> yield e | Ok _ -> ()
                              match startRes with Error e -> yield e | Ok _ -> ()
                              match endRes with Error e -> yield e | Ok _ -> () ]

                        return Results.BadRequest {| errors = errors |}
            })
    )
    |> ignore

    app.MapGet(
        "/api/traceability/dossier/{correlationId}",
        Func<string, HttpContext, System.Threading.Tasks.Task<IResult>>(fun correlationId ctx ->
            task {
                let queryService = ctx.RequestServices.GetService<TraceabilityQueryService>()

                if isNull(box queryService) then
                    return Results.StatusCode(503)
                else
                    match! queryService.GetTraceDossier correlationId with
                    | Some dossier -> return Results.Ok dossier
                    | None ->
                        return
                            Results.NotFound
                                {| message = $"No trace dossier found for CorrelationId: {correlationId}" |}
            })
    )
    |> ignore

    app.MapGet(
        "/api/traceability/dossier/{correlationId}/high-fidelity",
        Func<string, HttpContext, System.Threading.Tasks.Task<IResult>>(fun correlationId ctx ->
            task {
                let queryService = ctx.RequestServices.GetService<TraceabilityQueryService>()

                if isNull(box queryService) then
                    return Results.StatusCode(503)
                else
                    match! queryService.GetHighFidelityTraceDossier correlationId with
                    | Some dossier -> return Results.Ok dossier
                    | None ->
                        return
                            Results.NotFound
                                {| message = $"No high-fidelity trace dossier found for CorrelationId: {correlationId}" |}
            })
    )
    |> ignore

    app.MapGet(
        "/api/traceability/transitions",
        Func<HttpContext, System.Threading.Tasks.Task<IResult>>(fun ctx ->
            task {
                let queryService = ctx.RequestServices.GetService<TraceabilityQueryService>()

                if isNull(box queryService) then
                    return Results.StatusCode(503)
                else
                    let! transitions = queryService.GetRecentTransitions()
                    return Results.Ok transitions
            })
    )
    |> ignore

    app
