namespace Medhavi.SharedKernel.BusinessNotifications

open Medhavi.SemanticModel

/// BN-S-001: Supply Understanding Published Notification (CA-S-001, EV-S-004).
/// Aligned with Documents/4_Supply Intelligence Specification.md:1591,11638 and Medhavi.Supply/ArsIdentifiers.fs:1515-1516.
type SupplyUnderstandingPublishedNotification =
    { PlanningScopeId: PlanningScopeId
      Version: int
      EvidencePictureVersion: int
      PublicationTime: Timestamp
      MaterialChangeDetected: bool }

/// BN-S-101: Supply Exception Detection Evidence Notification (CA-S-011).
/// Aligned with Documents/4_Core Domain Specification.md line 1049 (distinct from BN-S-022 Inventory Health).
type SupplyExceptionEvidenceNotification =
    { ExceptionId: ExceptionId
      ConstraintReference: string
      Classification: VocabularyEntryId
      AffectedScopeType: VocabularyEntryId
      AffectedScopeIdentifier: string
      EvidenceReference: string option
      Severity: VocabularyEntryId option
      EvidenceTime: Timestamp }

/// ARS §14 contract registry for verified Supply-owned Business Notifications.
/// Aligned with Documents/4_Supply Intelligence Specification.md (BN-S-001 -> EV-S-004; BN-S-101 -> EV-S-101).
module SupplyNotificationContracts =
    let supplyUnderstandingPublished: NotificationContract =
        { NotificationId = "BN-S-001"
          ReferencedEventIds = [ "EV-S-004" ]
          OwnerCapabilityId = "CA-S-001"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let supplyExceptionDetectionEvidence: NotificationContract =
        { NotificationId = "BN-S-101"
          ReferencedEventIds = [ "EV-S-101" ]
          OwnerCapabilityId = "CA-S-011"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }
