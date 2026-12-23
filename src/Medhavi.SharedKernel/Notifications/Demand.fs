namespace Medhavi.SharedKernel.BusinessNotifications

open Medhavi.SemanticModel

/// BN-D-001: Demand Understanding Published Notification (CA-D-001, EV-D-004).
type DemandUnderstandingPublishedNotification =
    { PlanningScopeId: PlanningScopeId
      Version: int
      EvidencePictureVersion: int
      PublicationTime: Timestamp
      MaterialChangeDetected: bool }

/// BN-D-002: Demand Observation Quarantined Notification (CA-D-001, EV-D-002).
type DemandObservationQuarantinedNotification =
    { ObservationId: string
      Reason: string }

/// BN-D-003: Demand Observation Rejected Notification (CA-D-001, EV-D-002).
type DemandObservationRejectedNotification =
    { ObservationId: string
      Reason: string }

/// BN-D-005: Demand Observation Received Notification (CA-D-001, EV-D-001).
type DemandObservationReceivedNotification =
    { ObservationId: string
      Source: string }

/// BN-D-006: Demand Observation Accepted Notification (CA-D-001, EV-D-002).
type DemandObservationAcceptedNotification =
    { ObservationId: string
      Item: ItemId
      Location: LocationId
      Quantity: Quantity
      BusinessTime: Timestamp
      ObservationTime: Timestamp
      ObservationType: VocabularyEntryId
      SourceSystemProvenance: string
      Customer: CustomerId option
      Confidence: string option }

/// BN-D-010: Forecast Cycle Established Notification (CA-D-002, EV-D-010).
type ForecastCycleEstablishedNotification =
    { PublicationId: string
      PlanningScopeId: PlanningScopeId
      InitiationReason: string
      HorizonStart: Timestamp
      HorizonEnd: Timestamp }

/// BN-D-011 v2: Forecast Published Notification (CA-D-002, FS-D-008, spec §5.2).
type ForecastPublishedNotification =
    { PublicationId: string
      PlanningScopeId: PlanningScopeId
      VersionNumber: int
      HorizonStart: Timestamp
      HorizonEnd: Timestamp
      PublicationTime: Timestamp
      LineCount: int
      ChampionModelId: string
      ConfidenceIndex: decimal }

/// Line item carried on the dedicated ForecastPublicationSnapshot stream (SE-D-015).
type ForecastSnapshotLine =
    { Item: ItemId
      Location: LocationId
      BucketStart: Timestamp
      BucketEnd: Timestamp
      Mean: Quantity
      OriginalMean: Quantity option
      ConfidenceScore: decimal
      UnforecastableFlag: bool
      FallbackMethod: string option }

/// Full published forecast snapshot carried on category-ForecastPublicationSnapshot (strictly precedes BN-D-011).
type ForecastPublicationSnapshot =
    { PublicationId: string
      PlanningScopeId: PlanningScopeId
      VersionNumber: int
      HorizonStart: Timestamp
      HorizonEnd: Timestamp
      PublicationTime: Timestamp
      ChampionModelId: string
      ConfidenceIndex: decimal
      CompletenessScore: decimal
      Lines: ForecastSnapshotLine list }

/// Stream contract constants for ForecastPublicationSnapshot (not a BN-D-* notification ID).
module ForecastPublicationSnapshotContract =
    let eventType = "ForecastPublicationSnapshot"
    let streamName = "category-ForecastPublicationSnapshot"
    let schemaVersion = 1

/// BN-D-012: Forecast Override Applied Notification (CA-D-002, FS-D-007).
type ForecastOverrideAppliedNotification =
    { PublicationId: string
      ItemId: ItemId
      LocationId: LocationId
      BucketStart: Timestamp
      OriginalValue: decimal
      OverrideValue: decimal
      PlannerId: string
      Justification: string
      Timestamp: Timestamp }

/// BN-D-014: Forecast Publication Suppressed Notification (CA-D-002, DE-D-004, FS-D-008).
type ForecastPublicationSuppressedNotification =
    { PublicationId: string
      PlanningScopeId: PlanningScopeId
      Reason: string }

/// BN-D-015: Demand Behavior Changed Notification (CA-D-003, FS-D-009).
type DemandBehaviorChangedNotification =
    { Item: ItemId
      Location: LocationId
      PreviousState: string
      NewState: string
      DeviationMagnitude: decimal
      Direction: string
      Confidence: string
      Timestamp: string }

/// BN-D-016: Critical Demand Behavior Notification (CA-D-003, FS-D-009, FS-D-010).
type CriticalDemandBehaviorNotification =
    { Item: ItemId
      Location: LocationId
      DeviationMagnitude: decimal
      Direction: string
      CorroborationCount: int
      Timestamp: string
      ActionRequired: string }

/// BN-D-017: Planning Classification Changed Notification (CA-D-004, FS-D-011).
type PlanningClassificationChangedNotification =
    { AssignmentId: string
      EntityType: string
      EntityId: string
      ClassificationType: string
      PreviousClassification: string option
      NewClassification: string
      ClassificationScore: decimal
      ClassificationConfidence: string
      Rationale: string
      Timestamp: Timestamp }

/// BN-D-019: Demand Behavior Classification Changed Notification (CA-D-005, FS-D-012).
type DemandBehaviorClassificationChangedNotification =
    { AssignmentId: string
      Item: ItemId
      Location: LocationId
      Dimension: string
      PreviousClassification: string option
      NewClassification: string
      ClassificationConfidence: string
      Rationale: string
      Timestamp: Timestamp }

/// BN-D-020: Planning Priority Changed Notification (CA-D-006, FS-D-013).
type PlanningPriorityChangedNotification =
    { AssignmentId: string
      EntityType: string
      EntityId: string
      PreviousPriority: string option
      NewPriority: string
      PriorityScore: decimal
      Rationale: string
      BusinessValidity: string
      Timestamp: Timestamp }

/// BN-D-021: Forecast Quality Alert Notification (CA-D-007, FS-D-014).
type ForecastQualityAlertNotification =
    { AssessmentId: string
      Scope: PlanningScopeId
      EvaluationPeriodStart: Timestamp
      EvaluationPeriodEnd: Timestamp
      VersionNumber: int
      QualityState: string
      Wape: decimal
      ForecastBias: decimal
      TrackingSignal: decimal option
      IsOutOfControl: bool
      AlertRationale: string
      Timestamp: Timestamp }

/// BN-D-022: Demand Exception Detection Evidence Notification (CA-D-008, FS-D-015).
/// Authoritative single definition aligned with Documents/4_Core Domain Specification.md §5 (line 1047).
type DemandExceptionDetectionEvidenceNotification =
    { EvidenceId: string
      ExceptionType: string
      EntityType: string
      EntityId: string
      Scope: PlanningScopeId
      Severity: string
      TriggeringMetric: string
      MetricValue: decimal
      ThresholdValue: decimal
      Rationale: string
      Timestamp: Timestamp }

/// BN-D-023: Demand Exception Resolution Evidence Notification (CA-D-008, FS-D-015).
type DemandExceptionResolutionEvidenceNotification =
    { EvidenceId: string
      ExceptionType: string
      EntityType: string
      EntityId: string
      Scope: PlanningScopeId
      ResolutionMetric: string
      MetricValue: decimal
      ThresholdValue: decimal
      Rationale: string
      Timestamp: Timestamp }

/// BN-D-024: Demand Explanation Established Notification (CA-D-009, FS-D-016).
type DemandExplanationEstablishedNotification =
    { ExplanationId: string
      ExplainedArtifactType: string
      ExplainedArtifactId: string
      Version: int
      TemplateVersion: string
      PlannerSummary: string
      ExplainabilityScore: decimal
      Timestamp: Timestamp }

/// BN-D-025: Demand Learning Established Notification (CA-D-010, FS-D-017).
type DemandLearningEstablishedNotification =
    { LearningId: string
      Scope: PlanningScopeId
      LearningType: string
      LearningStatement: string
      PatternConfidence: decimal
      InterventionConfidence: decimal
      SupportingEvidenceCount: int
      PolicyVersion: string
      Timestamp: Timestamp }

/// BN-D-026: Demand Intervention Impact Published Notification (CA-D-011, FS-D-019).
type DemandInterventionImpactPublishedNotification =
    { ImpactId: string
      InterventionReference: string
      Item: ItemId
      Location: LocationId
      AssessedDemandLift: Quantity
      LiftConfidence: decimal
      TemporalValidityStart: Timestamp
      TemporalValidityEnd: Timestamp
      ModelProvenance: string
      Timestamp: Timestamp }

/// ARS §14 contract registry for ALL Demand-owned Business Notifications (verified against Medhavi.Demand/ArsIdentifiers.fs:592-657).
module DemandNotificationContracts =
    let demandUnderstandingPublished: NotificationContract =
        { NotificationId = "BN-D-001"
          ReferencedEventIds = [ "EV-D-004" ]
          OwnerCapabilityId = "CA-D-001"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerScope
          Timeliness = NearRealTime }

    let demandObservationQuarantined: NotificationContract =
        { NotificationId = "BN-D-002"
          ReferencedEventIds = [ "EV-D-002" ]
          OwnerCapabilityId = "CA-D-001"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let demandObservationRejected: NotificationContract =
        { NotificationId = "BN-D-003"
          ReferencedEventIds = [ "EV-D-002" ]
          OwnerCapabilityId = "CA-D-001"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let demandObservationReceived: NotificationContract =
        { NotificationId = "BN-D-005"
          ReferencedEventIds = [ "EV-D-001" ]
          OwnerCapabilityId = "CA-D-001"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let demandObservationAccepted: NotificationContract =
        { NotificationId = "BN-D-006"
          ReferencedEventIds = [ "EV-D-002" ]
          OwnerCapabilityId = "CA-D-001"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let forecastCycleEstablished: NotificationContract =
        { NotificationId = "BN-D-010"
          ReferencedEventIds = [ "EV-D-010" ]
          OwnerCapabilityId = "CA-D-002"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerScope
          Timeliness = NearRealTime }

    let forecastPublished: NotificationContract =
        { NotificationId = "BN-D-011"
          ReferencedEventIds = [ "EV-D-013" ]
          OwnerCapabilityId = "CA-D-002"
          SchemaVersion = 2
          Delivery = AtLeastOnce
          Ordering = PerScope
          Timeliness = NearRealTime }

    let forecastOverrideApplied: NotificationContract =
        { NotificationId = "BN-D-012"
          ReferencedEventIds = [ "EV-D-012" ]
          OwnerCapabilityId = "CA-D-002"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let forecastPublicationSuppressed: NotificationContract =
        { NotificationId = "BN-D-014"
          ReferencedEventIds = [ "EV-D-013" ]
          OwnerCapabilityId = "CA-D-002"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerScope
          Timeliness = NearRealTime }

    let demandBehaviorChanged: NotificationContract =
        { NotificationId = "BN-D-015"
          ReferencedEventIds = [ "EV-D-015" ]
          OwnerCapabilityId = "CA-D-003"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let criticalDemandBehaviorRequiresAction: NotificationContract =
        { NotificationId = "BN-D-016"
          ReferencedEventIds = [ "EV-D-016" ]
          OwnerCapabilityId = "CA-D-003"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = RealTime }

    let planningClassificationChanged: NotificationContract =
        { NotificationId = "BN-D-017"
          ReferencedEventIds = [ "EV-D-017" ]
          OwnerCapabilityId = "CA-D-004"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let demandBehaviorClassificationChanged: NotificationContract =
        { NotificationId = "BN-D-019"
          ReferencedEventIds = [ "EV-D-019" ]
          OwnerCapabilityId = "CA-D-005"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let planningPriorityChanged: NotificationContract =
        { NotificationId = "BN-D-020"
          ReferencedEventIds = [ "EV-D-020" ]
          OwnerCapabilityId = "CA-D-006"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let forecastQualityAssessmentPublished: NotificationContract =
        { NotificationId = "BN-D-021"
          ReferencedEventIds = [ "EV-D-021" ]
          OwnerCapabilityId = "CA-D-007"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerScope
          Timeliness = NearRealTime }

    let demandExceptionDetectionEvidence: NotificationContract =
        { NotificationId = "BN-D-022"
          ReferencedEventIds = [ "EV-D-022" ]
          OwnerCapabilityId = "CA-D-008"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let demandExceptionResolutionEvidence: NotificationContract =
        { NotificationId = "BN-D-023"
          ReferencedEventIds = [ "EV-D-022" ]
          OwnerCapabilityId = "CA-D-008"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let demandExplanationEstablished: NotificationContract =
        { NotificationId = "BN-D-024"
          ReferencedEventIds = [ "EV-D-024" ]
          OwnerCapabilityId = "CA-D-009"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }

    let demandLearningEstablished: NotificationContract =
        { NotificationId = "BN-D-025"
          ReferencedEventIds = [ "EV-D-025" ]
          OwnerCapabilityId = "CA-D-010"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerScope
          Timeliness = NearRealTime }

    let demandInterventionImpactPublished: NotificationContract =
        { NotificationId = "BN-D-026"
          ReferencedEventIds = [ "EV-D-023" ]
          OwnerCapabilityId = "CA-D-011"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }
