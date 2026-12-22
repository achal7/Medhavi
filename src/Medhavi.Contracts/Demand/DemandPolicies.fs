namespace Medhavi.Contracts.Demand

open System
open System.Threading.Tasks
open Medhavi.Contracts

/// Immutable version snapshot entry for any governed Demand Policy.
type PolicyVersionEntry<'T> =
    { Version: int
      PolicyVersionLabel: string
      UpdatedAt: DateTimeOffset
      ChangeNote: string option
      Policy: 'T }

/// Complete versioned history + active pointer for a governed Demand Policy.
type PolicyTrack<'T> =
    { PolicyId: string
      Title: string
      ActiveVersion: int
      Versions: PolicyVersionEntry<'T> list }

// ---------- Policy DTOs (PO-D-001 .. PO-D-050) ----------

type DemandDataAcceptancePolicyDto =
    { Version: int
      MaxDataLatencyMinutes: int
      MinSourceReliability: decimal
      DuplicateDetectionWindowHours: int
      CompletenessWeight: decimal
      TimelinessWeight: decimal
      SourceReliabilityWeight: decimal
      ConsistencyWeight: decimal }

type MaterialityPolicyDto =
    { Version: int
      InterpretationCompletenessThreshold: decimal
      ContinuityMagnitudeThresholdPercent: decimal option
      HealthEvaluationWindowDays: int
      CriticalCompletenessThreshold: decimal
      AtRiskCompletenessThreshold: decimal }

type CadencePolicyDto =
    { Version: int
      MaxPublicationIntervalHours: float
      StalenessWarningThresholdHours: float }

type DemandSensingPolicyDto =
    { Version: int
      SignificantThreshold: decimal
      CriticalThreshold: decimal
      NoiseThreshold: decimal
      CorroborationMinimum: int
      HighPrioritySignificantThreshold: decimal }

type ForecastRefreshTriggerPolicyDto =
    { Version: int
      ForecastFreshnessThresholdHours: int
      MinExpectedAccuracyImprovementWape: decimal }

type ForecastModelGovernancePolicyDto =
    { Version: int
      MinWapeImprovementPercentage: decimal
      MinEvaluationPeriods: int
      AllowedChampionModels: string list }

type UnforecastableSeriesPolicyDto =
    { Version: int
      MinHistoricalPeriods: int
      MaxSparsityZeroPercentage: decimal
      DefaultFallbackMethod: string }

type ForecastPublicationGovernancePolicyDto =
    { Version: int
      MinCompletenessPercentage: decimal
      MinOverallConfidenceIndex: decimal }

type ForecastOverrideAuthorizationPolicyDto =
    { Version: int
      MaxPlannerDeviationPercentage: decimal
      CriticalDeviationThresholdPercentage: decimal
      MinJustificationLength: int }

type ForecastModelParametersPolicyDto =
    { Version: int
      SesAlpha: decimal
      HoltWintersAlpha: decimal
      HoltWintersBeta: decimal
      HoltWintersGamma: decimal
      DefaultSeasonLength: int
      PredictionIntervalConfidence: decimal
      DefaultZScore: decimal }

type SegmentationPolicyDto =
    { Version: int
      AbcClassACutoff: decimal
      AbcClassBCutoff: decimal
      XyzClassXCutoff: decimal
      XyzClassYCutoff: decimal
      MinimumHistoryPeriods: int }

type SegmentationOverridePolicyDto =
    { Version: int
      RequireJustification: bool
      MinimumJustificationLength: int }

type ClassificationPolicyDto =
    { Version: int
      IntermittentAdiThreshold: decimal
      LumpyCv2Threshold: decimal
      SeasonalAutocorrelationLag: int
      SeasonalAutocorrelationThreshold: decimal
      TrendPValueThreshold: decimal
      MinimumHistoryDataPoints: int }

type ClassificationOverridePolicyDto =
    { Version: int
      AllowPlannerOverride: bool
      RequireJustification: bool
      AuditRetentionDays: int }

type PrioritizationPolicyDto =
    { Version: int
      RevenueWeight: decimal
      StrategyWeight: decimal
      RiskWeight: decimal
      ContractualWeight: decimal
      CriticalThreshold: decimal
      HighThreshold: decimal
      MediumThreshold: decimal
      LowThreshold: decimal
      MaxRevenueBaseline: decimal }

type PrioritizationOverridePolicyDto =
    { Version: int
      AllowPlannerOverride: bool
      RequireJustification: bool
      AuditRetentionDays: int }

type ForecastMeasurementPolicyDto =
    { Version: int
      WapeExcellentThreshold: decimal
      WapeGoodThreshold: decimal
      WapeWarningThreshold: decimal
      BiasExcellentThreshold: decimal
      BiasGoodThreshold: decimal
      BiasWarningThreshold: decimal
      AccuracyExcellentThreshold: decimal
      AccuracyGoodThreshold: decimal
      AccuracyWarningThreshold: decimal
      TrackingSignalLimit: decimal
      MinCompletenessThreshold: decimal
      MinEvaluationPeriodDays: decimal }

type DemandExceptionEvidencePolicyDto =
    { Version: int
      ForecastBiasCriticalThreshold: decimal
      ForecastBiasHighThreshold: decimal
      ForecastBiasMediumThreshold: decimal
      WapeCriticalThreshold: decimal
      WapeHighThreshold: decimal
      WapeMediumThreshold: decimal
      CompletenessCriticalThreshold: decimal
      CompletenessHighThreshold: decimal
      CompletenessMediumThreshold: decimal
      TrackingSignalCriticalLimit: decimal
      TrackingSignalHighLimit: decimal
      NegativeFvaCriticalThreshold: decimal
      NegativeFvaHighThreshold: decimal
      HysteresisRecoveryFactor: decimal }

type ExplanationGovernancePolicyDto =
    { Version: int
      MinimumCompletenessThreshold: decimal
      RequireStructuredReasoningGraph: bool
      RequireMultiLevelRenderings: bool
      RequireFactorWaterfall: bool
      RequireAiConsumableJsonLd: bool
      DefaultTemplateVersion: string }

type LearningAnalysisPolicyDto =
    { Version: int
      MinRecurrencePeriods: int
      MinSampleSize: int
      PatternConfidenceHigh: decimal
      PatternConfidenceMedium: decimal
      InterventionConfidenceHigh: decimal
      InterventionConfidenceMedium: decimal
      StatisticalSignificanceThreshold: decimal
      TrendMinSlopeForDegradation: decimal
      MaxOverrideNegativeFvaRatio: decimal
      MinAccuracyLiftForClassification: decimal
      MaxRecurrentExceptionCount: int }

type InterventionModelingGovernancePolicyDto =
    { Version: int
      PublicationConfidenceThreshold: decimal
      MinHistoricalPeriodsForElasticity: int
      ModelingApproachPreferenceOrder: string list
      MaxTemporalValidityDays: int
      DefaultPriceElasticity: decimal
      DefaultPromotionLiftMultiplier: decimal }

/// Full Demand policy catalog including version histories and active versions.
type DemandPolicyCatalogDto =
    { DataAcceptance: PolicyTrack<DemandDataAcceptancePolicyDto>
      Materiality: PolicyTrack<MaterialityPolicyDto>
      Cadence: PolicyTrack<CadencePolicyDto>
      DemandSensing: PolicyTrack<DemandSensingPolicyDto>
      ForecastRefreshTrigger: PolicyTrack<ForecastRefreshTriggerPolicyDto>
      ForecastModelGovernance: PolicyTrack<ForecastModelGovernancePolicyDto>
      UnforecastableSeries: PolicyTrack<UnforecastableSeriesPolicyDto>
      ForecastPublicationGovernance: PolicyTrack<ForecastPublicationGovernancePolicyDto>
      ForecastOverrideAuthorization: PolicyTrack<ForecastOverrideAuthorizationPolicyDto>
      ForecastModelParameters: PolicyTrack<ForecastModelParametersPolicyDto>
      Segmentation: PolicyTrack<SegmentationPolicyDto>
      SegmentationOverride: PolicyTrack<SegmentationOverridePolicyDto>
      Classification: PolicyTrack<ClassificationPolicyDto>
      ClassificationOverride: PolicyTrack<ClassificationOverridePolicyDto>
      Prioritization: PolicyTrack<PrioritizationPolicyDto>
      PrioritizationOverride: PolicyTrack<PrioritizationOverridePolicyDto>
      ForecastMeasurement: PolicyTrack<ForecastMeasurementPolicyDto>
      DemandExceptionEvidence: PolicyTrack<DemandExceptionEvidencePolicyDto>
      ExplanationGovernance: PolicyTrack<ExplanationGovernancePolicyDto>
      LearningAnalysis: PolicyTrack<LearningAnalysisPolicyDto>
      InterventionModelingGovernance: PolicyTrack<InterventionModelingGovernancePolicyDto> }

/// Discriminated update payload for creating + activating the next version of any Demand Policy.
type DemandPolicyPayload =
    | UpdateDataAcceptance of DemandDataAcceptancePolicyDto
    | UpdateMateriality of MaterialityPolicyDto
    | UpdateCadence of CadencePolicyDto
    | UpdateDemandSensing of DemandSensingPolicyDto
    | UpdateForecastRefreshTrigger of ForecastRefreshTriggerPolicyDto
    | UpdateForecastModelGovernance of ForecastModelGovernancePolicyDto
    | UpdateUnforecastableSeries of UnforecastableSeriesPolicyDto
    | UpdateForecastPublicationGovernance of ForecastPublicationGovernancePolicyDto
    | UpdateForecastOverrideAuthorization of ForecastOverrideAuthorizationPolicyDto
    | UpdateForecastModelParameters of ForecastModelParametersPolicyDto
    | UpdateSegmentation of SegmentationPolicyDto
    | UpdateSegmentationOverride of SegmentationOverridePolicyDto
    | UpdateClassification of ClassificationPolicyDto
    | UpdateClassificationOverride of ClassificationOverridePolicyDto
    | UpdatePrioritization of PrioritizationPolicyDto
    | UpdatePrioritizationOverride of PrioritizationOverridePolicyDto
    | UpdateForecastMeasurement of ForecastMeasurementPolicyDto
    | UpdateDemandExceptionEvidence of DemandExceptionEvidencePolicyDto
    | UpdateExplanationGovernance of ExplanationGovernancePolicyDto
    | UpdateLearningAnalysis of LearningAnalysisPolicyDto
    | UpdateInterventionModelingGovernance of InterventionModelingGovernancePolicyDto

type SaveDemandPolicyReq =
    { Payload: DemandPolicyPayload
      ChangeNote: string option }

/// Application service contract for reading, versioning, and persisting Demand Policies.
type DemandPolicyApi =
    { GetCatalog: unit -> Task<DemandPolicyCatalogDto>
      SavePolicy: SaveDemandPolicyReq -> Task<Result<DemandPolicyCatalogDto, ApiError>>
      ResetPolicy: string -> Task<Result<DemandPolicyCatalogDto, ApiError>> }
