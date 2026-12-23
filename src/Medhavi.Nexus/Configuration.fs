namespace Medhavi.Nexus.Configuration

open System
open System.Globalization
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Logging
open Medhavi.Common.Validation
open Medhavi.Foundation.Observation

/// Shared total configuration parsing primitives and structured failure reporting.
module ConfigParsing =

    type ConfigurationFailure =
        | MissingValue of Key: string
        | InvalidInteger of Key: string * Value: string
        | InvalidBoolean of Key: string * Value: string
        | InvalidFloat of Key: string * Value: string
        | InvalidValue of Key: string * Reason: string
        | DevelopmentAdapterForbidden

    let requiredString (config: IConfiguration) (key: string) : Validation<string, ConfigurationFailure> =
        match config[key] with
        | null -> Invalid [ MissingValue key ]
        | raw when String.IsNullOrWhiteSpace raw -> Invalid [ MissingValue key ]
        | raw -> Valid(raw.Trim())

    let parseInt (config: IConfiguration) (key: string) : Validation<int, ConfigurationFailure> =
        match requiredString config key with
        | Invalid errs -> Invalid errs
        | Valid raw ->
            match Int32.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture) with
            | true, parsed -> Valid parsed
            | false, _ -> Invalid [ InvalidInteger(key, raw) ]

    let parsePositiveInt (config: IConfiguration) (key: string) : Validation<int, ConfigurationFailure> =
        parseInt config key
        |> bindResult(fun v ->
            if v > 0 then
                Ok v
            else
                Error(InvalidValue(key, $"Value must be strictly positive (> 0), got {v}")))

    let parseBool (config: IConfiguration) (key: string) : Validation<bool, ConfigurationFailure> =
        match requiredString config key with
        | Invalid errs -> Invalid errs
        | Valid raw ->
            match Boolean.TryParse raw with
            | true, parsed -> Valid parsed
            | false, _ -> Invalid [ InvalidBoolean(key, raw) ]

    let parseFloat (config: IConfiguration) (key: string) : Validation<float, ConfigurationFailure> =
        match requiredString config key with
        | Invalid errs -> Invalid errs
        | Valid raw ->
            match Double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, parsed -> Valid parsed
            | false, _ -> Invalid [ InvalidFloat(key, raw) ]

    let parsePort (config: IConfiguration) (key: string) : Validation<int, ConfigurationFailure> =
        parseInt config key
        |> bindResult(fun port ->
            if port > 0 && port <= 65535 then
                Ok port
            else
                Error(InvalidValue(key, $"Port must be between 1 and 65535, got {port}")))

    let parseBackoffMultiplier (config: IConfiguration) (key: string) : Validation<float, ConfigurationFailure> =
        parseFloat config key
        |> bindResult(fun v ->
            if Double.IsFinite v && v >= 1.0 then
                Ok v
            else
                Error(InvalidValue(key, $"Value must be a finite number >= 1.0, got {v}")))

    let parseLogLevel (config: IConfiguration) (key: string) : Validation<LogLevel, ConfigurationFailure> =
        requiredString config key
        |> bindResult(fun raw ->
            match raw.ToLowerInvariant() with
            | "trace" -> Ok LogLevel.Trace
            | "debug" -> Ok LogLevel.Debug
            | "information" -> Ok LogLevel.Information
            | "warning" -> Ok LogLevel.Warning
            | "error" -> Ok LogLevel.Error
            | "critical" -> Ok LogLevel.Critical
            | "none" -> Ok LogLevel.None
            | other -> Error(InvalidValue(key, $"Unknown LogLevel '{other}'")))

    let parseTelemetrySeverity (config: IConfiguration) (key: string) : Validation<TelemetrySeverity, ConfigurationFailure> =
        requiredString config key
        |> bindResult(fun raw ->
            match raw.ToLowerInvariant() with
            | "trace" -> Ok TelemetrySeverity.Trace
            | "debug" -> Ok TelemetrySeverity.Debug
            | "information" -> Ok TelemetrySeverity.Information
            | "warning" -> Ok TelemetrySeverity.Warning
            | "error"
            | "errors" -> Ok TelemetrySeverity.Errors
            | "critical" -> Ok TelemetrySeverity.Critical
            | other -> Error(InvalidValue(key, $"Unknown TelemetrySeverity '{other}'")))

    let formatFailures (errors: ConfigurationFailure list) : string =
        errors
        |> List.map(function
            | MissingValue k -> $"Missing configuration key: '{k}'"
            | InvalidInteger(k, v) -> $"Invalid integer for '{k}': '{v}'"
            | InvalidBoolean(k, v) -> $"Invalid boolean for '{k}': '{v}'"
            | InvalidFloat(k, v) -> $"Invalid number for '{k}': '{v}'"
            | InvalidValue(k, r) -> $"Invalid value for '{k}': {r}"
            | DevelopmentAdapterForbidden -> "Development adapter forbidden in non-development environment")
        |> String.concat "; "

/// Host-side configuration bound directly to opaque bounded-context hosting configs.
module HostConfig =
    open ConfigParsing

    type RadzenConfig = { Theme: string }

    type ServerConfig = { Port: int }

    type LoggingConfig =
        { ConsoleEnabled: bool
          FileEnabled: bool
          FilePath: string
          MinimumLevel: LogLevel
          BatchSize: int
          FlushIntervalMs: int }

    type TelemetryConfig =
        { ConsoleEnabled: bool
          FileEnabled: bool
          FilePath: string
          MinimumSeverity: TelemetrySeverity
          BatchSize: int
          FlushIntervalMs: int }

    type PlatformHostConfig =
        { DataRoot: string
          PolicyStorageRoot: string
          DeadLetterMaxEntries: int
          RetryMaxAttempts: int
          RetryBaseDelayMs: int
          RetryMaxDelayMs: int
          RetryBackoffMultiplier: float }

    type SeedConfig = { Enabled: bool }

    type ModuleDefaultsConfig =
        { MasterData: Medhavi.MasterData.Module.MasterDataConfig
          Core: Medhavi.Core.Module.CoreConfig
          Demand: Medhavi.Demand.Module.DemandConfig
          Supply: Medhavi.Supply.Module.SupplyConfig
          Promise: Medhavi.Promise.Module.PromiseConfig }

    type NexusConfig =
        { Server: ServerConfig
          Radzen: RadzenConfig
          Logging: LoggingConfig
          Telemetry: TelemetryConfig
          Platform: PlatformHostConfig
          Seed: SeedConfig
          Modules: ModuleDefaultsConfig }

    let private serverValidation (config: IConfiguration) : Validation<ServerConfig, ConfigurationFailure> =
        (fun port -> { Port = port }) <!> parsePort config "Server:Port"

    let private radzenValidation (config: IConfiguration) : Validation<RadzenConfig, ConfigurationFailure> =
        (fun theme -> { Theme = theme }) <!> requiredString config "Radzen:Theme"

    let private loggingValidation (config: IConfiguration) : Validation<LoggingConfig, ConfigurationFailure> =
        (fun consoleEnabled fileEnabled path level batchSize flushMs ->
            { ConsoleEnabled = consoleEnabled
              FileEnabled = fileEnabled
              FilePath = path
              MinimumLevel = level
              BatchSize = batchSize
              FlushIntervalMs = flushMs })
        <!> parseBool config "Logging:Console:Enabled"
        <*> parseBool config "Logging:File:Enabled"
        <*> requiredString config "Logging:File:Path"
        <*> parseLogLevel config "Logging:File:MinimumLevel"
        <*> parsePositiveInt config "Logging:File:BatchSize"
        <*> parsePositiveInt config "Logging:File:FlushIntervalMs"

    let private telemetryValidation (config: IConfiguration) : Validation<TelemetryConfig, ConfigurationFailure> =
        (fun consoleEnabled fileEnabled path severity batchSize flushMs ->
            { ConsoleEnabled = consoleEnabled
              FileEnabled = fileEnabled
              FilePath = path
              MinimumSeverity = severity
              BatchSize = batchSize
              FlushIntervalMs = flushMs })
        <!> parseBool config "Telemetry:Console:Enabled"
        <*> parseBool config "Telemetry:File:Enabled"
        <*> requiredString config "Telemetry:File:Path"
        <*> parseTelemetrySeverity config "Telemetry:MinimumSeverity"
        <*> parsePositiveInt config "Telemetry:BatchSize"
        <*> parsePositiveInt config "Telemetry:FlushIntervalMs"

    let private retryDelayPairValidation (config: IConfiguration) : Validation<int * int, ConfigurationFailure> =
        lift2
            (fun baseMs maxMs -> baseMs, maxMs)
            (parsePositiveInt config "Platform:RetryBaseDelayMs")
            (parsePositiveInt config "Platform:RetryMaxDelayMs")
        |> bindResult(fun (baseMs, maxMs) ->
            if baseMs <= maxMs then
                Ok(baseMs, maxMs)
            else
                Error(
                    InvalidValue(
                        "Platform:RetryBaseDelayMs",
                        $"Must be <= Platform:RetryMaxDelayMs ({maxMs}), got {baseMs}"
                    )
                ))

    let private platformValidation (config: IConfiguration) : Validation<PlatformHostConfig, ConfigurationFailure> =
        (fun dataRoot policyRoot dlqMax retryAttempts (retryBaseMs, retryMaxMs) retryBackoff ->
            { DataRoot = dataRoot
              PolicyStorageRoot = policyRoot
              DeadLetterMaxEntries = dlqMax
              RetryMaxAttempts = retryAttempts
              RetryBaseDelayMs = retryBaseMs
              RetryMaxDelayMs = retryMaxMs
              RetryBackoffMultiplier = retryBackoff })
        <!> requiredString config "Platform:DataRoot"
        <*> requiredString config "Platform:PolicyStorageRoot"
        <*> parsePositiveInt config "Platform:DeadLetterMaxEntries"
        <*> parsePositiveInt config "Platform:RetryMaxAttempts"
        <*> retryDelayPairValidation config
        <*> parseBackoffMultiplier config "Platform:RetryBackoffMultiplier"

    let private seedValidation (config: IConfiguration) : Validation<SeedConfig, ConfigurationFailure> =
        (fun enabled -> { Enabled = enabled }) <!> parseBool config "Seed:Enabled"

    let private modulesValidation (config: IConfiguration) : Validation<ModuleDefaultsConfig, ConfigurationFailure> =
        let masterDataV =
            (fun catalogKey ->
                ({ CatalogDocumentKey = catalogKey } : Medhavi.MasterData.Module.MasterDataConfig))
            <!> requiredString config "Modules:MasterData:CatalogDocumentKey"

        let coreV =
            (fun scope ->
                ({ DefaultPlanningScopeId = scope } : Medhavi.Core.Module.CoreConfig))
            <!> requiredString config "Modules:Core:DefaultPlanningScopeId"

        let demandV =
            (fun attrKey scope loc item ->
                ({ EntityBusinessAttributesDocumentKey = attrKey
                   DefaultPlanningScopeId = scope
                   DefaultLocationId = loc
                   DefaultItemId = item }
                : Medhavi.Demand.Module.DemandConfig))
            <!> requiredString config "Modules:Demand:EntityBusinessAttributesDocumentKey"
            <*> requiredString config "Modules:Demand:DefaultPlanningScopeId"
            <*> requiredString config "Modules:Demand:DefaultLocationId"
            <*> requiredString config "Modules:Demand:DefaultItemId"

        let supplyV =
            (fun opKey scope horizon period loc res sup item reqId planId cycleId auth ->
                ({ OperationalParametersDocumentKey = opKey
                   DefaultPlanningScopeId = scope
                   DefaultHorizonId = horizon
                   DefaultPeriodId = period
                   DefaultLocationId = loc
                   DefaultResourceId = res
                   DefaultSupplierId = sup
                   DefaultItemId = item
                   DefaultProcurementReqId = reqId
                   DefaultProcurementPlanId = planId
                   DefaultCycleId = cycleId
                   DefaultPublicationAuthority = auth }
                : Medhavi.Supply.Module.SupplyConfig))
            <!> requiredString config "Modules:Supply:OperationalParametersDocumentKey"
            <*> requiredString config "Modules:Supply:DefaultPlanningScopeId"
            <*> requiredString config "Modules:Supply:DefaultHorizonId"
            <*> requiredString config "Modules:Supply:DefaultPeriodId"
            <*> requiredString config "Modules:Supply:DefaultLocationId"
            <*> requiredString config "Modules:Supply:DefaultResourceId"
            <*> requiredString config "Modules:Supply:DefaultSupplierId"
            <*> requiredString config "Modules:Supply:DefaultItemId"
            <*> requiredString config "Modules:Supply:DefaultProcurementReqId"
            <*> requiredString config "Modules:Supply:DefaultProcurementPlanId"
            <*> requiredString config "Modules:Supply:DefaultCycleId"
            <*> requiredString config "Modules:Supply:DefaultPublicationAuthority"

        let promiseV =
            (fun opKey scope ->
                ({ OperationalParametersDocumentKey = opKey
                   DefaultPlanningScopeId = scope }
                : Medhavi.Promise.Module.PromiseConfig))
            <!> requiredString config "Modules:Promise:OperationalParametersDocumentKey"
            <*> requiredString config "Modules:Promise:DefaultPlanningScopeId"

        (fun md c d s p ->
            { MasterData = md
              Core = c
              Demand = d
              Supply = s
              Promise = p })
        <!> masterDataV
        <*> coreV
        <*> demandV
        <*> supplyV
        <*> promiseV

    let validation (config: IConfiguration) : Validation<NexusConfig, ConfigurationFailure> =
        (fun server radzen logging telemetry platform seed modules ->
            { Server = server
              Radzen = radzen
              Logging = logging
              Telemetry = telemetry
              Platform = platform
              Seed = seed
              Modules = modules })
        <!> serverValidation config
        <*> radzenValidation config
        <*> loggingValidation config
        <*> telemetryValidation config
        <*> platformValidation config
        <*> seedValidation config
        <*> modulesValidation config

    let load (configuration: IConfiguration) : Result<NexusConfig, ConfigurationFailure list> =
        validation configuration |> toResult

/// Client-side UI contract configuration bound from host IConfiguration.
module ClientConfig =
    open ConfigParsing

    let validation
        (environmentName: string)
        (configuration: IConfiguration)
        : Validation<Medhavi.Contracts.Client.ClientConfiguration, ConfigurationFailure> =
        let devEnabledV =
            parseBool configuration "Adapters:Development:Enabled"
            |> bindResult(fun enabled ->
                if enabled && not(String.Equals(environmentName, "Development", StringComparison.Ordinal)) then
                    Error DevelopmentAdapterForbidden
                else
                    Ok enabled)

        (fun name envLabel devEnabled maxRisk ->
            { Medhavi.Contracts.Client.ClientConfiguration.ProductName = name
              EnvironmentLabel = envLabel
              DevelopmentAdapterEnabled = devEnabled
              MaximumRiskRows = maxRisk })
        <!> requiredString configuration "Product:Name"
        <*> requiredString configuration "Product:EnvironmentLabel"
        <*> devEnabledV
        <*> parsePositiveInt configuration "Queries:MaximumRiskRows"

    let load
        (environmentName: string)
        (configuration: IConfiguration)
        : Result<Medhavi.Contracts.Client.ClientConfiguration, ConfigurationFailure list> =
        validation environmentName configuration |> toResult
