namespace Medhavi.SharedKernel.BusinessNotifications

open Medhavi.SemanticModel

/// BN-I-010: Inventory Snapshot Published Notification (consumed by Core Enterprise Picture).
type InventorySnapshotPublishedNotification =
    { PlanningScopeId: PlanningScopeId
      Version: int
      PublicationTime: Timestamp
      MaterialChangeDetected: bool }

/// BN-I-022: Inventory Exception Evidence Notification (consumed by Core Exception Management).
type InventoryExceptionEvidenceNotification =
    { ExceptionId: ExceptionId
      ConstraintReference: string
      Classification: VocabularyEntryId
      AffectedScopeType: VocabularyEntryId
      AffectedScopeIdentifier: string
      EvidenceReference: string option
      Severity: VocabularyEntryId option
      EvidenceTime: Timestamp }

/// NOTE: NotificationContract metadata (owner capability / referenced EV-* IDs) is intentionally omitted
/// until an authoritative Inventory specification ratifies those identifiers (Rule 2.2 / Rule 2.5 — no invented IDs).
