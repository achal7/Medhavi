module Medhavi.Nexus.Configuration

open System
open Microsoft.Extensions.Configuration
open Medhavi.Common
open Medhavi.Common.Optics
open Medhavi.Common.Validation

type RadzenConfig = { Theme: string }

type ServerConfig = { Port: int; LogMinimumLevel: string }

type LoggingConfig =
    { ConsoleEnabled: bool
      FileEnabled: bool
      FilePath: string
      MinimumLevel: string
      UseMailboxLogger: bool
      MailboxBatchSize: int
      MailboxTimeoutMs: int }

type TelemetryConfig =
    { ConsoleEnabled: bool
      FileEnabled: bool
      FilePath: string
      MinimumSeverity: string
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

type CoreModuleConfig = { DefaultPlanningScopeId: string }

type DemandModuleConfig =
    { DefaultPlanningScopeId: string
      DefaultLocationId: string
      DefaultItemId: string }

type SupplyModuleConfig =
    { DefaultPlanningScopeId: string
      DefaultHorizonId: string
      DefaultPeriodId: string
      DefaultLocationId: string
      DefaultResourceId: string
      DefaultSupplierId: string
      DefaultItemId: string
      DefaultProcurementReqId: string
      DefaultProcurementPlanId: string
      DefaultCycleId: string
      DefaultPublicationAuthority: string }

type PromiseModuleConfig = { DefaultPlanningScopeId: string }

type ModuleDefaultsConfig =
    { Core: CoreModuleConfig
      Demand: DemandModuleConfig
      Supply: SupplyModuleConfig
      Promise: PromiseModuleConfig }

type NexusConfig =
    { Server: ServerConfig
      Radzen: RadzenConfig
      Logging: LoggingConfig
      Telemetry: TelemetryConfig
      Platform: PlatformHostConfig
      Seed: SeedConfig
      Modules: ModuleDefaultsConfig }

type ConfigurationFailure =
    | MissingValue of Key: string
    | InvalidInteger of Key: string * Value: string
    | InvalidValue of Key: string * Reason: string
    | DevelopmentAdapterForbidden

module ConfigLenses =
    let serverPortLens: Lens<ServerConfig, int> =
        lens (fun s -> s.Port) (fun v s -> { s with Port = v })

    let loggingFilePathLens: Lens<LoggingConfig, string> =
        lens (fun l -> l.FilePath) (fun v l -> { l with FilePath = v })

    let telemetryBatchSizeLens: Lens<TelemetryConfig, int> =
        lens (fun t -> t.BatchSize) (fun v t -> { t with BatchSize = v })

    let nexusLoggingLens: Lens<NexusConfig, LoggingConfig> =
        lens (fun n -> n.Logging) (fun v n -> { n with Logging = v })

    let nexusTelemetryLens: Lens<NexusConfig, TelemetryConfig> =
        lens (fun n -> n.Telemetry) (fun v n -> { n with Telemetry = v })

module NexusConfig =

    let private readString (config: IConfiguration) (primaryKey: string) (fallbackKey: string option) (defaultVal: string) : string =
        match config.GetValue<string>(primaryKey) with
        | null
        | "" ->
            match fallbackKey with
            | Some fb ->
                match config.GetValue<string>(fb) with
                | null
                | "" -> defaultVal
                | s -> s
            | None -> defaultVal
        | s -> s

    let private readBool (config: IConfiguration) (primaryKey: string) (fallbackKey: string option) (defaultVal: bool) : bool =
        match config.GetValue<Nullable<bool>>(primaryKey) with
        | v when v.HasValue -> v.Value
        | _ ->
            match fallbackKey with
            | Some fb ->
                match config.GetValue<Nullable<bool>>(fb) with
                | v when v.HasValue -> v.Value
                | _ -> defaultVal
            | None -> defaultVal

    let private readInt (config: IConfiguration) (primaryKey: string) (fallbackKey: string option) (defaultVal: int) : int =
        match config.GetValue<Nullable<int>>(primaryKey) with
        | v when v.HasValue -> v.Value
        | _ ->
            match fallbackKey with
            | Some fb ->
                match config.GetValue<Nullable<int>>(fb) with
                | v when v.HasValue -> v.Value
                | _ -> defaultVal
            | None -> defaultVal

    let private readFloat (config: IConfiguration) (primaryKey: string) (defaultVal: float) : float =
        match config.GetValue<Nullable<float>>(primaryKey) with
        | v when v.HasValue -> v.Value
        | _ -> defaultVal

    let private requiredString (config: IConfiguration) (key: string) : Validation<string, ConfigurationFailure> =
        match config[key] with
        | null -> Invalid [ MissingValue key ]
        | v when String.IsNullOrWhiteSpace v -> Invalid [ MissingValue key ]
        | v -> Valid(v.Trim())

    let private portValidation (port: int) : Validation<int, ConfigurationFailure> =
        if port > 0 && port <= 65535 then Valid port
        else Invalid [ InvalidValue("Server:Port", $"Port must be between 1 and 65535, got {port}") ]

    let private minLogLevelValidation (key: string) (level: string) : Validation<string, ConfigurationFailure> =
        match level.ToLowerInvariant() with
        | "trace"
        | "debug"
        | "information"
        | "warning"
        | "error"
        | "errors"
        | "critical"
        | "none" -> Valid level
        | other -> Invalid [ InvalidValue(key, $"Unknown level '{other}'") ]

    let private nonBlankPathValidation (key: string) (path: string) : Validation<string, ConfigurationFailure> =
        if String.IsNullOrWhiteSpace(path) then Invalid [ MissingValue key ]
        else Valid path

    let private positiveIntValidation (key: string) (v: int) : Validation<int, ConfigurationFailure> =
        if v > 0 then Valid v
        else Invalid [ InvalidValue(key, $"Value must be strictly positive (> 0), got {v}") ]

    let private positiveFloatValidation (key: string) (v: float) : Validation<float, ConfigurationFailure> =
        if v >= 1.0 then Valid v
        else Invalid [ InvalidValue(key, $"Value must be >= 1.0, got {v}") ]

    let private serverConfigValidation (config: IConfiguration) : Validation<ServerConfig, ConfigurationFailure> =
        let rawPort = readInt config "Server:Port" None 5000
        let rawLogLevel = readString config "Server:LogMinimumLevel" None "Information"
        lift2
            (fun p l -> { Port = p; LogMinimumLevel = l })
            (portValidation rawPort)
            (minLogLevelValidation "Server:LogMinimumLevel" rawLogLevel)

    let private radzenConfigValidation (config: IConfiguration) : Validation<RadzenConfig, ConfigurationFailure> =
        let theme = readString config "Radzen:Theme" None "Material"
        Valid { Theme = theme }

    let private loggingConfigValidation (config: IConfiguration) : Validation<LoggingConfig, ConfigurationFailure> =
        let consoleEnabled = readBool config "Logging:Console:Enabled" None true
        let fileEnabled = readBool config "Logging:File:Enabled" None true
        let rawPath = readString config "Logging:File:Path" (Some "Logging:FilePath") "logs/medhavi-nexus-{yyyyMMdd}.log"
        let rawMinLevel = readString config "Logging:File:MinimumLevel" (Some "Logging:LogLevel:Default") "Information"
        let useMailbox = readBool config "Logging:File:UseMailboxLogger" (Some "Logging:UseMailboxLogger") true
        let rawBatchSize = readInt config "Logging:File:BatchSize" (Some "Logging:MailboxBatchSize") 50
        let rawTimeoutMs = readInt config "Logging:File:FlushIntervalMs" (Some "Logging:MailboxTimeoutMs") 500

        lift5
            (fun p l b t c ->
                { ConsoleEnabled = c
                  FileEnabled = fileEnabled
                  FilePath = p
                  MinimumLevel = l
                  UseMailboxLogger = useMailbox
                  MailboxBatchSize = b
                  MailboxTimeoutMs = t })
            (nonBlankPathValidation "Logging:File:Path" rawPath)
            (minLogLevelValidation "Logging:File:MinimumLevel" rawMinLevel)
            (positiveIntValidation "Logging:File:BatchSize" rawBatchSize)
            (positiveIntValidation "Logging:File:FlushIntervalMs" rawTimeoutMs)
            (Valid consoleEnabled)

    let private telemetryConfigValidation (config: IConfiguration) : Validation<TelemetryConfig, ConfigurationFailure> =
        let consoleEnabled = readBool config "Telemetry:Console:Enabled" None true
        let fileEnabled = readBool config "Telemetry:File:Enabled" None true
        let rawPath = readString config "Telemetry:File:Path" None "logs/telemetry-{yyyyMMdd}.jsonl"
        let rawSeverity = readString config "Telemetry:MinimumSeverity" None "Information"
        let rawBatchSize = readInt config "Telemetry:BatchSize" None 25
        let rawFlushInterval = readInt config "Telemetry:FlushIntervalMs" None 500

        lift4
            (fun p s b f ->
                { ConsoleEnabled = consoleEnabled
                  FileEnabled = fileEnabled
                  FilePath = p
                  MinimumSeverity = s
                  BatchSize = b
                  FlushIntervalMs = f })
            (nonBlankPathValidation "Telemetry:File:Path" rawPath)
            (minLogLevelValidation "Telemetry:MinimumSeverity" rawSeverity)
            (positiveIntValidation "Telemetry:BatchSize" rawBatchSize)
            (positiveIntValidation "Telemetry:FlushIntervalMs" rawFlushInterval)

    let private platformConfigValidation (config: IConfiguration) : Validation<PlatformHostConfig, ConfigurationFailure> =
        let dataRoot = requiredString config "Platform:DataRoot"
        let policyRoot = requiredString config "Platform:PolicyStorageRoot"
        let dlqMax = readInt config "Platform:DeadLetterMaxEntries" None 10000
        let retryMaxAttempts = readInt config "Platform:RetryMaxAttempts" None 3
        let retryBaseMs = readInt config "Platform:RetryBaseDelayMs" None 100
        let retryMaxMs = readInt config "Platform:RetryMaxDelayMs" None 10000
        let retryBackoff = readFloat config "Platform:RetryBackoffMultiplier" 2.0

        (fun dr pr dlq ra rb rm bm ->
            { DataRoot = dr
              PolicyStorageRoot = pr
              DeadLetterMaxEntries = dlq
              RetryMaxAttempts = ra
              RetryBaseDelayMs = rb
              RetryMaxDelayMs = rm
              RetryBackoffMultiplier = bm })
        <!> dataRoot
        <*> policyRoot
        <*> positiveIntValidation "Platform:DeadLetterMaxEntries" dlqMax
        <*> positiveIntValidation "Platform:RetryMaxAttempts" retryMaxAttempts
        <*> positiveIntValidation "Platform:RetryBaseDelayMs" retryBaseMs
        <*> positiveIntValidation "Platform:RetryMaxDelayMs" retryMaxMs
        <*> positiveFloatValidation "Platform:RetryBackoffMultiplier" retryBackoff

    let private seedConfigValidation (config: IConfiguration) : Validation<SeedConfig, ConfigurationFailure> =
        Valid { Enabled = readBool config "Seed:Enabled" None false }

    let private modulesConfigValidation (config: IConfiguration) : Validation<ModuleDefaultsConfig, ConfigurationFailure> =
        let coreV =
            (fun scope -> { CoreModuleConfig.DefaultPlanningScopeId = scope })
            <!> requiredString config "Modules:Core:DefaultPlanningScopeId"

        let demandV =
            (fun scope loc item ->
                { DemandModuleConfig.DefaultPlanningScopeId = scope
                  DefaultLocationId = loc
                  DefaultItemId = item })
            <!> requiredString config "Modules:Demand:DefaultPlanningScopeId"
            <*> requiredString config "Modules:Demand:DefaultLocationId"
            <*> requiredString config "Modules:Demand:DefaultItemId"

        let supplyV =
            (fun scope horizon period loc res sup item reqId planId cycleId auth ->
                { SupplyModuleConfig.DefaultPlanningScopeId = scope
                  DefaultHorizonId = horizon
                  DefaultPeriodId = period
                  DefaultLocationId = loc
                  DefaultResourceId = res
                  DefaultSupplierId = sup
                  DefaultItemId = item
                  DefaultProcurementReqId = reqId
                  DefaultProcurementPlanId = planId
                  DefaultCycleId = cycleId
                  DefaultPublicationAuthority = auth })
            <!> requiredString config "Modules:Supply:DefaultPlanningScopeId"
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
            (fun scope -> { PromiseModuleConfig.DefaultPlanningScopeId = scope })
            <!> requiredString config "Modules:Promise:DefaultPlanningScopeId"

        lift4
            (fun c d s p -> { Core = c; Demand = d; Supply = s; Promise = p })
            coreV
            demandV
            supplyV
            promiseV

    let nexusConfigValidation (config: IConfiguration) : Validation<NexusConfig, ConfigurationFailure> =
        (fun s r l t p seed m ->
            { Server = s
              Radzen = r
              Logging = l
              Telemetry = t
              Platform = p
              Seed = seed
              Modules = m })
        <!> serverConfigValidation config
        <*> radzenConfigValidation config
        <*> loggingConfigValidation config
        <*> telemetryConfigValidation config
        <*> platformConfigValidation config
        <*> seedConfigValidation config
        <*> modulesConfigValidation config

    let formatFailures (errors: ConfigurationFailure list) : string =
        errors
        |> List.map (function
            | MissingValue k -> $"Missing configuration key: '{k}'"
            | InvalidInteger(k, v) -> $"Invalid integer for '{k}': '{v}'"
            | InvalidValue(k, r) -> $"Invalid value for '{k}': {r}"
            | DevelopmentAdapterForbidden -> "Development adapter forbidden in non-development environment")
        |> String.concat "; "

    let load (configuration: IConfiguration) : Result<NexusConfig, ConfigurationFailure list> =
        nexusConfigValidation configuration |> Validation.toResult

let clientConfigValidation
    (environmentName: string)
    (configuration: IConfiguration)
    : Validation<Medhavi.Contracts.Client.ClientConfiguration, ConfigurationFailure> =
    let requiredValidation key =
        match configuration[key] with
        | null
        | "" -> Invalid [ MissingValue key ]
        | value -> Valid value

    let integerValidation key =
        match requiredValidation key with
        | Invalid e -> Invalid e
        | Valid value ->
            match Int32.TryParse value with
            | true, parsed -> Valid parsed
            | false, _ -> Invalid [ InvalidInteger(key, value) ]

    let developmentEnabled = configuration.GetValue<bool>("Adapters:Development:Enabled")

    let devEnvValidation =
        if developmentEnabled && not (String.Equals(environmentName, "Development", StringComparison.Ordinal)) then
            Invalid [ DevelopmentAdapterForbidden ]
        else
            Valid developmentEnabled

    lift4
        (fun name envLabel devEnabled maxRisk ->
            { Medhavi.Contracts.Client.ClientConfiguration.ProductName = name
              EnvironmentLabel = envLabel
              DevelopmentAdapterEnabled = devEnabled
              MaximumRiskRows = maxRisk })
        (requiredValidation "Product:Name")
        (requiredValidation "Product:EnvironmentLabel")
        devEnvValidation
        (integerValidation "Queries:MaximumRiskRows")

let loadClientConfiguration
    (environmentName: string)
    (configuration: IConfiguration)
    : Result<Medhavi.Contracts.Client.ClientConfiguration, ConfigurationFailure list> =
    clientConfigValidation environmentName configuration
    |> Validation.toResult
