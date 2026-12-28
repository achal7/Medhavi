namespace Medhavi.SharedKernel.BusinessNotifications

open System
open Medhavi.SemanticModel

/// Internal mirror payload for EV-C-001 (Picture Version Composed) used within CA-C-019 workflow.
type PictureVersionComposedNotification =
    { PlanningScopeId: string
      VersionNumber: int
      CompositionTriggerTime: DateTimeOffset }

/// Material change summary for Enterprise Picture publication (BN-C-001).
type MaterialChangeSummary =
    { DemandChanged: bool
      SupplyChanged: bool
      InventoryChanged: bool
      ChangeDetails: Map<string, string> }

/// BN-C-001 v2: Enterprise Picture Published Notification (CA-C-019, references EV-C-002).
type EnterprisePicturePublishedNotification =
    { PlanningScopeId: PlanningScopeId
      Version: int
      SupersededVersion: int option
      PublicationTime: Timestamp
      ContentFingerprint: string
      MaterialChangeSummary: MaterialChangeSummary
      PeriodicRefreshFlag: bool
      DemandReferences: DemandId list
      SupplyReferences: SupplyId list
      InventoryReferences: InventoryId list }

/// BN-C-002: Enterprise Exception Active Notification (CA-C-020, references EV-C-003 or EV-C-004).
type EnterpriseExceptionActiveNotification =
    { ExceptionId: ExceptionId
      ConstraintReference: string
      Classification: VocabularyEntryId
      AffectedScopeType: VocabularyEntryId
      AffectedScopeIdentifier: string
      Severity: VocabularyEntryId option
      RegistrationTime: Timestamp }

/// BN-C-003: Enterprise Exception Resolved Notification (CA-C-020, references EV-C-005).
type EnterpriseExceptionResolvedNotification =
    { ExceptionId: ExceptionId
      ResolutionTime: Timestamp
      ResolutionEvidence: string }

/// BN-C-004: Item Transition Recognized Notification (CA-C-021).
type ItemTransitionRecognizedNotification =
    { TransitionId: string
      SupersededItem: string
      SupersedingItem: string
      TransitionType: string
      EffectiveDate: DateTimeOffset
      EndDate: DateTimeOffset option }

/// BN-C-005: Item Transition Suspended Notification (CA-C-021).
type ItemTransitionSuspendedNotification =
    { TransitionId: string
      SupersededItem: string
      SupersedingItem: string
      SuspensionTime: DateTimeOffset }

/// BN-C-006: Item Transition Reinstated Notification (CA-C-021).
type ItemTransitionReinstatedNotification =
    { TransitionId: string
      SupersededItem: string
      SupersedingItem: string
      ReinstatementTime: DateTimeOffset }

/// BN-C-007: Item Transition Retired Notification (CA-C-021).
type ItemTransitionRetiredNotification =
    { TransitionId: string
      SupersededItem: string
      SupersedingItem: string
      RetirementTime: DateTimeOffset }

/// ARS §14 contract registry for Core-owned Business Notifications.
module CoreNotificationContracts =
    let enterprisePicturePublished: NotificationContract =
        { NotificationId = "BN-C-001"
          ReferencedEventIds = [ "EV-C-002" ]
          OwnerCapabilityId = "CA-C-019"
          SchemaVersion = 2
          Delivery = AtLeastOnce
          Ordering = PerScope
          Timeliness = NearRealTime }

    let enterpriseExceptionActive: NotificationContract =
        { NotificationId = "BN-C-002"
          ReferencedEventIds = [ "EV-C-003"; "EV-C-004" ]
          OwnerCapabilityId = "CA-C-020"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let enterpriseExceptionResolved: NotificationContract =
        { NotificationId = "BN-C-003"
          ReferencedEventIds = [ "EV-C-005" ]
          OwnerCapabilityId = "CA-C-020"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    /// NOTE: EV-C-006..EV-C-009 match Medhavi.Core/ArsIdentifiers.fs:155-163;
    /// Documents/4_Core Domain Specification.md:744,770 labels EV-C-006=Registered, EV-C-007=Activated (spec reconciliation logged).
    let itemTransitionRecognized: NotificationContract =
        { NotificationId = "BN-C-004"
          ReferencedEventIds = [ "EV-C-006" ]
          OwnerCapabilityId = "CA-C-021"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let itemTransitionSuspended: NotificationContract =
        { NotificationId = "BN-C-005"
          ReferencedEventIds = [ "EV-C-007" ]
          OwnerCapabilityId = "CA-C-021"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let itemTransitionReinstated: NotificationContract =
        { NotificationId = "BN-C-006"
          ReferencedEventIds = [ "EV-C-008" ]
          OwnerCapabilityId = "CA-C-021"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let itemTransitionRetired: NotificationContract =
        { NotificationId = "BN-C-007"
          ReferencedEventIds = [ "EV-C-009" ]
          OwnerCapabilityId = "CA-C-021"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }
