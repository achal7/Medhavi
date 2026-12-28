/// Boundary projections for MasterDataCatalogSnapshot (DTOs, BN-M-001, and persisted event DTOs).
module Medhavi.MasterData.Snapshot.Projections

open System
open Medhavi.Contracts
open Medhavi.Contracts.SemanticModel
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.MasterData
open Medhavi.MasterData.Types
open Medhavi.MasterData.Snapshot.Model

type CatalogReadView =
    {
        Summary: MasterDataCatalogSummaryDto
        Items: Medhavi.Contracts.SemanticModel.Item list
        BomEdges: MasterDataBomEdgeDto list
        Lanes: Medhavi.Contracts.SemanticModel.TransportationLane list
        DataSources: Map<string, ValidatedDataSource>
    }

let buildSummary
    (version: CatalogVersion)
    (fingerprint: ContentFingerprint)
    (counts: CatalogEntityCounts)
    (publishedAt: DateTimeOffset)
    : MasterDataCatalogSummaryDto =
    {
        // Release version is distinct from BN-M-001 wire SchemaVersion (3).
        CatalogVersion = CatalogVersion.value version
        ContentFingerprint = ContentFingerprint.value fingerprint
        UnitOfMeasureCount = counts.UnitOfMeasureCount
        ItemCount = counts.ItemCount
        BomEdgeCount = counts.BomEdgeCount
        LocationCount = counts.LocationCount
        CustomerCount = counts.CustomerCount
        ResourceCount = counts.ResourceCount
        SupplierCount = counts.SupplierCount
        LaneCount = counts.LaneCount
        NetworkCount = counts.NetworkCount
        PlanningScopeCount = counts.PlanningScopeCount
        DataSourceCount = counts.DataSourceCount
        PublishedAt = publishedAt
    }

let buildBomEdges (doc: MasterDataCatalog) : MasterDataBomEdgeDto list =
    doc.Boms
    |> List.collect(fun b ->
        b.Lines
        |> List.map(fun l ->
            {
                BomVersionId = b.Id
                LineId = l.LineId
                ParentItem = b.ParentItemId
                ComponentItem = l.ComponentItemId
                QuantityPerParent = l.QuantityPerParent
            }))

let buildReadView (summary: MasterDataCatalogSummaryDto) (validated: ValidatedCatalog) (doc: MasterDataCatalog) : CatalogReadView =
    {
        Summary = summary
        Items = doc.Items
        BomEdges = buildBomEdges doc
        Lanes = doc.TransportationLanes
        DataSources =
            (ValidatedCatalog.data validated).DataSources
            |> List.map(fun ds -> ds.SourceSystemId, ds)
            |> Map.ofList
    }

let toNotification
    (version: CatalogVersion)
    (fingerprint: ContentFingerprint)
    (publishedAt: Timestamp)
    (doc: MasterDataCatalog)
    : MasterDataCatalogPublishedNotification =
    {
        CatalogVersion = CatalogVersion.value version
        ContentFingerprint = ContentFingerprint.value fingerprint
        PublishedAt = publishedAt
        Catalog = doc
    }

/// JSON-serializable wire representation of SnapshotEvent using typed CatalogEntityCounts (no magic string keys).
type PersistedSnapshotEventDto =
    {
        EventKind: string
        Version: int
        SupersededVersion: int option
        Fingerprint: string
        EntityCounts: CatalogEntityCounts
        OccurredAt: DateTimeOffset
    }

let toPersistedDto (evt: SnapshotEvent) : Result<string * PersistedSnapshotEventDto, string> =
    match evt with
    | CatalogSnapshotValidated(version, fingerprint, counts, occurredAt) ->
        Ok(
            ArsIdentifiers.Events.catalogSnapshotValidated.Id,
            {
                EventKind = "Validated"
                Version = CatalogVersion.value version
                SupersededVersion = None
                Fingerprint = ContentFingerprint.value fingerprint
                EntityCounts = counts
                OccurredAt = Timestamp.value occurredAt
            }
        )
    | CatalogSnapshotPublished(version, superseded, fingerprint, occurredAt) ->
        Ok(
            ArsIdentifiers.Events.catalogSnapshotPublished.Id,
            {
                EventKind = "Published"
                Version = CatalogVersion.value version
                SupersededVersion = superseded |> Option.map CatalogVersion.value
                Fingerprint = ContentFingerprint.value fingerprint
                EntityCounts = CatalogEntityCounts.empty
                OccurredAt = Timestamp.value occurredAt
            }
        )
    | CatalogSnapshotRejected _ -> Error "CatalogSnapshotRejected (EV-M-004) is not persisted during startup."

let ofPersistedDto (dto: PersistedSnapshotEventDto) : Result<SnapshotEvent, string> =
    match CatalogVersion.create dto.Version, Timestamp.create dto.OccurredAt with
    | Error e, _ -> Error e
    | _, Error se -> Error $"%A{se}"
    | Ok version, Ok occurredAt ->
        let fp = ContentFingerprint.ofHex dto.Fingerprint

        match dto.EventKind with
        | "Validated" -> Ok(CatalogSnapshotValidated(version, fp, dto.EntityCounts, occurredAt))
        | "Published" ->
            match dto.SupersededVersion with
            | None -> Ok(CatalogSnapshotPublished(version, None, fp, occurredAt))
            | Some v ->
                CatalogVersion.create v
                |> Result.map(fun sup -> CatalogSnapshotPublished(version, Some sup, fp, occurredAt))
        | other -> Error $"Unrecognized persisted SnapshotEvent kind '{other}'."
