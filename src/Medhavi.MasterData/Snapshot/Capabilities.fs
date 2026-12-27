/// Boundary capability records, hoisted codecs, replaceable ReferenceDataSource port (BO-M-004),
/// and MasterDataModuleApi construction. Medhavi.Contracts is allowed here per Implementation Rules.md §1 / §3.9.
module Medhavi.MasterData.Snapshot.Capabilities

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.SemanticModel
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.MasterData
open Medhavi.MasterData.Snapshot.Projections

/// Replaceable V1 reference data source port (swappable to split files / Postgres / ERP per BO-M-004).
type ReferenceDataSource =
    {
        DocumentKey: string
        Load: CancellationToken -> TaskResult<string option, ApplicationError>
    }

let createReadOnlyDocSource (readOnlyDocs: ReadOnlyDocStoreOps) (documentKey: string) : ReferenceDataSource =
    {
        DocumentKey = documentKey
        Load = fun ct -> readOnlyDocs.ReadDocument documentKey ct
    }

/// Hoisted JSON codecs (allocated once instead of per bootstrap/start call).
let catalogCodec: Codec<MasterDataCatalog> = Medhavi.Foundation.Codec.json<MasterDataCatalog>

let notificationCodec: Codec<MasterDataCatalogPublishedNotification> =
    Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>

let snapshotEventCodec: Codec<PersistedSnapshotEventDto> =
    Medhavi.Foundation.Codec.json<PersistedSnapshotEventDto>

let createApi (view: CatalogReadView) : MasterDataModuleApi =
    {
        GetSummary = fun () -> Task.FromResult view.Summary
        GetItems = fun () -> Task.FromResult view.Items
        GetBomEdges = fun () -> Task.FromResult view.BomEdges
        GetLanes = fun () -> Task.FromResult view.Lanes
        GetSourceReliability =
            fun source ->
                match Lookups.trySourceReliability view.SourceReliabilities source with
                | Ok score -> Task.FromResult(Ok score)
                | Error _ -> Task.FromResult(Error(ApiError.notFound "DataSource" source))
    }

let createHealth (moduleName: string) (clock: unit -> DateTimeOffset) (summary: MasterDataCatalogSummaryDto) () : Task<ComponentHealth> =
    Task.FromResult(
        {
            ComponentName = moduleName
            Status = Healthy
            LastChecked = clock()
            ResponseTime = None
            Details =
                Map
                    [
                        "CatalogVersion", box summary.CatalogVersion
                        "Fingerprint", box summary.ContentFingerprint
                    ]
        }
    )
