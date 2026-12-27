/// Governed MasterData Decisions (DE-M-001, DE-M-002, DE-M-003).
/// Pure — NO Medhavi.Contracts references.
module Medhavi.MasterData.Snapshot.Decisions

open Medhavi.MasterData.Types
open Medhavi.MasterData.Snapshot.Model
open Medhavi.MasterData.Snapshot.Policies
open Medhavi.MasterData.Snapshot.Rules

type CatalogValidationDecision =
    | AcceptCatalog of catalog: ValidatedCatalog * fingerprint: ContentFingerprint * warnings: CatalogWarning list
    | RejectCatalog of errors: CatalogValidationError list

type LifecycleTransitionDecision =
    | PermitTransition
    | RejectTransition of reason: string

type MaterialityDecision =
    | Publish of version: CatalogVersion * superseded: CatalogVersion option
    | SkipNoMaterialChange of existingVersion: CatalogVersion

/// DE-M-001: Validate typed CatalogData and compute deterministic BA-M-001 fingerprint on accept.
let validateCatalogSnapshot (policy: CatalogValidationPolicy) (input: CatalogData) : CatalogValidationDecision =
    match validateCatalog policy input with
    | Ok output -> AcceptCatalog(output.Catalog, Algorithms.computeFingerprint output.Catalog, output.Warnings)
    | Error errs -> RejectCatalog errs

/// DE-M-002: Evaluates lifecycle transition for MasterDataCatalogSnapshot (§4.1).
let evaluateSnapshotTransition (current: SnapshotState option) (target: string) : LifecycleTransitionDecision =
    match current, target with
    | None, "Validated"
    | Some(Validated _), "Published"
    | Some(Published _), "Validated"
    | Some(Published _), "Superseded"
    | Some(Superseded _), "Validated"
    | Some(Rejected _), "Validated" -> PermitTransition
    | state, next -> RejectTransition $"Snapshot transition {state} -> {next} is not permitted (BR-M-006)."

/// DE-M-003: Determines whether a validated snapshot differs materially from the last published snapshot.
let evaluatePublicationMateriality
    (policy: CatalogPublicationPolicy)
    (currentState: SnapshotState option)
    (candidateFingerprint: ContentFingerprint)
    : MaterialityDecision =
    match SnapshotState.tryLastPublished currentState with
    | None -> Publish(CatalogVersion.first, None)
    | Some prev when policy.PublishOnMaterialFingerprintChange && prev.Fingerprint = candidateFingerprint ->
        SkipNoMaterialChange prev.Version
    | Some prev -> Publish(CatalogVersion.next prev.Version, Some prev.Version)
