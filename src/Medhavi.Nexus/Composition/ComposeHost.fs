/// Thin host-level composition root for Medhavi.Nexus.
/// Enforces strict 3-phase lifecycle:
///   Phase 1: bootstrap (hydrate state, zero event emission)
///   Phase 2: Start consumers before publishers emit (Promise -> Supply -> Demand -> Core)
///   Phase 3: Reverse-order graceful Stop (Core -> Demand -> Supply -> Promise -> Platform)
module Medhavi.Nexus.Composition.ComposeHost

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Observation
open Medhavi.Infrastructure
open Medhavi.Infrastructure.Retry
open Medhavi.Nexus.Configuration

type NexusHost =
    {
        Platform: PlatformComposition.PlatformHost
        DataRoot: string
        MasterData: HostedModule<MasterDataModuleApi>
        Core: HostedModule<CoreModuleApi>
        Demand: HostedModule<DemandModuleApi>
        Supply: HostedModule<SupplyModuleApi>
        Promise: HostedModule<PromiseModuleApi>
        Health: unit -> Task<ComponentHealth list>
        Stop: CancellationToken -> Task<unit>
    }

let private resolveRootPath (configured: string) : string =
    if Path.IsPathRooted configured then
        configured
    else
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configured))

let private startModulesInOrder
    (ordered: (string * (CancellationToken -> TaskResult<unit, StartupError>) * (CancellationToken -> Task<unit>)) list)
    (ct: CancellationToken)
    : TaskResult<unit, StartupError> =
    let rec loop (startedStops: (CancellationToken -> Task<unit>) list) remaining =
        task {
            match remaining with
            | [] -> return Ok()
            | (_name, startFn, stopFn) :: rest ->
                match! startFn ct with
                | Ok() -> return! loop (stopFn :: startedStops) rest
                | Error err ->
                    for stopStarted in startedStops do
                        do! stopStarted ct

                    return Error err
        }

    loop [] ordered

let composeAll
    (config: NexusConfig)
    (logger: ILogger)
    (knowledge: KnowledgeRepresentation)
    (telemetry: TelemetryEvent -> unit)
    (ct: CancellationToken)
    : TaskResult<NexusHost, StartupError> =
    taskResult {
        let dataRoot = resolveRootPath config.Platform.DataRoot
        let policyRoot = resolveRootPath config.Platform.PolicyStorageRoot

        let retryCfg: RetryConfig =
            {
                MaxAttempts = config.Platform.RetryMaxAttempts
                BaseDelayMs = config.Platform.RetryBaseDelayMs
                MaxDelayMs = config.Platform.RetryMaxDelayMs
                BackoffMultiplier = config.Platform.RetryBackoffMultiplier
            }

        let platformCfg: PlatformComposition.PlatformConfig =
            {
                DataRoot = dataRoot
                PolicyStorageRoot = policyRoot
                DeadLetterMaxEntries = config.Platform.DeadLetterMaxEntries
                RetryConfig = retryCfg
            }

        let platform =
            PlatformComposition.buildInMemoryPlatform platformCfg logger knowledge telemetry (fun () ->
                DateTimeOffset.UtcNow)

        // Phase 1: bootstrap each opaque bounded context (no cross-BC event emission yet).
        let masterDataCfg: Medhavi.MasterData.Module.MasterDataConfig =
            {
                CatalogDocumentKey = "ReferenceCatalog.json"
            }

        let coreCfg: Medhavi.Core.Module.CoreConfig =
            {
                DefaultPlanningScopeId = config.Modules.Core.DefaultPlanningScopeId
            }

        let demandCfg: Medhavi.Demand.Module.DemandConfig =
            {
                DefaultPlanningScopeId = config.Modules.Demand.DefaultPlanningScopeId
                DefaultLocationId = config.Modules.Demand.DefaultLocationId
                DefaultItemId = config.Modules.Demand.DefaultItemId
            }

        let supplyCfg: Medhavi.Supply.Module.SupplyConfig =
            {
                DefaultPlanningScopeId = config.Modules.Supply.DefaultPlanningScopeId
                DefaultHorizonId = config.Modules.Supply.DefaultHorizonId
                DefaultPeriodId = config.Modules.Supply.DefaultPeriodId
                DefaultLocationId = config.Modules.Supply.DefaultLocationId
                DefaultResourceId = config.Modules.Supply.DefaultResourceId
                DefaultSupplierId = config.Modules.Supply.DefaultSupplierId
                DefaultItemId = config.Modules.Supply.DefaultItemId
                DefaultProcurementReqId = config.Modules.Supply.DefaultProcurementReqId
                DefaultProcurementPlanId = config.Modules.Supply.DefaultProcurementPlanId
                DefaultCycleId = config.Modules.Supply.DefaultCycleId
                DefaultPublicationAuthority = config.Modules.Supply.DefaultPublicationAuthority
            }

        let promiseCfg: Medhavi.Promise.Module.PromiseConfig =
            {
                DefaultPlanningScopeId = config.Modules.Promise.DefaultPlanningScopeId
            }

        let! (masterDataMod: HostedModule<MasterDataModuleApi>) =
            Medhavi.MasterData.Module.bootstrap masterDataCfg platform.Deps

        let! (coreMod: HostedModule<CoreModuleApi>) =
            task {
                match! Medhavi.Core.Module.bootstrap coreCfg platform.Deps with
                | Ok m -> return Ok m
                | Error e ->
                    do! masterDataMod.Stop ct
                    do! platform.Stop ct
                    return Error e
            }

        let! (demandMod: HostedModule<DemandModuleApi>) =
            task {
                match! Medhavi.Demand.Module.bootstrap demandCfg platform.Deps with
                | Ok m -> return Ok m
                | Error e ->
                    do! coreMod.Stop ct
                    do! masterDataMod.Stop ct
                    do! platform.Stop ct
                    return Error e
            }

        let! (supplyMod: HostedModule<SupplyModuleApi>) =
            task {
                match! Medhavi.Supply.Module.bootstrap supplyCfg platform.Deps with
                | Ok m -> return Ok m
                | Error e ->
                    do! demandMod.Stop ct
                    do! coreMod.Stop ct
                    do! masterDataMod.Stop ct
                    do! platform.Stop ct
                    return Error e
            }

        let! (promiseMod: HostedModule<PromiseModuleApi>) =
            task {
                match! Medhavi.Promise.Module.bootstrap promiseCfg platform.Deps with
                | Ok m -> return Ok m
                | Error e ->
                    do! supplyMod.Stop ct
                    do! demandMod.Stop ct
                    do! coreMod.Stop ct
                    do! masterDataMod.Stop ct
                    do! platform.Stop ct
                    return Error e
            }

        // Phase 2: Start downstream consumers before upstream publishers emit (MasterData emits BN-M-001 last).
        let! (()) =
            task {
                let ordered =
                    [
                        (promiseMod.Name, promiseMod.Start, promiseMod.Stop)
                        (supplyMod.Name, supplyMod.Start, supplyMod.Stop)
                        (demandMod.Name, demandMod.Start, demandMod.Stop)
                        (coreMod.Name, coreMod.Start, coreMod.Stop)
                        (masterDataMod.Name, masterDataMod.Start, masterDataMod.Stop)
                    ]

                match! startModulesInOrder ordered ct with
                | Ok() -> return Ok()
                | Error e ->
                    do! platform.Stop ct
                    return Error e
            }

        let health () : Task<ComponentHealth list> =
            task {
                let! results =
                    [|
                        masterDataMod.Health()
                        coreMod.Health()
                        demandMod.Health()
                        supplyMod.Health()
                        promiseMod.Health()
                    |]
                    |> Task.WhenAll

                return results |> Array.toList
            }

        let stop (stopCt: CancellationToken) : Task<unit> =
            task {
                do! coreMod.Stop stopCt
                do! demandMod.Stop stopCt
                do! supplyMod.Stop stopCt
                do! promiseMod.Stop stopCt
                do! masterDataMod.Stop stopCt
                do! platform.Stop stopCt
            }

        return
            {
                Platform = platform
                DataRoot = dataRoot
                MasterData = masterDataMod
                Core = coreMod
                Demand = demandMod
                Supply = supplyMod
                Promise = promiseMod
                Health = health
                Stop = stop
            }
    }
