/// Aggregate Behaviors for MasterDataCatalogSnapshot (AB-M-003, AB-M-004).
/// Pure — emits Enterprise Events only (EV-M-003, EV-M-005); Business Notifications are emitted
/// exclusively by Workflows.fs after events commit via PublishAtomicOutbox.
module Medhavi.MasterData.Snapshot.Behaviors

open Medhavi.SemanticModel
open Medhavi.MasterData.Types
open Medhavi.MasterData.Snapshot.Model
open Medhavi.MasterData.Snapshot.Policies
open Medhavi.MasterData.Snapshot.Decisions

type PublishOutcome =
    | PublishedEvents of version: CatalogVersion * superseded: CatalogVersion option * events: SnapshotEvent list
    | NoMaterialChange of existingVersion: CatalogVersion

/// AB-M-003 / AB-M-004: Given a validated catalog + fingerprint and the current aggregate state,
/// evaluates DE-M-003 materiality and emits EV-M-003 + EV-M-005 when publication is warranted.
let decidePublish
    (policy: CatalogPublicationPolicy)
    (currentState: SnapshotState option)
    (catalog: ValidatedCatalog)
    (fingerprint: ContentFingerprint)
    (occurredAt: Timestamp)
    : PublishOutcome =
    match evaluatePublicationMateriality policy currentState fingerprint with
    | SkipNoMaterialChange existingVersion -> NoMaterialChange existingVersion
    | Publish(nextVersion, superseded) ->
        let counts = ValidatedCatalog.entityCounts catalog

        let validatedEvt =
            CatalogSnapshotValidated(nextVersion, fingerprint, counts, occurredAt)

        let publishedEvt =
            CatalogSnapshotPublished(nextVersion, superseded, fingerprint, occurredAt)

        PublishedEvents(nextVersion, superseded, [ validatedEvt; publishedEvt ])
