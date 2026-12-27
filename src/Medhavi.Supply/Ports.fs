namespace Medhavi.Supply

open System
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

type ItemExistsPort = ItemId -> TaskResult<bool, ApplicationError>
type LocationExistsPort = LocationId -> TaskResult<bool, ApplicationError>
type SupplierExistsPort = SupplierId -> TaskResult<bool, ApplicationError>
type SourceReliabilityPort = string -> TaskResult<decimal, ApplicationError>
type PlanningScopeExistsPort = PlanningScopeId -> TaskResult<bool, ApplicationError>
type ForecastHorizonExistsPort = ForecastHorizonId -> TaskResult<bool, ApplicationError>

/// Supply fact referenced by a Published Enterprise Picture version
type SupplyFact =
    { SupplyId: string
      Item: ItemId
      Location: LocationId
      Quantity: Quantity
      SupplyType: SupplyType
      AvailableDate: Timestamp option }

/// The supply facts of the latest Published Enterprise Picture for a Planning Scope
type PictureSupplyFacts =
    { PictureVersion: int64
      SupplyFacts: SupplyFact list }

type GetPictureSupplyFactsPort = PlanningScopeId -> TaskResult<PictureSupplyFacts, ApplicationError>
type GetSupplyChangeAssessmentsPort = PlanningScopeId -> TaskResult<string list, ApplicationError>

// ---------- BA-S-015 Input Facts ----------

type DemandForecastFact =
    { Item: ItemId
      Location: LocationId
      PeriodBucket: int
      Quantity: Quantity
      NeedDate: Timestamp }

type BomComponentFact =
    { ParentItem: ItemId
      ComponentItem: ItemId
      UsageQuantity: decimal
      ScrapFactor: decimal
      ProductionLeadTimeDays: int }

type SourcingAllocationFact =
    { Item: ItemId
      Supplier: SupplierId
      AllocationRatio: decimal }

type ResourceCapacityFact =
    { Resource: PhysicalResourceId
      PeriodBucket: int
      MaxPlannedCapacityHours: decimal }

type GetDemandForecastPort = PlanningScopeId -> ForecastHorizonId -> TaskResult<DemandForecastFact list, ApplicationError>
type GetBomComponentsPort = ItemId -> TaskResult<BomComponentFact list, ApplicationError>
type GetResourceCapacityPort = PhysicalResourceId -> int -> TaskResult<decimal, ApplicationError>
type GetSourcingAllocationsPort = ItemId -> TaskResult<SourcingAllocationFact list, ApplicationError>
type GetItemResourceRoutingsPort = unit -> TaskResult<Map<ItemId, PhysicalResourceId * int>, ApplicationError>
type GetNetworkLanesPort = unit -> TaskResult<(LocationId * LocationId) list, ApplicationError>
type GetLeadTimeDaysPort = ItemId -> TaskResult<int, ApplicationError>
type GetSafetyStockBufferPort = ItemId -> LocationId -> TaskResult<decimal, ApplicationError>
type EvaluationPeriodExistsPort = EvaluationPeriodId -> TaskResult<bool, ApplicationError>

// ---------- Inventory Domain Facts & Ports ----------

type ItemLocationInventoryFacts =
    { OnHand: decimal
      Allocated: decimal
      InTransit: decimal }

type DemandStatisticsFact =
    { AverageDemand: decimal
      DemandStdDev: decimal
      ObservationCount: int }

type LeadTimeStatisticsFact =
    { LeadTimeDays: int
      LeadTimeStdDevDays: decimal
      IsSingleSource: bool
      SupplierReliability: decimal }

type ItemValuationFact =
    { UnitCost: decimal
      ShelfLifeDays: int option
      RemainingLifetimeDemand: decimal option }

type GetItemLocationInventoryPort = ItemId -> LocationId -> TaskResult<ItemLocationInventoryFacts, ApplicationError>
type GetDemandStatisticsPort = ItemId -> LocationId -> TaskResult<DemandStatisticsFact, ApplicationError>
type GetLeadTimeStatisticsPort = ItemId -> LocationId -> TaskResult<LeadTimeStatisticsFact, ApplicationError>
type GetItemValuationPort = ItemId -> TaskResult<ItemValuationFact, ApplicationError>
type GetScopeItemLocationsPort = PlanningScopeId -> TaskResult<(ItemId * LocationId) list, ApplicationError>

// ---------- Capacity Domain Facts & Ports ----------

type WorkShiftFact =
    { ShiftId: string
      StartTime: Timestamp
      EndTime: Timestamp }

type OutageFact =
    { OutageId: string
      StartTime: Timestamp
      EndTime: Timestamp
      Reason: string }

type ResourceCapacityFacts =
    { ResourceId: PhysicalResourceId
      RatePerHour: decimal
      Shifts: WorkShiftFact list
      Outages: OutageFact list
      HasAlternateResource: bool
      IsUniqueCapability: bool }

type ResourceLoadFact =
    { ResourceId: PhysicalResourceId
      CurrentCommittedHours: decimal
      ProjectedPlannedHours: decimal
      DownstreamDependentJobsCount: int }

type GetResourceCapacityFactsPort = PhysicalResourceId -> Timestamp -> Timestamp -> TaskResult<ResourceCapacityFacts, ApplicationError>
type GetResourceLoadFactsPort = PhysicalResourceId -> Timestamp -> Timestamp -> TaskResult<ResourceLoadFact, ApplicationError>
type GetScopeResourcesPort = PlanningScopeId -> TaskResult<PhysicalResourceId list, ApplicationError>

// ---------- CA-S-005 Collaborate with Suppliers Ports ----------

type SupplierTelemetryFact =
    { HistoricalOTIF: decimal option
      HistoricalLeadTimeStdDevDays: decimal option
      MeanPromiseDateSlippageDays: decimal option
      QualifiedAlternateSuppliersCount: int
      CategoryTotalSpend: decimal
      ContractedVolumeSurgeTolerance: decimal
      QualityAcceptanceRate: decimal option
      RevisionsInsideFrozenWindow: int
      AverageAcknowledgementHours: decimal
      AverageCommitmentHours: decimal
      DormancyDays: decimal }

type SupplierOpenPortfolioFact =
    { OpenCommitmentsCount: int
      OpenCommitmentsQuantity: decimal
      EstimatedPortfolioValue: decimal }

type GetSupplierTelemetryPort = SupplierId -> TaskResult<SupplierTelemetryFact option, ApplicationError>
type GetSupplierPortfolioPort = SupplierId -> TaskResult<SupplierOpenPortfolioFact option, ApplicationError>
type GetScopeSuppliersPort = PlanningScopeId -> TaskResult<SupplierId list, ApplicationError>

// ---------- Procurement Domain Facts & Ports ----------

type ItemPurchasingParametersFact =
    { MOQ: decimal
      PackagingMultiple: decimal
      PurchasingLeadTimeDays: decimal
      InboundTransitLeadTimeDays: decimal
      QualityInspectionBufferDays: decimal
      GracePeriodDays: decimal
      UnitStandardCost: decimal }

type SupplierCandidateFact =
    { SupplierId: SupplierId
      IsApproved: bool
      IsCompliant: bool
      AvailableCapacity: decimal
      PurchasingLeadTimeDays: decimal
      InboundTransitLeadTimeDays: decimal }

type GetItemPurchasingParametersPort = ItemId -> LocationId -> TaskResult<ItemPurchasingParametersFact option, ApplicationError>
type GetCandidateSuppliersPort = ItemId -> LocationId -> TaskResult<SupplierCandidateFact list, ApplicationError>
type GetActiveDisruptionSignalsPort = ItemId -> LocationId -> TaskResult<string list, ApplicationError>
type GetFutureNetGapsPort = ItemId -> LocationId -> Timestamp -> TimeSpan -> TaskResult<decimal, ApplicationError>

// ---------- Scheduling Domain Facts & Ports (CA-S-007) ----------

type PlannedProductionRequirementFact =
    { RequirementId: string
      ItemId: ItemId
      Quantity: decimal
      DueDate: Timestamp
      MaterialAvailableDate: Timestamp
      ProductionPriority: int
      DownstreamDependentJobsCount: int }

type ResourceAvailabilityFact =
    { ResourceId: PhysicalResourceId
      AvailableWorkingShifts: (Timestamp * Timestamp) list
      MaintenanceWindows: (Timestamp * Timestamp) list
      NominalRunRateUnitsPerHour: decimal
      BaseCapacityHours: decimal
      MaxOvertimeHours: decimal }

type ChangeoverMatrixFact =
    { Matrix: Map<ItemId * ItemId, decimal>
      DefaultChangeoverHours: decimal }

/// Decoupled read-only fact representing an active production schedule for baseline composition
type ActiveScheduleFact =
    { ScheduleId: string
      ResourceId: PhysicalResourceId
      PlanningPeriodId: PlanningPeriodId
      VersionNumber: int
      Feasibility: ScheduleFeasibility
      StabilityScore: decimal
      TotalScheduledHours: decimal
      TotalChangeoverHours: decimal
      ResourceUtilization: decimal
      OvertimeHours: decimal
      IsOvertimeDependent: bool
      IsBottleneck: bool
      HasMaterialRisk: bool
      HasDelayRisk: bool
      ActivityCount: int }

type GetPlannedProductionRequirementsPort = PhysicalResourceId -> PlanningPeriodId -> TaskResult<PlannedProductionRequirementFact list, ApplicationError>
type GetResourceAvailabilityFactsPort = PhysicalResourceId -> PlanningPeriodId -> TaskResult<ResourceAvailabilityFact option, ApplicationError>
type GetChangeoverMatrixPort = PhysicalResourceId -> TaskResult<ChangeoverMatrixFact, ApplicationError>
type GetActiveSchedulesForScopePort = PlanningScopeId -> PlanningPeriodId -> TaskResult<ActiveScheduleFact list, ApplicationError>
type GetPriorActiveScheduleFactPort = PhysicalResourceId -> PlanningPeriodId -> ScheduleType -> TaskResult<ActiveScheduleFact option, ApplicationError>

// ---------- Distribution Domain Facts & Ports (CA-S-008) ----------

type CandidateLaneFact =
    { LaneId: TransportationLaneId
      SourceLocation: LocationId
      DestinationLocation: LocationId
      TransitTimeHours: decimal
      DailyCapacity: decimal
      AllocatedCapacity: decimal }

type TransferRequirementFact =
    { RequirementId: DistributionRequirementId
      Item: ItemId
      DestinationLocation: LocationId
      RequiredQuantity: Quantity
      RequiredArrivalDate: Timestamp
      DeploymentPriority: string
      IsExpedited: bool }

type DockCapacityFact =
    { Location: LocationId
      CapacityUnits: decimal
      AllocatedUnits: decimal }

type DistributionRequirementExistsPort = DistributionRequirementId -> TaskResult<bool, ApplicationError>
type GetTransferRequirementPort = DistributionRequirementId -> TaskResult<TransferRequirementFact option, ApplicationError>
type GetCandidateTransportationLanesPort = ItemId -> LocationId -> TaskResult<CandidateLaneFact list, ApplicationError>
type GetSourceInventoryPositionsPort = ItemId -> LocationId list -> TaskResult<Map<LocationId, decimal>, ApplicationError>
type GetDockCapacityPort = LocationId -> Timestamp -> TaskResult<DockCapacityFact option, ApplicationError>
type IsSupplyPlanPublishedPort = PlanningScopeId -> TaskResult<bool, ApplicationError>

/// Decoupled read-only fact representing an active distribution recommendation for baseline composition (AB-S-071)
type ActiveDistributionRecommendationFact =
    { RequirementId: DistributionRequirementId
      VersionNumber: int
      ItemId: ItemId
      DestinationLocation: LocationId
      RequiredQuantity: Quantity
      RequiredArrivalDate: Timestamp
      SourceLocations: (LocationId * Quantity * Timestamp) list
      LanesUsed: (TransportationLaneId * decimal * decimal) list
      DepartureTiming: Timestamp
      ExpectedArrivalTiming: Timestamp
      Strategy: DistributionStrategy
      AlternativeStrategy: DistributionStrategy option
      Feasibility: DistributionFeasibility
      Confidence: DistributionConfidence
      StabilityScore: decimal
      StabilityChangeCount: int
      HasFeasibilityViolations: bool
      HasFeasibilityConditions: bool }

type GetActiveDistributionRecommendationsForScopePort = PlanningScopeId -> TaskResult<ActiveDistributionRecommendationFact list, ApplicationError>

// ---------- Sense Supply Changes Facts & Ports (CA-S-009) ----------

type BaselineSupplyFact =
    { EntityReference: string
      CommittedDeliveryDate: Timestamp
      CommittedQuantity: decimal
      IsCriticalPath: bool
      BufferDays: decimal }

type GetBaselineSupplyFactPort = string -> TaskResult<BaselineSupplyFact option, ApplicationError>
/// Counts distinct independent corroborating SourceIds inside the window, excluding the incoming signal's SourceId (BR-S-171).
type GetCorroboratingSignalsCountPort = string -> TimeSpan -> string -> TaskResult<int, ApplicationError>

// ---------- Evaluate Supply Quality Facts & Ports (CA-S-010) ----------

type ObservedMetricFact =
    { MetricName: string
      ActualValue: decimal
      ObjectiveTarget: decimal
      StretchTarget: decimal option
      MinimumAcceptable: decimal option
      CriticalThreshold: decimal option
      IsEffectiveness: bool
      PriorPeriodValue: decimal option }

type DimensionalOutcomeFact =
    { DimensionName: string
      IsMandatory: bool
      Metrics: ObservedMetricFact list
      EvidenceCompleteness: decimal
      EvidenceTimeliness: decimal
      SourceConsistency: decimal
      SourceReliability: decimal
      EvidenceReferences: string list }

type ScopePrerequisitesFact =
    { HasPublishedSupplyPlan: bool
      HasInventoryHealthAssessment: bool
      HasCapacityHealthAssessment: bool
      HasSupplierCollaborationHealthAssessment: bool
      IsEvaluationPeriodComplete: bool }

type GetScopePrerequisitesPort = PlanningScopeId -> PlanningHorizon -> EvaluationPeriodId -> TaskResult<ScopePrerequisitesFact, ApplicationError>
type GetDimensionalOutcomesForScopePort = PlanningScopeId -> PlanningHorizon -> EvaluationPeriodId -> TaskResult<DimensionalOutcomeFact list, ApplicationError>

// ---------- Exception Domain Facts & Ports (CA-S-011) ----------

type SupplyChangeEvidenceFact =
    { AssessmentId: string
      EntityType: string
      EntityId: string
      ChangeType: string
      EpistemicState: string
      Materiality: string
      DaysVariance: decimal
      QuantityVariance: decimal
      Confidence: decimal
      OccurrenceTime: Timestamp
      StoppageConfirmed: bool }

type QualityEvidenceFact =
    { AssessmentId: string
      PlanningScopeId: PlanningScopeId
      OverallClassification: string
      OverallScore: decimal
      OverallConfidence: string
      ConsecutiveBreachCount: int
      LowestServiceLevel: decimal }

type OperationalPositionEvidenceFact =
    { EntityType: string
      EntityId: string
      OnHand: decimal
      SafetyStock: decimal
      DaysOfSupply: decimal
      ResourceUtilization: decimal
      MaxPlannedCapacity: decimal
      IsBottleneck: bool
      SupplierOtifPercent: decimal
      ConsecutiveUnderperformanceMonths: int
      IsCriticalEntity: bool }

type ActiveExceptionFact =
    { ExceptionId: string
      GovernedPolicyReference: string
      ViolatedRuleId: string
      ExceptionType: string
      ScopeEntityType: string
      ScopeEntityId: string
      LifecycleState: string
      BusinessImpact: string
      Urgency: string }

type GetScopeExceptionPrerequisitesPort = PlanningScopeId -> TaskResult<bool, ApplicationError>
type GetSupplyChangeEvidencePort = PlanningScopeId -> TaskResult<SupplyChangeEvidenceFact list, ApplicationError>
type GetQualityEvidencePort = PlanningScopeId -> TaskResult<QualityEvidenceFact option, ApplicationError>
type GetOperationalEvidencePort = PlanningScopeId -> TaskResult<OperationalPositionEvidenceFact list, ApplicationError>
type GetActiveExceptionsForScopePort = PlanningScopeId -> TaskResult<ActiveExceptionFact list, ApplicationError>

// ---------- Cross-Domain Trigger Provenance Port (BR-S-022) ----------

type PlanTriggerVersionsFact =
    { SupplyUnderstandingVersion: int option
      ForecastPublicationVersion: int option
      EnterprisePictureVersion: int64 option }

type GetPlanTriggerVersionsPort = PlanningScopeId -> TaskResult<PlanTriggerVersionsFact, ApplicationError>
type GetLatestPublishedSupplyPlanVersionPort = PlanningScopeId -> TaskResult<int option, ApplicationError>

/// Clean Supply Domain Query Ports (Zero Notification Ports; all events dispatched via Envelope Store)
type SupplyPorts =
    { ItemExists: ItemExistsPort
      LocationExists: LocationExistsPort
      SupplierExists: SupplierExistsPort
      SourceReliability: SourceReliabilityPort
      PlanningScopeExists: PlanningScopeExistsPort
      ForecastHorizonExists: ForecastHorizonExistsPort
      EvaluationPeriodExists: EvaluationPeriodExistsPort
      GetPictureSupplyFacts: GetPictureSupplyFactsPort
      GetSupplyChangeAssessments: GetSupplyChangeAssessmentsPort
      GetDemandForecast: GetDemandForecastPort
      GetPlanTriggerVersions: GetPlanTriggerVersionsPort
      GetLatestPublishedSupplyPlanVersion: GetLatestPublishedSupplyPlanVersionPort
      GetBomComponents: GetBomComponentsPort
      GetResourceCapacity: GetResourceCapacityPort
      GetSourcingAllocations: GetSourcingAllocationsPort
      GetItemResourceRoutings: GetItemResourceRoutingsPort
      GetNetworkLanes: GetNetworkLanesPort
      GetLeadTimeDays: GetLeadTimeDaysPort
      GetSafetyStockBuffer: GetSafetyStockBufferPort
      GetItemLocationInventory: GetItemLocationInventoryPort
      GetDemandStatistics: GetDemandStatisticsPort
      GetLeadTimeStatistics: GetLeadTimeStatisticsPort
      GetItemValuation: GetItemValuationPort
      GetScopeItemLocations: GetScopeItemLocationsPort
      GetResourceCapacityFacts: GetResourceCapacityFactsPort
      GetResourceLoadFacts: GetResourceLoadFactsPort
      GetScopeResources: GetScopeResourcesPort
      GetSupplierTelemetry: GetSupplierTelemetryPort
      GetSupplierPortfolio: GetSupplierPortfolioPort
      GetScopeSuppliers: GetScopeSuppliersPort
      GetItemPurchasingParameters: GetItemPurchasingParametersPort
      GetCandidateSuppliers: GetCandidateSuppliersPort
      GetActiveDisruptionSignals: GetActiveDisruptionSignalsPort
      GetFutureNetGaps: GetFutureNetGapsPort
      GetPlannedProductionRequirements: GetPlannedProductionRequirementsPort
      GetResourceAvailabilityFacts: GetResourceAvailabilityFactsPort
      GetChangeoverMatrix: GetChangeoverMatrixPort
      GetActiveSchedulesForScope: GetActiveSchedulesForScopePort
      GetPriorActiveScheduleFact: GetPriorActiveScheduleFactPort
      DistributionRequirementExists: DistributionRequirementExistsPort
      GetTransferRequirement: GetTransferRequirementPort
      GetCandidateTransportationLanes: GetCandidateTransportationLanesPort
      GetSourceInventoryPositions: GetSourceInventoryPositionsPort
      GetDockCapacity: GetDockCapacityPort
      IsSupplyPlanPublished: IsSupplyPlanPublishedPort
      GetActiveDistributionRecommendationsForScope: GetActiveDistributionRecommendationsForScopePort
      GetBaselineSupplyFact: GetBaselineSupplyFactPort
      GetCorroboratingSignalsCount: GetCorroboratingSignalsCountPort
      GetScopePrerequisites: GetScopePrerequisitesPort
      GetDimensionalOutcomesForScope: GetDimensionalOutcomesForScopePort
      GetScopeExceptionPrerequisites: GetScopeExceptionPrerequisitesPort
      GetSupplyChangeEvidence: GetSupplyChangeEvidencePort
      GetQualityEvidence: GetQualityEvidencePort
      GetOperationalEvidence: GetOperationalEvidencePort
      GetActiveExceptionsForScope: GetActiveExceptionsForScopePort }



