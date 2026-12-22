module Medhavi.Nexus.Program

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Radzen
open Bolero.Server
open Medhavi.Client
open Medhavi.Foundation.Observation
open Medhavi.Infrastructure.Observation
open Medhavi.Nexus.Configuration
open Medhavi.Nexus.Composition
open Medhavi.Nexus.Services
open Medhavi.Nexus.Api

let private runAsync (args: string array) : Task<int> =
    task {
        let builder = WebApplication.CreateBuilder(args)

        match loadClientConfiguration builder.Environment.EnvironmentName builder.Configuration,
              NexusConfig.load builder.Configuration with
        | Error clientErrs, _ ->
            eprintfn $"[Medhavi.Nexus] Application configuration is invalid: %A{clientErrs}"
            return 1
        | _, Error hostErrs ->
            eprintfn $"[Medhavi.Nexus] Host configuration validation failed: {NexusConfig.formatFailures hostErrs}"
            return 1
        | Ok applicationConfiguration, Ok nexusConfig ->
            builder.WebHost.UseStaticWebAssets() |> ignore

            let logMinLevel =
                match nexusConfig.Logging.MinimumLevel.ToLowerInvariant() with
                | "trace" -> LogLevel.Trace
                | "debug" -> LogLevel.Debug
                | "warning" -> LogLevel.Warning
                | "error"
                | "errors" -> LogLevel.Error
                | "critical" -> LogLevel.Critical
                | _ -> LogLevel.Information

            builder.Logging.ClearProviders() |> ignore
            builder.Logging.SetMinimumLevel(logMinLevel) |> ignore

            if nexusConfig.Logging.ConsoleEnabled then
                builder.Logging.AddConsole() |> ignore

            let fileLoggerOptions: FileLoggerOptions =
                { FilePathPattern = nexusConfig.Logging.FilePath
                  MinimumLevel = logMinLevel
                  BatchSize = nexusConfig.Logging.MailboxBatchSize
                  FlushIntervalMs = nexusConfig.Logging.MailboxTimeoutMs }

            let fileLoggerProvider, fileLoggerSink = FileLogger.createProvider fileLoggerOptions

            if nexusConfig.Logging.FileEnabled then
                builder.Logging.AddProvider(fileLoggerProvider) |> ignore
                printfn $"[Medhavi.Nexus] File logging active -> {nexusConfig.Logging.FilePath}"

            builder.Services.AddSingleton<FileLoggerSink>(fileLoggerSink) |> ignore
            builder.Services.AddSingleton<NexusConfig>(nexusConfig) |> ignore

            let telemetrySeverity =
                match nexusConfig.Telemetry.MinimumSeverity.ToLowerInvariant() with
                | "trace" -> TelemetrySeverity.Trace
                | "debug" -> TelemetrySeverity.Debug
                | "warning" -> TelemetrySeverity.Warning
                | "errors"
                | "error" -> TelemetrySeverity.Errors
                | "critical" -> TelemetrySeverity.Critical
                | _ -> TelemetrySeverity.Information

            let telemetryOptions: TelemetrySinkOptions =
                { ConsoleEnabled = nexusConfig.Telemetry.ConsoleEnabled
                  FileEnabled = nexusConfig.Telemetry.FileEnabled
                  FilePathPattern = nexusConfig.Telemetry.FilePath
                  MinimumSeverity = telemetrySeverity
                  BatchSize = nexusConfig.Telemetry.BatchSize
                  FlushIntervalMs = nexusConfig.Telemetry.FlushIntervalMs }

            let telemetrySink = TelemetrySink.create telemetryOptions
            let queryOps = ObservationQueryService.create 25000
            let traceabilityQueryService = TraceabilityQueryAdapter.toTraceabilityQueryService queryOps

            let logDir =
                let dir = Path.GetDirectoryName(nexusConfig.Telemetry.FilePath)
                if String.IsNullOrWhiteSpace dir then "logs" else dir

            if Directory.Exists logDir then
                let logFiles = Directory.GetFiles(logDir, "telemetry-*.jsonl") |> Array.sort

                for f in logFiles do
                    let count = queryOps.HydrateFromFile f
                    printfn $"[Medhavi.Nexus] Hydrated %d{count} telemetry events from %s{Path.GetFileName f}"

            let dispatchTelemetry (evt: TelemetryEvent) =
                queryOps.Record(evt)
                telemetrySink.Publish(evt)

            builder.Services.AddSingleton<TelemetrySink>(telemetrySink) |> ignore
            builder.Services.AddSingleton<ObservationQueryOps>(queryOps) |> ignore
            builder.Services.AddSingleton<Medhavi.Contracts.Traceability.TraceabilityQueryService>(traceabilityQueryService) |> ignore

            use domainLoggerFactory =
                LoggerFactory.Create(fun logging ->
                    logging.SetMinimumLevel(logMinLevel) |> ignore

                    if nexusConfig.Logging.ConsoleEnabled then
                        logging.AddConsole() |> ignore

                    if nexusConfig.Logging.FileEnabled then
                        logging.AddProvider(fileLoggerProvider) |> ignore)

            let domainLogger = domainLoggerFactory.CreateLogger("Medhavi.Domain")
            let knowledgeProvider = ObservationComposition.createProductionProvider domainLogger dispatchTelemetry
            let publishKnowledge = ObservationComposition.toSinglePublisher knowledgeProvider

            builder.WebHost.UseUrls($"http://0.0.0.0:{nexusConfig.Server.Port}") |> ignore

            builder.Services.AddRazorComponents().AddInteractiveServerComponents() |> ignore
            builder.Services.AddBoleroComponents() |> ignore
            builder.Services.AddRadzenComponents() |> ignore
            builder.Services.AddScoped<ThemeService>() |> ignore
            builder.Services.AddScoped<DialogService>() |> ignore
            builder.Services.AddScoped<NotificationService>() |> ignore
            builder.Services.AddScoped<TooltipService>() |> ignore
            builder.Services.AddScoped<ContextMenuService>() |> ignore

            match! ComposeHost.composeAll nexusConfig domainLogger publishKnowledge dispatchTelemetry CancellationToken.None with
            | Error err ->
                eprintfn $"[Medhavi.Nexus] Failed to start hosted bounded contexts: {err.Message}"
                telemetrySink.Flush()
                telemetrySink.Shutdown()
                fileLoggerSink.Flush()
                fileLoggerSink.Close()
                return 1
            | Ok host ->
                try
                    builder.Services.AddSingleton<ComposeHost.NexusHost>(host) |> ignore
                    ComposeClient.addApplicationServices applicationConfiguration host traceabilityQueryService builder.Services |> ignore

                    let app = builder.Build()

                    if nexusConfig.Seed.Enabled then
                        do! DemoSeeder.seed host app.Lifetime.ApplicationStopping

                    if app.Environment.IsDevelopment() then
                        app.UseDeveloperExceptionPage() |> ignore

                    app.UseAntiforgery() |> ignore
                    app.MapStaticAssets() |> ignore
                    app.MapGet("/error", Func<string>(fun () -> "The application could not complete the request.")) |> ignore
                    HealthEndpoints.mapHealthEndpoints app |> ignore
                    TraceabilityEndpoints.mapTraceabilityEndpoints app |> ignore

                    app
                        .MapRazorComponents<UI.Index>()
                        .AddInteractiveServerRenderMode()
                        .AddAdditionalAssemblies(typeof<Application>.Assembly)
                    |> ignore

                    printfn "========================================================="
                    printfn "  Medhavi APS Server Starting"
                    printfn "  Port:        %d" nexusConfig.Server.Port
                    printfn "  Theme:       %s" nexusConfig.Radzen.Theme
                    printfn "  Seed:        %b" nexusConfig.Seed.Enabled
                    printfn "  Dashboard:   http://localhost:%d" nexusConfig.Server.Port
                    printfn "  Health:      http://localhost:%d/health" nexusConfig.Server.Port
                    printfn "========================================================="

                    do! app.RunAsync()
                    return 0
                finally
                    try
                        host.Stop CancellationToken.None |> fun t -> t.GetAwaiter().GetResult()
                        telemetrySink.Flush()
                        telemetrySink.Shutdown()
                        fileLoggerSink.Flush()
                        fileLoggerSink.Close()
                        printfn "[Medhavi.Nexus] Observability sinks flushed and NexusHost stopped cleanly."
                    with ex ->
                        eprintfn $"[Medhavi.Nexus] Error during shutdown: %s{ex.Message}"
    }

[<EntryPoint>]
let main args =
    (runAsync args).GetAwaiter().GetResult()
