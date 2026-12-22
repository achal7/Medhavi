module Medhavi.Nexus.Api.HealthEndpoints

open System
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Routing
open Microsoft.Extensions.DependencyInjection
open Medhavi.Foundation.Observation
open Medhavi.Nexus.Composition.ComposeHost

let private formatStatus (status: HealthStatus) : string =
    match status with
    | Healthy -> "healthy"
    | Degraded reason -> $"degraded: {reason}"
    | Unhealthy reason -> $"unhealthy: {reason}"

let mapHealthEndpoints (app: IEndpointRouteBuilder) : IEndpointRouteBuilder =
    app.MapGet(
        "/health",
        Func<HttpContext, System.Threading.Tasks.Task<IResult>>(fun ctx ->
            task {
                let host = ctx.RequestServices.GetService<NexusHost>()

                if isNull(box host) then
                    return Results.StatusCode(503)
                else
                    let! components = host.Health()

                    let hasUnhealthy =
                        components
                        |> List.exists(fun c ->
                            match c.Status with
                            | Unhealthy _ -> true
                            | _ -> false)

                    let summary =
                        components
                        |> List.map(fun c ->
                            {| name = c.ComponentName
                               status = formatStatus c.Status
                               lastChecked = c.LastChecked |})

                    let overall =
                        if hasUnhealthy then "unhealthy"
                        elif components |> List.exists(fun c -> match c.Status with Degraded _ -> true | _ -> false) then "degraded"
                        else "healthy"

                    let payload =
                        {| status = overall
                           timestamp = DateTimeOffset.UtcNow
                           modules = summary |}

                    return
                        if hasUnhealthy then
                            Results.Json(payload, statusCode = 503)
                        else
                            Results.Ok payload
            })
    )
    |> ignore

    app.MapGet(
        "/ready",
        Func<HttpContext, System.Threading.Tasks.Task<IResult>>(fun ctx ->
            task {
                let host = ctx.RequestServices.GetService<NexusHost>()

                if isNull(box host) then
                    return Results.StatusCode(503)
                else
                    let! components = host.Health()

                    let allReady =
                        not(List.isEmpty components)
                        && components
                           |> List.forall(fun c ->
                               match c.Status with
                               | Healthy
                               | Degraded _ -> true
                               | Unhealthy _ -> false)

                    let payload =
                        {| status = if allReady then "ready" else "not_ready"
                           timestamp = DateTimeOffset.UtcNow
                           modules =
                            components
                            |> List.map(fun c ->
                                {| name = c.ComponentName
                                   status = formatStatus c.Status |}) |}

                    return
                        if allReady then
                            Results.Ok payload
                        else
                            Results.Json(payload, statusCode = 503)
            })
    )
    |> ignore

    app
