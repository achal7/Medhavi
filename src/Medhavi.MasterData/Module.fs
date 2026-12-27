/// Opaque Bounded-Context Hosting Boundary for Medhavi.MasterData (Domain Code M, O2 ratified).
/// Thin shell delegating validation, materiality, event-sourcing, and outbox publication to Snapshot/*.
module Medhavi.MasterData.Module

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Foundation.Contracts
open Medhavi.MasterData.Snapshot

let private moduleName = "MasterData"

type MasterDataConfig = { CatalogDocumentKey: string }

let bootstrap
    (config: MasterDataConfig)
    (platform: PlatformEnvironment)
    (ct: CancellationToken)
    : TaskResult<HostedModule<MasterDataModuleApi>, StartupError> =
    taskResult {
        if String.IsNullOrWhiteSpace config.CatalogDocumentKey then
            return! TaskResult.fail(StartupError.InvalidConfiguration(moduleName, "CatalogDocumentKey cannot be empty."))
        else
            let dataSource = Capabilities.createReadOnlyDocSource platform.ReadOnlyDocs config.CatalogDocumentKey

            let! rawJson =
                dataSource.Load ct
                |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure(moduleName, pf))
                |> TaskResult.requireSome(
                    StartupError.InvalidReferenceData(
                        moduleName,
                        [
                            $"Required reference document '{config.CatalogDocumentKey}' was not found ({Medhavi.MasterData.ArsIdentifiers.Rules.requiredSourceAvailable.Id})."
                        ]
                    )
                )

            let! (prepared: Workflows.PreparedCatalog) =
                Workflows.prepareCatalog moduleName config.CatalogDocumentKey rawJson platform ct

            return
                {
                    Name = moduleName
                    Api = Capabilities.createApi prepared.ReadView
                    Start = fun startCt -> Workflows.publishSnapshot moduleName platform prepared startCt
                    Health = Capabilities.createHealth moduleName platform.Clock prepared.Summary
                    Stop = fun _ -> Task.FromResult()
                }
    }
