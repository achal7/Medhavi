/// Owned aggregate state machine for MasterDataCatalogSnapshot (CA-M-003, EV-M-003..005).
module Medhavi.MasterData.Snapshot.Model

open Medhavi.SemanticModel
open Medhavi.MasterData.Types

/// Lightweight snapshot metadata persisted for DE-M-003 materiality and version lineage.
type SnapshotMetadata =
    {
        Version: CatalogVersion
        Fingerprint: ContentFingerprint
        EntityCounts: CatalogEntityCounts
        OccurredAt: Timestamp
        SupersededVersion: CatalogVersion option
    }

type SnapshotState =
    | Validated of metadata: SnapshotMetadata
    | Published of metadata: SnapshotMetadata
    | Superseded of metadata: SnapshotMetadata
    | Rejected of version: CatalogVersion * errors: CatalogValidationError list * rejectedAt: Timestamp

type SnapshotCommand = ValidateAndPublishCatalog of input: CatalogData * occurredAt: Timestamp

/// Enterprise Events owned by MasterDataCatalogSnapshot (EV-M-003, EV-M-004, EV-M-005).
type SnapshotEvent =
    | CatalogSnapshotValidated of
        version: CatalogVersion *
        fingerprint: ContentFingerprint *
        entityCounts: CatalogEntityCounts *
        occurredAt: Timestamp
    | CatalogSnapshotRejected of version: CatalogVersion * errors: CatalogValidationError list * occurredAt: Timestamp
    | CatalogSnapshotPublished of
        version: CatalogVersion *
        superseded: CatalogVersion option *
        fingerprint: ContentFingerprint *
        occurredAt: Timestamp

module SnapshotState =
    let tryLastPublished (state: SnapshotState option) : SnapshotMetadata option =
        match state with
        | Some(Published meta)
        | Some(Superseded meta) -> Some meta
        | _ -> None

    let nextVersion (state: SnapshotState option) : CatalogVersion =
        match state with
        | None -> CatalogVersion.first
        | Some(Validated meta)
        | Some(Published meta)
        | Some(Superseded meta) -> CatalogVersion.next meta.Version
        | Some(Rejected(ver, _, _)) -> CatalogVersion.next ver

/// Categorical F-Algebra evolver: Event -> State option -> State option (Layer E).
let evolve (evt: SnapshotEvent) (state: SnapshotState option) : SnapshotState option =
    match evt with
    | CatalogSnapshotValidated(version, fingerprint, counts, occurredAt) ->
        let prev =
            match state with
            | Some(Published meta) -> Some meta.Version
            | _ -> None

        Some(
            Validated
                {
                    Version = version
                    Fingerprint = fingerprint
                    EntityCounts = counts
                    OccurredAt = occurredAt
                    SupersededVersion = prev
                }
        )
    | CatalogSnapshotRejected(version, errors, occurredAt) -> Some(Rejected(version, errors, occurredAt))
    | CatalogSnapshotPublished(version, superseded, fingerprint, occurredAt) ->
        let counts =
            match state with
            | Some(Validated meta) when meta.Version = version -> meta.EntityCounts
            | Some(Published meta)
            | Some(Superseded meta) -> meta.EntityCounts
            | _ -> CatalogEntityCounts.empty

        Some(
            Published
                {
                    Version = version
                    Fingerprint = fingerprint
                    EntityCounts = counts
                    OccurredAt = occurredAt
                    SupersededVersion = superseded
                }
        )

let replay (events: SnapshotEvent list) : SnapshotState option = events |> List.fold (fun st evt -> evolve evt st) None
