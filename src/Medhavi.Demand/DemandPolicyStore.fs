module Medhavi.Demand.DemandPolicyStore

open System
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Common.Validation
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Contracts
open Medhavi.Demand.UnderstandDemand.DemandObservation.Policies
open Medhavi.Demand.UnderstandDemand.DemandUnderstanding.Policies
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Policies
open Medhavi.Demand.ForecastDemand.ForecastPublication.Policies
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment.Policies
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment.Policies
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment.Policies
open Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment.Policies
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.Policies
open Medhavi.Demand.ExplainDemand.DemandExplanation.Policies
open Medhavi.Demand.LearnFromDemand.DemandLearning.Policies
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact.Policies
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact.Model

[<Literal>]
let PolicyDocumentKey = "demand/policies.json"

type DemandPolicyReaders =
    {
        DataAcceptance: unit -> Task<DemandDataAcceptancePolicy>
        Materiality: unit -> Task<MaterialityPolicy>
        Cadence: unit -> Task<CadencePolicy>
        DemandSensing: unit -> Task<DemandSensingPolicy>
        ForecastRefreshTrigger: unit -> Task<ForecastRefreshTriggerPolicy>
        ForecastModelGovernance: unit -> Task<ForecastModelGovernancePolicy>
        UnforecastableSeries: unit -> Task<UnforecastableSeriesPolicy>
        ForecastPublicationGovernance: unit -> Task<ForecastPublicationGovernancePolicy>
        ForecastOverrideAuthorization: unit -> Task<ForecastOverrideAuthorizationPolicy>
        ForecastModelParameters: unit -> Task<ForecastModelParametersPolicy>
        Segmentation: unit -> Task<SegmentationPolicy>
        SegmentationOverride: unit -> Task<SegmentationOverridePolicy>
        Classification: unit -> Task<ClassificationPolicy>
        ClassificationOverride: unit -> Task<ClassificationOverridePolicy>
        Prioritization: unit -> Task<PrioritizationPolicy>
        PrioritizationOverride: unit -> Task<PrioritizationOverridePolicy>
        ForecastMeasurement: unit -> Task<ForecastMeasurementPolicy>
        DemandExceptionEvidence: unit -> Task<DemandExceptionEvidencePolicy>
        ExplanationGovernance: unit -> Task<ExplanationGovernancePolicy>
        LearningAnalysis: unit -> Task<LearningAnalysisPolicy>
        InterventionModelingGovernance: unit -> Task<InterventionModelingGovernancePolicy>
    }

type DemandPolicyStoreInstance =
    {
        Readers: DemandPolicyReaders
        Api: DemandPolicyApi
        DocumentKey: string
        Stop: CancellationToken -> Task<unit>
    }

let private jsonOptions =
    let fsOptions = JsonFSharpOptions.Default()
    let opts = JsonSerializerOptions(WriteIndented = true)
    opts.Converters.Add(JsonFSharpConverter(fsOptions))
    opts

let private versionLabel (policyId: string) (version: int) = $"{policyId}:v{version}.0"

// =============================================================================
// Pure Domain <-> DTO Conversions (zero silent fallback coercions)
// =============================================================================

let private fallbackToString =
    function
    | SimpleMovingAverage -> "SimpleMovingAverage"
    | LastYearSamePeriod -> "LastYearSamePeriod"
    | ZeroDemand -> "ZeroDemand"

let private fallbackFromString =
    function
    | "LastYearSamePeriod" -> Ok LastYearSamePeriod
    | "ZeroDemand" -> Ok ZeroDemand
    | "SimpleMovingAverage" -> Ok SimpleMovingAverage
    | other -> Error $"Unknown fallback method '{other}'. Allowed: SimpleMovingAverage, LastYearSamePeriod, ZeroDemand."

let private toDataAcceptanceDto (p: DemandDataAcceptancePolicy) : DemandDataAcceptancePolicyDto =
    {
        Version = p.Version
        MaxDataLatencyMinutes = p.MaxDataLatencyMinutes
        MinSourceReliability = p.MinSourceReliability
        DuplicateDetectionWindowHours = p.DuplicateDetectionWindowHours
        CompletenessWeight = p.CompletenessWeight
        TimelinessWeight = p.TimelinessWeight
        SourceReliabilityWeight = p.SourceReliabilityWeight
        ConsistencyWeight = p.ConsistencyWeight
    }

let private fromDataAcceptanceDto (d: DemandDataAcceptancePolicyDto) : Result<DemandDataAcceptancePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-001"
            Version = d.Version
            MaxDataLatencyMinutes = d.MaxDataLatencyMinutes
            MinSourceReliability = d.MinSourceReliability
            DuplicateDetectionWindowHours = d.DuplicateDetectionWindowHours
            CompletenessWeight = d.CompletenessWeight
            TimelinessWeight = d.TimelinessWeight
            SourceReliabilityWeight = d.SourceReliabilityWeight
            ConsistencyWeight = d.ConsistencyWeight
        }

let private toMaterialityDto (p: MaterialityPolicy) : MaterialityPolicyDto =
    {
        Version = p.Version
        InterpretationCompletenessThreshold = p.InterpretationCompletenessThreshold
        ContinuityMagnitudeThresholdPercent = p.ContinuityMagnitudeThresholdPercent
        HealthEvaluationWindowDays = p.HealthEvaluationWindowDays
        CriticalCompletenessThreshold = p.CriticalCompletenessThreshold
        AtRiskCompletenessThreshold = p.AtRiskCompletenessThreshold
    }

let private fromMaterialityDto (d: MaterialityPolicyDto) : Result<MaterialityPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-011"
            Version = d.Version
            InterpretationCompletenessThreshold = d.InterpretationCompletenessThreshold
            ContinuityMagnitudeThresholdPercent = d.ContinuityMagnitudeThresholdPercent
            HealthEvaluationWindowDays = d.HealthEvaluationWindowDays
            CriticalCompletenessThreshold = d.CriticalCompletenessThreshold
            AtRiskCompletenessThreshold = d.AtRiskCompletenessThreshold
        }

let private toCadenceDto (p: CadencePolicy) : CadencePolicyDto =
    {
        Version = p.Version
        MaxPublicationIntervalHours = p.MaxPublicationInterval.TotalHours
        StalenessWarningThresholdHours = p.StalenessWarningThreshold.TotalHours
    }

let private fromCadenceDto (d: CadencePolicyDto) : Result<CadencePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-012"
            Version = d.Version
            MaxPublicationInterval = TimeSpan.FromHours d.MaxPublicationIntervalHours
            StalenessWarningThreshold = TimeSpan.FromHours d.StalenessWarningThresholdHours
        }

let private toDemandSensingDto (p: DemandSensingPolicy) : DemandSensingPolicyDto =
    {
        Version = p.Version
        SignificantThreshold = p.SignificantThreshold
        CriticalThreshold = p.CriticalThreshold
        NoiseThreshold = p.NoiseThreshold
        CorroborationMinimum = p.CorroborationMinimum
        HighPrioritySignificantThreshold = p.HighPrioritySignificantThreshold
    }

let private fromDemandSensingDto (d: DemandSensingPolicyDto) : Result<DemandSensingPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-031"
            Version = d.Version
            SignificantThreshold = d.SignificantThreshold
            CriticalThreshold = d.CriticalThreshold
            NoiseThreshold = d.NoiseThreshold
            CorroborationMinimum = d.CorroborationMinimum
            HighPrioritySignificantThreshold = d.HighPrioritySignificantThreshold
        }

let private toForecastRefreshTriggerDto (p: ForecastRefreshTriggerPolicy) : ForecastRefreshTriggerPolicyDto =
    {
        Version = p.Version
        ForecastFreshnessThresholdHours = p.ForecastFreshnessThresholdHours
        MinExpectedAccuracyImprovementWape = p.MinExpectedAccuracyImprovementWape
    }

let private fromForecastRefreshTriggerDto
    (d: ForecastRefreshTriggerPolicyDto)
    : Result<ForecastRefreshTriggerPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-032"
            Version = d.Version
            ForecastFreshnessThresholdHours = d.ForecastFreshnessThresholdHours
            MinExpectedAccuracyImprovementWape = d.MinExpectedAccuracyImprovementWape
        }

let private toForecastModelGovernanceDto (p: ForecastModelGovernancePolicy) : ForecastModelGovernancePolicyDto =
    {
        Version = p.Version
        MinWapeImprovementPercentage = p.MinWapeImprovementPercentage
        MinEvaluationPeriods = p.MinEvaluationPeriods
        AllowedChampionModels = p.AllowedChampionModels
    }

let private fromForecastModelGovernanceDto
    (d: ForecastModelGovernancePolicyDto)
    : Result<ForecastModelGovernancePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-017"
            Version = d.Version
            MinWapeImprovementPercentage = d.MinWapeImprovementPercentage
            MinEvaluationPeriods = d.MinEvaluationPeriods
            AllowedChampionModels = d.AllowedChampionModels
        }

let private toUnforecastableSeriesDto (p: UnforecastableSeriesPolicy) : UnforecastableSeriesPolicyDto =
    {
        Version = p.Version
        MinHistoricalPeriods = p.MinHistoricalPeriods
        MaxSparsityZeroPercentage = p.MaxSparsityZeroPercentage
        DefaultFallbackMethod = fallbackToString p.DefaultFallbackMethod
    }

let private fromUnforecastableSeriesDto
    (d: UnforecastableSeriesPolicyDto)
    : Result<UnforecastableSeriesPolicy, string> =
    fallbackFromString d.DefaultFallbackMethod
    |> Result.map(fun method ->
        {
            PolicyId = "PO-D-019"
            Version = d.Version
            MinHistoricalPeriods = d.MinHistoricalPeriods
            MaxSparsityZeroPercentage = d.MaxSparsityZeroPercentage
            DefaultFallbackMethod = method
        })

let private toForecastPublicationGovernanceDto
    (p: ForecastPublicationGovernancePolicy)
    : ForecastPublicationGovernancePolicyDto =
    {
        Version = p.Version
        MinCompletenessPercentage = p.MinCompletenessPercentage
        MinOverallConfidenceIndex = p.MinOverallConfidenceIndex
    }

let private fromForecastPublicationGovernanceDto
    (d: ForecastPublicationGovernancePolicyDto)
    : Result<ForecastPublicationGovernancePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-020"
            Version = d.Version
            MinCompletenessPercentage = d.MinCompletenessPercentage
            MinOverallConfidenceIndex = d.MinOverallConfidenceIndex
        }

let private toForecastOverrideAuthDto
    (p: ForecastOverrideAuthorizationPolicy)
    : ForecastOverrideAuthorizationPolicyDto =
    {
        Version = p.Version
        MaxPlannerDeviationPercentage = p.MaxPlannerDeviationPercentage
        CriticalDeviationThresholdPercentage = p.CriticalDeviationThresholdPercentage
        MinJustificationLength = p.MinJustificationLength
    }

let private fromForecastOverrideAuthDto
    (d: ForecastOverrideAuthorizationPolicyDto)
    : Result<ForecastOverrideAuthorizationPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-022"
            Version = d.Version
            MaxPlannerDeviationPercentage = d.MaxPlannerDeviationPercentage
            CriticalDeviationThresholdPercentage = d.CriticalDeviationThresholdPercentage
            MinJustificationLength = d.MinJustificationLength
        }

let private toForecastModelParamsDto (p: ForecastModelParametersPolicy) : ForecastModelParametersPolicyDto =
    {
        Version = p.Version
        SesAlpha = p.SesAlpha
        HoltWintersAlpha = p.HoltWintersAlpha
        HoltWintersBeta = p.HoltWintersBeta
        HoltWintersGamma = p.HoltWintersGamma
        DefaultSeasonLength = p.DefaultSeasonLength
        PredictionIntervalConfidence = p.PredictionIntervalConfidence
        DefaultZScore = p.DefaultZScore
    }

let private fromForecastModelParamsDto
    (d: ForecastModelParametersPolicyDto)
    : Result<ForecastModelParametersPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-023"
            Version = d.Version
            SesAlpha = d.SesAlpha
            HoltWintersAlpha = d.HoltWintersAlpha
            HoltWintersBeta = d.HoltWintersBeta
            HoltWintersGamma = d.HoltWintersGamma
            DefaultSeasonLength = d.DefaultSeasonLength
            PredictionIntervalConfidence = d.PredictionIntervalConfidence
            DefaultZScore = d.DefaultZScore
        }

let private toSegmentationDto (p: SegmentationPolicy) : SegmentationPolicyDto =
    {
        Version = p.Version
        AbcClassACutoff = p.AbcClassACutoff
        AbcClassBCutoff = p.AbcClassBCutoff
        XyzClassXCutoff = p.XyzClassXCutoff
        XyzClassYCutoff = p.XyzClassYCutoff
        MinimumHistoryPeriods = p.MinimumHistoryPeriods
    }

let private fromSegmentationDto (d: SegmentationPolicyDto) : Result<SegmentationPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-035"
            Version = d.Version
            AbcClassACutoff = d.AbcClassACutoff
            AbcClassBCutoff = d.AbcClassBCutoff
            XyzClassXCutoff = d.XyzClassXCutoff
            XyzClassYCutoff = d.XyzClassYCutoff
            MinimumHistoryPeriods = d.MinimumHistoryPeriods
            PolicyVersion = versionLabel "PO-D-035" d.Version
        }

let private toSegmentationOverrideDto (p: SegmentationOverridePolicy) : SegmentationOverridePolicyDto =
    {
        Version = p.Version
        RequireJustification = p.RequireJustification
        MinimumJustificationLength = p.MinimumJustificationLength
    }

let private fromSegmentationOverrideDto
    (d: SegmentationOverridePolicyDto)
    : Result<SegmentationOverridePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-036"
            Version = d.Version
            RequireJustification = d.RequireJustification
            MinimumJustificationLength = d.MinimumJustificationLength
            PolicyVersion = versionLabel "PO-D-036" d.Version
        }

let private toClassificationDto (p: ClassificationPolicy) : ClassificationPolicyDto =
    {
        Version = p.Version
        IntermittentAdiThreshold = p.IntermittentAdiThreshold
        LumpyCv2Threshold = p.LumpyCv2Threshold
        SeasonalAutocorrelationLag = p.SeasonalAutocorrelationLag
        SeasonalAutocorrelationThreshold = p.SeasonalAutocorrelationThreshold
        TrendPValueThreshold = p.TrendPValueThreshold
        MinimumHistoryDataPoints = p.MinimumHistoryDataPoints
    }

let private fromClassificationDto (d: ClassificationPolicyDto) : Result<ClassificationPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-037"
            PolicyVersion = versionLabel "PO-D-037" d.Version
            Version = d.Version
            IntermittentAdiThreshold = d.IntermittentAdiThreshold
            LumpyCv2Threshold = d.LumpyCv2Threshold
            SeasonalAutocorrelationLag = d.SeasonalAutocorrelationLag
            SeasonalAutocorrelationThreshold = d.SeasonalAutocorrelationThreshold
            TrendPValueThreshold = d.TrendPValueThreshold
            MinimumHistoryDataPoints = d.MinimumHistoryDataPoints
        }

let private toClassificationOverrideDto (p: ClassificationOverridePolicy) : ClassificationOverridePolicyDto =
    {
        Version = p.Version
        AllowPlannerOverride = p.AllowPlannerOverride
        RequireJustification = p.RequireJustification
        AuditRetentionDays = p.AuditRetentionDays
    }

let private fromClassificationOverrideDto
    (d: ClassificationOverridePolicyDto)
    : Result<ClassificationOverridePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-038"
            PolicyVersion = versionLabel "PO-D-038" d.Version
            Version = d.Version
            AllowPlannerOverride = d.AllowPlannerOverride
            RequireJustification = d.RequireJustification
            AuditRetentionDays = d.AuditRetentionDays
        }

let private toPrioritizationDto (p: PrioritizationPolicy) : PrioritizationPolicyDto =
    {
        Version = p.Version
        RevenueWeight = p.RevenueWeight
        StrategyWeight = p.StrategyWeight
        RiskWeight = p.RiskWeight
        ContractualWeight = p.ContractualWeight
        CriticalThreshold = p.CriticalThreshold
        HighThreshold = p.HighThreshold
        MediumThreshold = p.MediumThreshold
        LowThreshold = p.LowThreshold
        MaxRevenueBaseline = p.MaxRevenueBaseline
    }

let private fromPrioritizationDto (d: PrioritizationPolicyDto) : Result<PrioritizationPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-039"
            PolicyVersion = versionLabel "PO-D-039" d.Version
            Version = d.Version
            RevenueWeight = d.RevenueWeight
            StrategyWeight = d.StrategyWeight
            RiskWeight = d.RiskWeight
            ContractualWeight = d.ContractualWeight
            CriticalThreshold = d.CriticalThreshold
            HighThreshold = d.HighThreshold
            MediumThreshold = d.MediumThreshold
            LowThreshold = d.LowThreshold
            MaxRevenueBaseline = d.MaxRevenueBaseline
        }

let private toPrioritizationOverrideDto (p: PrioritizationOverridePolicy) : PrioritizationOverridePolicyDto =
    {
        Version = p.Version
        AllowPlannerOverride = p.AllowPlannerOverride
        RequireJustification = p.RequireJustification
        AuditRetentionDays = p.AuditRetentionDays
    }

let private fromPrioritizationOverrideDto
    (d: PrioritizationOverridePolicyDto)
    : Result<PrioritizationOverridePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-040"
            PolicyVersion = versionLabel "PO-D-040" d.Version
            Version = d.Version
            AllowPlannerOverride = d.AllowPlannerOverride
            RequireJustification = d.RequireJustification
            AuditRetentionDays = d.AuditRetentionDays
        }

let private toForecastMeasurementDto (p: ForecastMeasurementPolicy) : ForecastMeasurementPolicyDto =
    {
        Version = p.Version
        WapeExcellentThreshold = p.WapeExcellentThreshold
        WapeGoodThreshold = p.WapeGoodThreshold
        WapeWarningThreshold = p.WapeWarningThreshold
        BiasExcellentThreshold = p.BiasExcellentThreshold
        BiasGoodThreshold = p.BiasGoodThreshold
        BiasWarningThreshold = p.BiasWarningThreshold
        AccuracyExcellentThreshold = p.AccuracyExcellentThreshold
        AccuracyGoodThreshold = p.AccuracyGoodThreshold
        AccuracyWarningThreshold = p.AccuracyWarningThreshold
        TrackingSignalLimit = p.TrackingSignalLimit
        MinCompletenessThreshold = p.MinCompletenessThreshold
        MinEvaluationPeriodDays = p.MinEvaluationPeriodDays
    }

let private fromForecastMeasurementDto (d: ForecastMeasurementPolicyDto) : Result<ForecastMeasurementPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-041"
            PolicyVersion = versionLabel "PO-D-041" d.Version
            Version = d.Version
            WapeExcellentThreshold = d.WapeExcellentThreshold
            WapeGoodThreshold = d.WapeGoodThreshold
            WapeWarningThreshold = d.WapeWarningThreshold
            BiasExcellentThreshold = d.BiasExcellentThreshold
            BiasGoodThreshold = d.BiasGoodThreshold
            BiasWarningThreshold = d.BiasWarningThreshold
            AccuracyExcellentThreshold = d.AccuracyExcellentThreshold
            AccuracyGoodThreshold = d.AccuracyGoodThreshold
            AccuracyWarningThreshold = d.AccuracyWarningThreshold
            TrackingSignalLimit = d.TrackingSignalLimit
            MinCompletenessThreshold = d.MinCompletenessThreshold
            MinEvaluationPeriodDays = d.MinEvaluationPeriodDays
        }

let private toDemandExceptionEvidenceDto (p: DemandExceptionEvidencePolicy) : DemandExceptionEvidencePolicyDto =
    {
        Version = p.Version
        ForecastBiasCriticalThreshold = p.ForecastBiasCriticalThreshold
        ForecastBiasHighThreshold = p.ForecastBiasHighThreshold
        ForecastBiasMediumThreshold = p.ForecastBiasMediumThreshold
        WapeCriticalThreshold = p.WapeCriticalThreshold
        WapeHighThreshold = p.WapeHighThreshold
        WapeMediumThreshold = p.WapeMediumThreshold
        CompletenessCriticalThreshold = p.CompletenessCriticalThreshold
        CompletenessHighThreshold = p.CompletenessHighThreshold
        CompletenessMediumThreshold = p.CompletenessMediumThreshold
        TrackingSignalCriticalLimit = p.TrackingSignalCriticalLimit
        TrackingSignalHighLimit = p.TrackingSignalHighLimit
        NegativeFvaCriticalThreshold = p.NegativeFvaCriticalThreshold
        NegativeFvaHighThreshold = p.NegativeFvaHighThreshold
        HysteresisRecoveryFactor = p.HysteresisRecoveryFactor
    }

let private fromDemandExceptionEvidenceDto
    (d: DemandExceptionEvidencePolicyDto)
    : Result<DemandExceptionEvidencePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-044"
            PolicyVersion = versionLabel "PO-D-044" d.Version
            Version = d.Version
            ForecastBiasCriticalThreshold = d.ForecastBiasCriticalThreshold
            ForecastBiasHighThreshold = d.ForecastBiasHighThreshold
            ForecastBiasMediumThreshold = d.ForecastBiasMediumThreshold
            WapeCriticalThreshold = d.WapeCriticalThreshold
            WapeHighThreshold = d.WapeHighThreshold
            WapeMediumThreshold = d.WapeMediumThreshold
            CompletenessCriticalThreshold = d.CompletenessCriticalThreshold
            CompletenessHighThreshold = d.CompletenessHighThreshold
            CompletenessMediumThreshold = d.CompletenessMediumThreshold
            TrackingSignalCriticalLimit = d.TrackingSignalCriticalLimit
            TrackingSignalHighLimit = d.TrackingSignalHighLimit
            NegativeFvaCriticalThreshold = d.NegativeFvaCriticalThreshold
            NegativeFvaHighThreshold = d.NegativeFvaHighThreshold
            HysteresisRecoveryFactor = d.HysteresisRecoveryFactor
        }

let private toExplanationGovernanceDto (p: ExplanationGovernancePolicy) : ExplanationGovernancePolicyDto =
    {
        Version = p.Version
        MinimumCompletenessThreshold = p.MinimumCompletenessThreshold
        RequireStructuredReasoningGraph = p.RequireStructuredReasoningGraph
        RequireMultiLevelRenderings = p.RequireMultiLevelRenderings
        RequireFactorWaterfall = p.RequireFactorWaterfall
        RequireAiConsumableJsonLd = p.RequireAiConsumableJsonLd
        DefaultTemplateVersion = p.DefaultTemplateVersion
    }

let private fromExplanationGovernanceDto
    (d: ExplanationGovernancePolicyDto)
    : Result<ExplanationGovernancePolicy, string> =
    Ok
        {
            PolicyId = "PO-D-047"
            PolicyVersion = versionLabel "PO-D-047" d.Version
            Version = d.Version
            MinimumCompletenessThreshold = d.MinimumCompletenessThreshold
            RequireStructuredReasoningGraph = d.RequireStructuredReasoningGraph
            RequireMultiLevelRenderings = d.RequireMultiLevelRenderings
            RequireFactorWaterfall = d.RequireFactorWaterfall
            RequireAiConsumableJsonLd = d.RequireAiConsumableJsonLd
            DefaultTemplateVersion = d.DefaultTemplateVersion
        }

let private toLearningAnalysisDto (p: LearningAnalysisPolicy) : LearningAnalysisPolicyDto =
    {
        Version = p.Version
        MinRecurrencePeriods = p.MinRecurrencePeriods
        MinSampleSize = p.MinSampleSize
        PatternConfidenceHigh = p.PatternConfidenceHigh
        PatternConfidenceMedium = p.PatternConfidenceMedium
        InterventionConfidenceHigh = p.InterventionConfidenceHigh
        InterventionConfidenceMedium = p.InterventionConfidenceMedium
        StatisticalSignificanceThreshold = p.StatisticalSignificanceThreshold
        TrendMinSlopeForDegradation = p.TrendMinSlopeForDegradation
        MaxOverrideNegativeFvaRatio = p.MaxOverrideNegativeFvaRatio
        MinAccuracyLiftForClassification = p.MinAccuracyLiftForClassification
        MaxRecurrentExceptionCount = p.MaxRecurrentExceptionCount
    }

let private fromLearningAnalysisDto (d: LearningAnalysisPolicyDto) : Result<LearningAnalysisPolicy, string> =
    Ok
        {
            PolicyId = "PO-D-048"
            Version = d.Version
            MinRecurrencePeriods = d.MinRecurrencePeriods
            MinSampleSize = d.MinSampleSize
            PatternConfidenceHigh = d.PatternConfidenceHigh
            PatternConfidenceMedium = d.PatternConfidenceMedium
            InterventionConfidenceHigh = d.InterventionConfidenceHigh
            InterventionConfidenceMedium = d.InterventionConfidenceMedium
            StatisticalSignificanceThreshold = d.StatisticalSignificanceThreshold
            TrendMinSlopeForDegradation = d.TrendMinSlopeForDegradation
            MaxOverrideNegativeFvaRatio = d.MaxOverrideNegativeFvaRatio
            MinAccuracyLiftForClassification = d.MinAccuracyLiftForClassification
            MaxRecurrentExceptionCount = d.MaxRecurrentExceptionCount
        }

let private toInterventionModelingDto
    (p: InterventionModelingGovernancePolicy)
    : InterventionModelingGovernancePolicyDto =
    {
        Version = p.Version
        PublicationConfidenceThreshold = p.PublicationConfidenceThreshold
        MinHistoricalPeriodsForElasticity = p.MinHistoricalPeriodsForElasticity
        ModelingApproachPreferenceOrder = p.ModelingApproachPreferenceOrder |> List.map(fun a -> a.AsString)
        MaxTemporalValidityDays = p.MaxTemporalValidityDays
        DefaultPriceElasticity = p.DefaultPriceElasticity
        DefaultPromotionLiftMultiplier = p.DefaultPromotionLiftMultiplier
    }

let private fromInterventionModelingDto
    (d: InterventionModelingGovernancePolicyDto)
    : Result<InterventionModelingGovernancePolicy, string> =
    d.ModelingApproachPreferenceOrder
    |> List.fold
        (fun acc raw ->
            match acc, ModelingApproach.TryFromString raw with
            | Error e, _ -> Error e
            | _, Error e -> Error e
            | Ok xs, Ok m -> Ok(m :: xs))
        (Ok [])
    |> Result.map(fun approaches ->
        {
            PolicyId = "PO-D-050"
            Version = d.Version
            PublicationConfidenceThreshold = d.PublicationConfidenceThreshold
            MinHistoricalPeriodsForElasticity = d.MinHistoricalPeriodsForElasticity
            ModelingApproachPreferenceOrder = List.rev approaches
            MaxTemporalValidityDays = d.MaxTemporalValidityDays
            DefaultPriceElasticity = d.DefaultPriceElasticity
            DefaultPromotionLiftMultiplier = d.DefaultPromotionLiftMultiplier
        })

// =============================================================================
// Initial Catalog & Pure Versioning Helpers (no failwith / silent List.tryLast)
// =============================================================================

let private initTrack (policyId: string) (title: string) (now: DateTimeOffset) (dto: 'T) : PolicyTrack<'T> =
    {
        PolicyId = policyId
        Title = title
        ActiveVersion = 1
        Versions =
            [
                {
                    Version = 1
                    PolicyVersionLabel = versionLabel policyId 1
                    UpdatedAt = now
                    ChangeNote = Some "Initial governed baseline"
                    Policy = dto
                }
            ]
    }

let defaultCatalog (now: DateTimeOffset) : DemandPolicyCatalogDto =
    {
        DataAcceptance =
            initTrack
                "PO-D-001"
                "Demand Data Acceptance Policy"
                now
                (toDataAcceptanceDto DemandDataAcceptancePolicy.defaultPolicy)
        Materiality =
            initTrack
                "PO-D-011"
                "Demand Understanding Materiality & Health Policy"
                now
                (toMaterialityDto defaultMaterialityPolicy)
        Cadence =
            initTrack
                "PO-D-012"
                "Demand Understanding Publication Cadence Policy"
                now
                (toCadenceDto defaultCadencePolicy)
        DemandSensing =
            initTrack "PO-D-031" "Demand Sensing Policy" now (toDemandSensingDto DemandSensingPolicy.defaultPolicy)
        ForecastRefreshTrigger =
            initTrack
                "PO-D-032"
                "Forecast Refresh Trigger Policy"
                now
                (toForecastRefreshTriggerDto ForecastRefreshTriggerPolicy.defaultPolicy)
        ForecastModelGovernance =
            initTrack
                "PO-D-017"
                "Forecast Model Governance Policy"
                now
                (toForecastModelGovernanceDto ForecastModelGovernancePolicy.defaultPolicy)
        UnforecastableSeries =
            initTrack
                "PO-D-019"
                "Unforecastable Series Policy"
                now
                (toUnforecastableSeriesDto UnforecastableSeriesPolicy.defaultPolicy)
        ForecastPublicationGovernance =
            initTrack
                "PO-D-020"
                "Forecast Publication Governance Policy"
                now
                (toForecastPublicationGovernanceDto ForecastPublicationGovernancePolicy.defaultPolicy)
        ForecastOverrideAuthorization =
            initTrack
                "PO-D-022"
                "Forecast Override Authorization Policy"
                now
                (toForecastOverrideAuthDto ForecastOverrideAuthorizationPolicy.defaultPolicy)
        ForecastModelParameters =
            initTrack
                "PO-D-023"
                "Forecast Model Parameters Policy"
                now
                (toForecastModelParamsDto ForecastModelParametersPolicy.defaultPolicy)
        Segmentation =
            initTrack "PO-D-035" "Planning Segmentation Policy" now (toSegmentationDto SegmentationPolicy.defaultPolicy)
        SegmentationOverride =
            initTrack
                "PO-D-036"
                "Segmentation Override Policy"
                now
                (toSegmentationOverrideDto SegmentationOverridePolicy.defaultPolicy)
        Classification =
            initTrack
                "PO-D-037"
                "Demand Behavior Classification Policy"
                now
                (toClassificationDto ClassificationPolicy.defaultPolicy)
        ClassificationOverride =
            initTrack
                "PO-D-038"
                "Classification Override Policy"
                now
                (toClassificationOverrideDto ClassificationOverridePolicy.defaultPolicy)
        Prioritization =
            initTrack
                "PO-D-039"
                "Planning Prioritization Policy"
                now
                (toPrioritizationDto PrioritizationPolicy.defaultPolicy)
        PrioritizationOverride =
            initTrack
                "PO-D-040"
                "Prioritization Override Policy"
                now
                (toPrioritizationOverrideDto PrioritizationOverridePolicy.defaultPolicy)
        ForecastMeasurement =
            initTrack
                "PO-D-041"
                "Forecast Measurement Policy"
                now
                (toForecastMeasurementDto ForecastMeasurementPolicy.defaultPolicy)
        DemandExceptionEvidence =
            initTrack
                "PO-D-044"
                "Demand Exception Evidence Policy"
                now
                (toDemandExceptionEvidenceDto DemandExceptionEvidencePolicy.defaultPolicy)
        ExplanationGovernance =
            initTrack
                "PO-D-047"
                "Explanation Governance Policy"
                now
                (toExplanationGovernanceDto ExplanationGovernancePolicy.defaultPolicy)
        LearningAnalysis =
            initTrack
                "PO-D-048"
                "Learning Analysis Policy"
                now
                (toLearningAnalysisDto LearningAnalysisPolicy.defaultPolicy)
        InterventionModelingGovernance =
            initTrack
                "PO-D-050"
                "Intervention Modeling Governance Policy"
                now
                (toInterventionModelingDto InterventionModelingGovernancePolicy.defaultPolicy)
    }

let private activePolicy (track: PolicyTrack<'T>) : Result<'T, string> =
    if List.isEmpty track.Versions then
        Error $"PolicyTrack '{track.PolicyId}' contains no versions."
    else
        match track.Versions |> List.tryFind(fun e -> e.Version = track.ActiveVersion) with
        | Some entry -> Ok entry.Policy
        | None ->
            Error $"PolicyTrack '{track.PolicyId}' ActiveVersion {track.ActiveVersion} does not exist in Versions."

let private appendVersion
    (setVersion: int -> 'T -> 'T)
    (dto: 'T)
    (track: PolicyTrack<'T>)
    (now: DateTimeOffset)
    (note: string option)
    : PolicyTrack<'T> =
    let maxVer =
        track.Versions
        |> List.map(fun v -> v.Version)
        |> function
            | [] -> 0
            | vs -> List.max vs

    let nextVer = maxVer + 1

    let entry: PolicyVersionEntry<'T> =
        {
            Version = nextVer
            PolicyVersionLabel = versionLabel track.PolicyId nextVer
            UpdatedAt = now
            ChangeNote = note
            Policy = setVersion nextVer dto
        }

    { track with
        ActiveVersion = nextVer
        Versions = track.Versions @ [ entry ]
    }

// =============================================================================
// Applicative Domain Invariant Validation (accumulates all field errors)
// =============================================================================

let private check (field: string) (cond: bool) (msg: string) : Validation<unit, string * string> =
    if cond then Valid() else Invalid [ (field, msg) ]

let private allValid (checks: Validation<unit, string * string> list) : Validation<unit, string * string> =
    checks |> Validation.sequence |> Validation.map Operators.ignore

let validatePayload (payload: DemandPolicyPayload) : Validation<unit, string * string> =
    match payload with
    | UpdateDataAcceptance d ->
        let weightSum = d.CompletenessWeight + d.TimelinessWeight + d.SourceReliabilityWeight + d.ConsistencyWeight

        allValid
            [
                check "MaxDataLatencyMinutes" (d.MaxDataLatencyMinutes > 0) "Must be > 0."
                check
                    "MinSourceReliability"
                    (d.MinSourceReliability >= 0m && d.MinSourceReliability <= 1m)
                    "Must be between 0 and 1."
                check "DuplicateDetectionWindowHours" (d.DuplicateDetectionWindowHours > 0) "Must be > 0."
                check "CompletenessWeight" (d.CompletenessWeight >= 0m) "Cannot be negative."
                check "TimelinessWeight" (d.TimelinessWeight >= 0m) "Cannot be negative."
                check "SourceReliabilityWeight" (d.SourceReliabilityWeight >= 0m) "Cannot be negative."
                check "ConsistencyWeight" (d.ConsistencyWeight >= 0m) "Cannot be negative."
                check
                    "Weights"
                    (abs(weightSum - 1.0m) <= 0.001m)
                    $"Acceptance weights must sum to 1.00 (currently {weightSum:F2})."
            ]

    | UpdateMateriality d ->
        let contCheck =
            match d.ContinuityMagnitudeThresholdPercent with
            | Some pct -> check "ContinuityMagnitudeThresholdPercent" (pct > 0m) "When specified, must be > 0."
            | None -> Valid()

        allValid
            [
                check
                    "InterpretationCompletenessThreshold"
                    (d.InterpretationCompletenessThreshold > 0m && d.InterpretationCompletenessThreshold <= 1m)
                    "Must be in (0, 1]."
                check "HealthEvaluationWindowDays" (d.HealthEvaluationWindowDays >= 1) "Must be >= 1."
                check
                    "CompletenessThresholds"
                    (d.CriticalCompletenessThreshold > 0m
                     && d.CriticalCompletenessThreshold < d.AtRiskCompletenessThreshold
                     && d.AtRiskCompletenessThreshold <= 1m)
                    "Must satisfy 0 < Critical < AtRisk <= 1.0."
                contCheck
            ]

    | UpdateCadence d ->
        allValid
            [
                check "StalenessWarningThresholdHours" (d.StalenessWarningThresholdHours > 0.0) "Must be > 0."
                check
                    "MaxPublicationIntervalHours"
                    (d.MaxPublicationIntervalHours > d.StalenessWarningThresholdHours)
                    "Must exceed StalenessWarningThresholdHours."
            ]

    | UpdateDemandSensing d ->
        allValid
            [
                check "NoiseThreshold" (d.NoiseThreshold >= 0m) "Must be >= 0."
                check "SignificantThreshold" (d.SignificantThreshold > d.NoiseThreshold) "Must exceed NoiseThreshold."
                check
                    "CriticalThreshold"
                    (d.CriticalThreshold > d.SignificantThreshold)
                    "Must exceed SignificantThreshold."
                check
                    "HighPrioritySignificantThreshold"
                    (d.HighPrioritySignificantThreshold > d.NoiseThreshold)
                    "Must exceed NoiseThreshold."
                check "CorroborationMinimum" (d.CorroborationMinimum >= 1) "Must be >= 1."
            ]

    | UpdateForecastRefreshTrigger d ->
        allValid
            [
                check "ForecastFreshnessThresholdHours" (d.ForecastFreshnessThresholdHours >= 0) "Must be >= 0."
                check "MinExpectedAccuracyImprovementWape" (d.MinExpectedAccuracyImprovementWape >= 0m) "Must be >= 0."
            ]

    | UpdateForecastModelGovernance d ->
        let blankModels = d.AllowedChampionModels |> List.exists String.IsNullOrWhiteSpace

        allValid
            [
                check "MinWapeImprovementPercentage" (d.MinWapeImprovementPercentage >= 0m) "Must be >= 0."
                check "MinEvaluationPeriods" (d.MinEvaluationPeriods >= 1) "Must be >= 1."
                check "AllowedChampionModels" (not(List.isEmpty d.AllowedChampionModels)) "Cannot be empty."
                check "AllowedChampionModels" (not blankModels) "Model identifiers cannot be blank."
            ]

    | UpdateUnforecastableSeries d ->
        let methodCheck =
            match fallbackFromString d.DefaultFallbackMethod with
            | Ok _ -> Valid()
            | Error msg -> Invalid [ ("DefaultFallbackMethod", msg) ]

        allValid
            [
                check "MinHistoricalPeriods" (d.MinHistoricalPeriods >= 1) "Must be >= 1."
                check
                    "MaxSparsityZeroPercentage"
                    (d.MaxSparsityZeroPercentage >= 0m && d.MaxSparsityZeroPercentage <= 100m)
                    "Must be in [0, 100]."
                methodCheck
            ]

    | UpdateForecastPublicationGovernance d ->
        allValid
            [
                check
                    "MinCompletenessPercentage"
                    (d.MinCompletenessPercentage >= 0m && d.MinCompletenessPercentage <= 100m)
                    "Must be in [0, 100]."
                check
                    "MinOverallConfidenceIndex"
                    (d.MinOverallConfidenceIndex >= 0m && d.MinOverallConfidenceIndex <= 1m)
                    "Must be in [0, 1]."
            ]

    | UpdateForecastOverrideAuthorization d ->
        allValid
            [
                check "MaxPlannerDeviationPercentage" (d.MaxPlannerDeviationPercentage > 0m) "Must be > 0."
                check
                    "CriticalDeviationThresholdPercentage"
                    (d.CriticalDeviationThresholdPercentage >= d.MaxPlannerDeviationPercentage)
                    "Must be >= MaxPlannerDeviationPercentage."
                check "MinJustificationLength" (d.MinJustificationLength >= 1) "Must be >= 1."
            ]

    | UpdateForecastModelParameters d ->
        allValid
            [
                check "SesAlpha" (d.SesAlpha > 0m && d.SesAlpha <= 1m) "Must be in (0, 1]."
                check "HoltWintersAlpha" (d.HoltWintersAlpha > 0m && d.HoltWintersAlpha <= 1m) "Must be in (0, 1]."
                check "HoltWintersBeta" (d.HoltWintersBeta >= 0m && d.HoltWintersBeta <= 1m) "Must be in [0, 1]."
                check "HoltWintersGamma" (d.HoltWintersGamma >= 0m && d.HoltWintersGamma <= 1m) "Must be in [0, 1]."
                check "DefaultSeasonLength" (d.DefaultSeasonLength >= 1) "Must be >= 1."
                check
                    "PredictionIntervalConfidence"
                    (d.PredictionIntervalConfidence > 0m && d.PredictionIntervalConfidence < 1m)
                    "Must be in (0, 1)."
                check "DefaultZScore" (d.DefaultZScore > 0m) "Must be > 0."
            ]

    | UpdateSegmentation d ->
        allValid
            [
                check
                    "AbcCutoffs"
                    (d.AbcClassACutoff > 0m && d.AbcClassACutoff < d.AbcClassBCutoff && d.AbcClassBCutoff <= 100m)
                    "Must satisfy 0 < ClassA < ClassB <= 100."
                check
                    "XyzCutoffs"
                    (d.XyzClassXCutoff > 0m && d.XyzClassXCutoff < d.XyzClassYCutoff)
                    "Must satisfy 0 < ClassX < ClassY."
                check "MinimumHistoryPeriods" (d.MinimumHistoryPeriods >= 1) "Must be >= 1."
            ]

    | UpdateSegmentationOverride d ->
        check "MinimumJustificationLength" (d.MinimumJustificationLength >= 0) "Must be >= 0."

    | UpdateClassification d ->
        allValid
            [
                check "IntermittentAdiThreshold" (d.IntermittentAdiThreshold > 0m) "Must be > 0."
                check "LumpyCv2Threshold" (d.LumpyCv2Threshold > 0m) "Must be > 0."
                check "SeasonalAutocorrelationLag" (d.SeasonalAutocorrelationLag >= 1) "Must be >= 1."
                check
                    "SeasonalAutocorrelationThreshold"
                    (d.SeasonalAutocorrelationThreshold > 0m && d.SeasonalAutocorrelationThreshold <= 1m)
                    "Must be in (0, 1]."
                check
                    "TrendPValueThreshold"
                    (d.TrendPValueThreshold > 0m && d.TrendPValueThreshold <= 1m)
                    "Must be in (0, 1]."
                check "MinimumHistoryDataPoints" (d.MinimumHistoryDataPoints >= 1) "Must be >= 1."
            ]

    | UpdateClassificationOverride d -> check "AuditRetentionDays" (d.AuditRetentionDays >= 1) "Must be >= 1."

    | UpdatePrioritization d ->
        let weightSum = d.RevenueWeight + d.StrategyWeight + d.RiskWeight + d.ContractualWeight

        allValid
            [
                check "RevenueWeight" (d.RevenueWeight >= 0m) "Cannot be negative."
                check "StrategyWeight" (d.StrategyWeight >= 0m) "Cannot be negative."
                check "RiskWeight" (d.RiskWeight >= 0m) "Cannot be negative."
                check "ContractualWeight" (d.ContractualWeight >= 0m) "Cannot be negative."
                check
                    "Weights"
                    (abs(weightSum - 1.0m) <= 0.001m)
                    $"Prioritization weights must sum to 1.00 (currently {weightSum:F2})."
                check
                    "Thresholds"
                    (d.LowThreshold <= d.MediumThreshold
                     && d.MediumThreshold <= d.HighThreshold
                     && d.HighThreshold <= d.CriticalThreshold)
                    "Must satisfy Low <= Medium <= High <= Critical."
                check "MaxRevenueBaseline" (d.MaxRevenueBaseline > 0m) "Must be > 0."
            ]

    | UpdatePrioritizationOverride d -> check "AuditRetentionDays" (d.AuditRetentionDays >= 1) "Must be >= 1."

    | UpdateForecastMeasurement d ->
        allValid
            [
                check
                    "WapeThresholds"
                    (0m <= d.WapeExcellentThreshold
                     && d.WapeExcellentThreshold <= d.WapeGoodThreshold
                     && d.WapeGoodThreshold <= d.WapeWarningThreshold)
                    "Must satisfy 0 <= Excellent <= Good <= Warning."
                check
                    "BiasThresholds"
                    (0m <= d.BiasExcellentThreshold
                     && d.BiasExcellentThreshold <= d.BiasGoodThreshold
                     && d.BiasGoodThreshold <= d.BiasWarningThreshold)
                    "Must satisfy 0 <= Excellent <= Good <= Warning."
                check
                    "AccuracyThresholds"
                    (d.AccuracyExcellentThreshold >= d.AccuracyGoodThreshold
                     && d.AccuracyGoodThreshold >= d.AccuracyWarningThreshold
                     && d.AccuracyWarningThreshold >= 0m
                     && d.AccuracyExcellentThreshold <= 100m)
                    "Must satisfy 100 >= Excellent >= Good >= Warning >= 0."
                check "TrackingSignalLimit" (d.TrackingSignalLimit > 0m) "Must be > 0."
                check
                    "MinCompletenessThreshold"
                    (d.MinCompletenessThreshold >= 0m && d.MinCompletenessThreshold <= 100m)
                    "Must be in [0, 100]."
                check "MinEvaluationPeriodDays" (d.MinEvaluationPeriodDays >= 1m) "Must be >= 1."
            ]

    | UpdateDemandExceptionEvidence d ->
        allValid
            [
                check
                    "ForecastBiasThresholds"
                    (d.ForecastBiasCriticalThreshold >= d.ForecastBiasHighThreshold
                     && d.ForecastBiasHighThreshold >= d.ForecastBiasMediumThreshold
                     && d.ForecastBiasMediumThreshold >= 0m)
                    "Must satisfy Critical >= High >= Medium >= 0."
                check
                    "WapeThresholds"
                    (d.WapeCriticalThreshold >= d.WapeHighThreshold
                     && d.WapeHighThreshold >= d.WapeMediumThreshold
                     && d.WapeMediumThreshold >= 0m)
                    "Must satisfy Critical >= High >= Medium >= 0."
                check
                    "CompletenessThresholds"
                    (0m <= d.CompletenessCriticalThreshold
                     && d.CompletenessCriticalThreshold <= d.CompletenessHighThreshold
                     && d.CompletenessHighThreshold <= d.CompletenessMediumThreshold
                     && d.CompletenessMediumThreshold <= 100m)
                    "Must satisfy 0 <= Critical <= High <= Medium <= 100."
                check
                    "TrackingSignalLimits"
                    (d.TrackingSignalCriticalLimit >= d.TrackingSignalHighLimit && d.TrackingSignalHighLimit > 0m)
                    "Must satisfy Critical >= High > 0."
                check
                    "NegativeFvaThresholds"
                    (d.NegativeFvaCriticalThreshold <= d.NegativeFvaHighThreshold)
                    "NegativeFvaCriticalThreshold must be <= NegativeFvaHighThreshold."
                check
                    "HysteresisRecoveryFactor"
                    (d.HysteresisRecoveryFactor > 0m && d.HysteresisRecoveryFactor <= 1m)
                    "Must be in (0, 1]."
            ]

    | UpdateExplanationGovernance d ->
        allValid
            [
                check
                    "MinimumCompletenessThreshold"
                    (d.MinimumCompletenessThreshold >= 0m && d.MinimumCompletenessThreshold <= 100m)
                    "Must be in [0, 100]."
                check "DefaultTemplateVersion" (not(String.IsNullOrWhiteSpace d.DefaultTemplateVersion)) "Required."
            ]

    | UpdateLearningAnalysis d ->
        allValid
            [
                check "MinRecurrencePeriods" (d.MinRecurrencePeriods >= 1) "Must be >= 1."
                check "MinSampleSize" (d.MinSampleSize >= 1) "Must be >= 1."
                check "MaxRecurrentExceptionCount" (d.MaxRecurrentExceptionCount >= 1) "Must be >= 1."
                check
                    "PatternConfidence"
                    (0m < d.PatternConfidenceMedium
                     && d.PatternConfidenceMedium < d.PatternConfidenceHigh
                     && d.PatternConfidenceHigh <= 1m)
                    "Must satisfy 0 < Medium < High <= 1.0."
                check
                    "InterventionConfidence"
                    (0m < d.InterventionConfidenceMedium
                     && d.InterventionConfidenceMedium < d.InterventionConfidenceHigh
                     && d.InterventionConfidenceHigh <= 1m)
                    "Must satisfy 0 < Medium < High <= 1.0."
                check
                    "StatisticalSignificanceThreshold"
                    (d.StatisticalSignificanceThreshold > 0m && d.StatisticalSignificanceThreshold <= 1m)
                    "Must be in (0, 1]."
                check
                    "MaxOverrideNegativeFvaRatio"
                    (d.MaxOverrideNegativeFvaRatio >= 0m && d.MaxOverrideNegativeFvaRatio <= 1m)
                    "Must be in [0, 1]."
                check "MinAccuracyLiftForClassification" (d.MinAccuracyLiftForClassification >= 0m) "Must be >= 0."
                check "TrendMinSlopeForDegradation" (d.TrendMinSlopeForDegradation <= 0m) "Must be <= 0."
            ]

    | UpdateInterventionModelingGovernance d ->
        let approachChecks =
            d.ModelingApproachPreferenceOrder
            |> List.mapi(fun i raw ->
                match ModelingApproach.TryFromString raw with
                | Ok _ -> Valid()
                | Error msg -> Invalid [ ($"ModelingApproachPreferenceOrder[{i}]", msg) ])

        allValid(
            [
                check
                    "PublicationConfidenceThreshold"
                    (d.PublicationConfidenceThreshold > 0m && d.PublicationConfidenceThreshold <= 1m)
                    "Must be in (0, 1]."
                check "MinHistoricalPeriodsForElasticity" (d.MinHistoricalPeriodsForElasticity >= 1) "Must be >= 1."
                check "MaxTemporalValidityDays" (d.MaxTemporalValidityDays >= 1) "Must be >= 1."
                check "DefaultPriceElasticity" (d.DefaultPriceElasticity <= 0m) "Price elasticity must be <= 0."
                check "DefaultPromotionLiftMultiplier" (d.DefaultPromotionLiftMultiplier > 0m) "Must be > 0."
                check
                    "ModelingApproachPreferenceOrder"
                    (not(List.isEmpty d.ModelingApproachPreferenceOrder))
                    "Cannot be empty."
            ]
            @ approachChecks
        )

type private ActiveDemandPolicies =
    {
        DataAcceptance: DemandDataAcceptancePolicy
        Materiality: MaterialityPolicy
        Cadence: CadencePolicy
        DemandSensing: DemandSensingPolicy
        ForecastRefreshTrigger: ForecastRefreshTriggerPolicy
        ForecastModelGovernance: ForecastModelGovernancePolicy
        UnforecastableSeries: UnforecastableSeriesPolicy
        ForecastPublicationGovernance: ForecastPublicationGovernancePolicy
        ForecastOverrideAuthorization: ForecastOverrideAuthorizationPolicy
        ForecastModelParameters: ForecastModelParametersPolicy
        Segmentation: SegmentationPolicy
        SegmentationOverride: SegmentationOverridePolicy
        Classification: ClassificationPolicy
        ClassificationOverride: ClassificationOverridePolicy
        Prioritization: PrioritizationPolicy
        PrioritizationOverride: PrioritizationOverridePolicy
        ForecastMeasurement: ForecastMeasurementPolicy
        DemandExceptionEvidence: DemandExceptionEvidencePolicy
        ExplanationGovernance: ExplanationGovernancePolicy
        LearningAnalysis: LearningAnalysisPolicy
        InterventionModelingGovernance: InterventionModelingGovernancePolicy
    }

let private resolveTrack
    (name: string)
    (track: PolicyTrack<'TDto>)
    (mapFn: 'TDto -> Result<'TPolicy, string>)
    : Result<'TPolicy, string list> =
    activePolicy track |> Result.bind mapFn |> Result.mapError(fun e -> [ $"{name}: {e}" ])

let private errorsOf (res: Result<'T, string list>) =
    match res with
    | Ok _ -> []
    | Error es -> es

let private resolveActivePolicies (catalog: DemandPolicyCatalogDto) : Result<ActiveDemandPolicies, string list> =
    let rDataAcceptance = resolveTrack "DataAcceptance" catalog.DataAcceptance fromDataAcceptanceDto
    let rMateriality = resolveTrack "Materiality" catalog.Materiality fromMaterialityDto
    let rCadence = resolveTrack "Cadence" catalog.Cadence fromCadenceDto
    let rDemandSensing = resolveTrack "DemandSensing" catalog.DemandSensing fromDemandSensingDto
    let rRefresh = resolveTrack "ForecastRefreshTrigger" catalog.ForecastRefreshTrigger fromForecastRefreshTriggerDto
    let rModelGov = resolveTrack "ForecastModelGovernance" catalog.ForecastModelGovernance fromForecastModelGovernanceDto
    let rUnforecastable = resolveTrack "UnforecastableSeries" catalog.UnforecastableSeries fromUnforecastableSeriesDto
    let rPubGov = resolveTrack "ForecastPublicationGovernance" catalog.ForecastPublicationGovernance fromForecastPublicationGovernanceDto
    let rOvrAuth = resolveTrack "ForecastOverrideAuthorization" catalog.ForecastOverrideAuthorization fromForecastOverrideAuthDto
    let rModelParams = resolveTrack "ForecastModelParameters" catalog.ForecastModelParameters fromForecastModelParamsDto
    let rSeg = resolveTrack "Segmentation" catalog.Segmentation fromSegmentationDto
    let rSegOvr = resolveTrack "SegmentationOverride" catalog.SegmentationOverride fromSegmentationOverrideDto
    let rCls = resolveTrack "Classification" catalog.Classification fromClassificationDto
    let rClsOvr = resolveTrack "ClassificationOverride" catalog.ClassificationOverride fromClassificationOverrideDto
    let rPri = resolveTrack "Prioritization" catalog.Prioritization fromPrioritizationDto
    let rPriOvr = resolveTrack "PrioritizationOverride" catalog.PrioritizationOverride fromPrioritizationOverrideDto
    let rMeas = resolveTrack "ForecastMeasurement" catalog.ForecastMeasurement fromForecastMeasurementDto
    let rExc = resolveTrack "DemandExceptionEvidence" catalog.DemandExceptionEvidence fromDemandExceptionEvidenceDto
    let rExp = resolveTrack "ExplanationGovernance" catalog.ExplanationGovernance fromExplanationGovernanceDto
    let rLearn = resolveTrack "LearningAnalysis" catalog.LearningAnalysis fromLearningAnalysisDto
    let rInt = resolveTrack "InterventionModelingGovernance" catalog.InterventionModelingGovernance fromInterventionModelingDto

    match
        rDataAcceptance,
        rMateriality,
        rCadence,
        rDemandSensing,
        rRefresh,
        rModelGov,
        rUnforecastable,
        rPubGov,
        rOvrAuth,
        rModelParams,
        rSeg,
        rSegOvr,
        rCls,
        rClsOvr,
        rPri,
        rPriOvr,
        rMeas,
        rExc,
        rExp,
        rLearn,
        rInt
    with
    | Ok da,
      Ok mat,
      Ok cad,
      Ok ds,
      Ok refT,
      Ok mg,
      Ok unf,
      Ok pg,
      Ok oa,
      Ok mp,
      Ok seg,
      Ok segO,
      Ok cls,
      Ok clsO,
      Ok pri,
      Ok priO,
      Ok meas,
      Ok exc,
      Ok exp,
      Ok lrn,
      Ok intv ->
        Ok
            {
                DataAcceptance = da
                Materiality = mat
                Cadence = cad
                DemandSensing = ds
                ForecastRefreshTrigger = refT
                ForecastModelGovernance = mg
                UnforecastableSeries = unf
                ForecastPublicationGovernance = pg
                ForecastOverrideAuthorization = oa
                ForecastModelParameters = mp
                Segmentation = seg
                SegmentationOverride = segO
                Classification = cls
                ClassificationOverride = clsO
                Prioritization = pri
                PrioritizationOverride = priO
                ForecastMeasurement = meas
                DemandExceptionEvidence = exc
                ExplanationGovernance = exp
                LearningAnalysis = lrn
                InterventionModelingGovernance = intv
            }
    | _ ->
        [
            errorsOf rDataAcceptance
            errorsOf rMateriality
            errorsOf rCadence
            errorsOf rDemandSensing
            errorsOf rRefresh
            errorsOf rModelGov
            errorsOf rUnforecastable
            errorsOf rPubGov
            errorsOf rOvrAuth
            errorsOf rModelParams
            errorsOf rSeg
            errorsOf rSegOvr
            errorsOf rCls
            errorsOf rClsOvr
            errorsOf rPri
            errorsOf rPriOvr
            errorsOf rMeas
            errorsOf rExc
            errorsOf rExp
            errorsOf rLearn
            errorsOf rInt
        ]
        |> List.concat
        |> Error

let private applyUpdate
    (catalog: DemandPolicyCatalogDto)
    (payload: DemandPolicyPayload)
    (now: DateTimeOffset)
    (note: string option)
    : DemandPolicyCatalogDto =
    match payload with
    | UpdateDataAcceptance d ->
        { catalog with
            DataAcceptance = appendVersion (fun v x -> { x with Version = v }) d catalog.DataAcceptance now note
        }
    | UpdateMateriality d ->
        { catalog with
            Materiality = appendVersion (fun v x -> { x with Version = v }) d catalog.Materiality now note
        }
    | UpdateCadence d ->
        { catalog with
            Cadence = appendVersion (fun v x -> { x with Version = v }) d catalog.Cadence now note
        }
    | UpdateDemandSensing d ->
        { catalog with
            DemandSensing = appendVersion (fun v x -> { x with Version = v }) d catalog.DemandSensing now note
        }
    | UpdateForecastRefreshTrigger d ->
        { catalog with
            ForecastRefreshTrigger =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ForecastRefreshTrigger now note
        }
    | UpdateForecastModelGovernance d ->
        { catalog with
            ForecastModelGovernance =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ForecastModelGovernance now note
        }
    | UpdateUnforecastableSeries d ->
        { catalog with
            UnforecastableSeries =
                appendVersion (fun v x -> { x with Version = v }) d catalog.UnforecastableSeries now note
        }
    | UpdateForecastPublicationGovernance d ->
        { catalog with
            ForecastPublicationGovernance =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ForecastPublicationGovernance now note
        }
    | UpdateForecastOverrideAuthorization d ->
        { catalog with
            ForecastOverrideAuthorization =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ForecastOverrideAuthorization now note
        }
    | UpdateForecastModelParameters d ->
        { catalog with
            ForecastModelParameters =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ForecastModelParameters now note
        }
    | UpdateSegmentation d ->
        { catalog with
            Segmentation = appendVersion (fun v x -> { x with Version = v }) d catalog.Segmentation now note
        }
    | UpdateSegmentationOverride d ->
        { catalog with
            SegmentationOverride =
                appendVersion (fun v x -> { x with Version = v }) d catalog.SegmentationOverride now note
        }
    | UpdateClassification d ->
        { catalog with
            Classification = appendVersion (fun v x -> { x with Version = v }) d catalog.Classification now note
        }
    | UpdateClassificationOverride d ->
        { catalog with
            ClassificationOverride =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ClassificationOverride now note
        }
    | UpdatePrioritization d ->
        { catalog with
            Prioritization = appendVersion (fun v x -> { x with Version = v }) d catalog.Prioritization now note
        }
    | UpdatePrioritizationOverride d ->
        { catalog with
            PrioritizationOverride =
                appendVersion (fun v x -> { x with Version = v }) d catalog.PrioritizationOverride now note
        }
    | UpdateForecastMeasurement d ->
        { catalog with
            ForecastMeasurement =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ForecastMeasurement now note
        }
    | UpdateDemandExceptionEvidence d ->
        { catalog with
            DemandExceptionEvidence =
                appendVersion (fun v x -> { x with Version = v }) d catalog.DemandExceptionEvidence now note
        }
    | UpdateExplanationGovernance d ->
        { catalog with
            ExplanationGovernance =
                appendVersion (fun v x -> { x with Version = v }) d catalog.ExplanationGovernance now note
        }
    | UpdateLearningAnalysis d ->
        { catalog with
            LearningAnalysis = appendVersion (fun v x -> { x with Version = v }) d catalog.LearningAnalysis now note
        }
    | UpdateInterventionModelingGovernance d ->
        { catalog with
            InterventionModelingGovernance =
                appendVersion (fun v x -> { x with Version = v }) d catalog.InterventionModelingGovernance now note
        }

let private resetPayloadFor (policyId: string) : Result<DemandPolicyPayload, string> =
    match policyId.Trim().ToUpperInvariant() with
    | "PO-D-001" -> Ok(UpdateDataAcceptance(toDataAcceptanceDto DemandDataAcceptancePolicy.defaultPolicy))
    | "PO-D-011" -> Ok(UpdateMateriality(toMaterialityDto defaultMaterialityPolicy))
    | "PO-D-012" -> Ok(UpdateCadence(toCadenceDto defaultCadencePolicy))
    | "PO-D-031" -> Ok(UpdateDemandSensing(toDemandSensingDto DemandSensingPolicy.defaultPolicy))
    | "PO-D-032" ->
        Ok(UpdateForecastRefreshTrigger(toForecastRefreshTriggerDto ForecastRefreshTriggerPolicy.defaultPolicy))
    | "PO-D-017" ->
        Ok(UpdateForecastModelGovernance(toForecastModelGovernanceDto ForecastModelGovernancePolicy.defaultPolicy))
    | "PO-D-019" -> Ok(UpdateUnforecastableSeries(toUnforecastableSeriesDto UnforecastableSeriesPolicy.defaultPolicy))
    | "PO-D-020" ->
        Ok(
            UpdateForecastPublicationGovernance(
                toForecastPublicationGovernanceDto ForecastPublicationGovernancePolicy.defaultPolicy
            )
        )
    | "PO-D-022" ->
        Ok(
            UpdateForecastOverrideAuthorization(
                toForecastOverrideAuthDto ForecastOverrideAuthorizationPolicy.defaultPolicy
            )
        )
    | "PO-D-023" ->
        Ok(UpdateForecastModelParameters(toForecastModelParamsDto ForecastModelParametersPolicy.defaultPolicy))
    | "PO-D-035" -> Ok(UpdateSegmentation(toSegmentationDto SegmentationPolicy.defaultPolicy))
    | "PO-D-036" -> Ok(UpdateSegmentationOverride(toSegmentationOverrideDto SegmentationOverridePolicy.defaultPolicy))
    | "PO-D-037" -> Ok(UpdateClassification(toClassificationDto ClassificationPolicy.defaultPolicy))
    | "PO-D-038" ->
        Ok(UpdateClassificationOverride(toClassificationOverrideDto ClassificationOverridePolicy.defaultPolicy))
    | "PO-D-039" -> Ok(UpdatePrioritization(toPrioritizationDto PrioritizationPolicy.defaultPolicy))
    | "PO-D-040" ->
        Ok(UpdatePrioritizationOverride(toPrioritizationOverrideDto PrioritizationOverridePolicy.defaultPolicy))
    | "PO-D-041" -> Ok(UpdateForecastMeasurement(toForecastMeasurementDto ForecastMeasurementPolicy.defaultPolicy))
    | "PO-D-044" ->
        Ok(UpdateDemandExceptionEvidence(toDemandExceptionEvidenceDto DemandExceptionEvidencePolicy.defaultPolicy))
    | "PO-D-047" ->
        Ok(UpdateExplanationGovernance(toExplanationGovernanceDto ExplanationGovernancePolicy.defaultPolicy))
    | "PO-D-048" -> Ok(UpdateLearningAnalysis(toLearningAnalysisDto LearningAnalysisPolicy.defaultPolicy))
    | "PO-D-050" ->
        Ok(
            UpdateInterventionModelingGovernance(
                toInterventionModelingDto InterventionModelingGovernancePolicy.defaultPolicy
            )
        )
    | other -> Error $"Unknown Demand policy ID '{other}'."

type private StoreMsg =
    | GetCatalog of AsyncReplyChannel<DemandPolicyCatalogDto>
    | GetActivePolicies of AsyncReplyChannel<ActiveDemandPolicies>
    | SavePolicy of SaveDemandPolicyReq * AsyncReplyChannel<Result<DemandPolicyCatalogDto, ApiError>>
    | ResetPolicy of string * AsyncReplyChannel<Result<DemandPolicyCatalogDto, ApiError>>
    | Stop of AsyncReplyChannel<unit>

let private persistCatalog (storage: PolicyStorageOps) (catalog: DemandPolicyCatalogDto) (ct: CancellationToken) =
    let json = JsonSerializer.Serialize(catalog, jsonOptions)
    storage.WriteDocument PolicyDocumentKey json ct

let create
    (storage: PolicyStorageOps)
    (clock: unit -> DateTimeOffset)
    (ct: CancellationToken)
    : TaskResult<DemandPolicyStoreInstance, StartupError> =
    taskResult {
        let! (rawOpt: string option) =
            storage.ReadDocument PolicyDocumentKey ct
            |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure("Demand", pf))

        let! (initialCatalog: DemandPolicyCatalogDto, initialActive: ActiveDemandPolicies) =
            match rawOpt with
            | Some(json: string) ->
                try
                    match box(JsonSerializer.Deserialize<DemandPolicyCatalogDto>(json, jsonOptions)) with
                    | null ->
                        TaskResult.fail(
                            StartupError.InvalidPolicy(
                                "Demand",
                                $"Document '{PolicyDocumentKey}' deserialized to null."
                            )
                        )
                    | parsedObj ->
                        let parsed = unbox<DemandPolicyCatalogDto> parsedObj

                        match resolveActivePolicies parsed with
                        | Ok active -> TaskResult.return'(parsed, active)
                        | Error errs -> TaskResult.fail(StartupError.InvalidPolicy("Demand", String.concat "; " errs))
                with ex ->
                    TaskResult.fail(
                        StartupError.InvalidPolicy("Demand", $"Invalid JSON in '{PolicyDocumentKey}': {ex.Message}")
                    )
            | None ->
                let seeded = defaultCatalog(clock())

                match resolveActivePolicies seeded with
                | Error errs ->
                    TaskResult.fail(StartupError.InvalidPolicy("Demand", String.concat "; " errs))
                | Ok active ->
                    persistCatalog storage seeded ct
                    |> TaskResult.map(fun () -> (seeded, active))
                    |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure("Demand", pf))

        let shutdownCts = new CancellationTokenSource()
        let postGate = obj()
        let mutable isStopped = false
        let mutable stopTaskOpt: Task<unit> option = None
        let mutable currentCatalog: DemandPolicyCatalogDto = initialCatalog
        let mutable currentActive: ActiveDemandPolicies = initialActive

        let groupValidationErrors (errs: (string * string) list) : Map<string, string> =
            errs
            |> List.groupBy fst
            |> List.map(fun (field, items) -> field, items |> List.map snd |> String.concat "; ")
            |> Map.ofList

        let agent =
            MailboxProcessor<StoreMsg>.Start(fun inbox ->
                let applyAndPersist
                    (catalog: DemandPolicyCatalogDto)
                    (active: ActiveDemandPolicies)
                    (payload: DemandPolicyPayload)
                    (note: string option)
                    (ch: AsyncReplyChannel<Result<DemandPolicyCatalogDto, ApiError>>)
                    =
                    async {
                        let updated = applyUpdate catalog payload (clock()) note

                        match resolveActivePolicies updated with
                        | Error errs ->
                            ch.Reply(Error(ApiError.validation(String.concat "; " errs)))
                            return (catalog, active)
                        | Ok nextActive ->
                            match! persistCatalog storage updated shutdownCts.Token |> Async.AwaitTask with
                            | Ok() ->
                                Volatile.Write(&currentCatalog, updated)
                                Volatile.Write(&currentActive, nextActive)
                                ch.Reply(Ok updated)
                                return (updated, nextActive)
                            | Error pf ->
                                ch.Reply(Error(ApiError.infrastructureError pf.Message))
                                return (catalog, active)
                    }

                let rec loop (catalog: DemandPolicyCatalogDto) (active: ActiveDemandPolicies) =
                    async {
                        let! msg = inbox.Receive()

                        match msg with
                        | Stop reply ->
                            shutdownCts.Dispose()
                            reply.Reply()
                            return ()
                        | GetCatalog ch ->
                            ch.Reply catalog
                            return! loop catalog active
                        | GetActivePolicies ch ->
                            ch.Reply active
                            return! loop catalog active
                        | SavePolicy(req, ch) ->
                            try
                                match validatePayload req.Payload with
                                | Invalid errs ->
                                    ch.Reply(Error(ApiError.validationFailed(groupValidationErrors errs)))
                                    return! loop catalog active
                                | Valid() ->
                                    let! nextCatalog, nextActive = applyAndPersist catalog active req.Payload req.ChangeNote ch
                                    return! loop nextCatalog nextActive
                            with ex ->
                                ch.Reply(
                                    Error(
                                        ApiError.infrastructureError $"DemandPolicyStore SavePolicy failed: {ex.Message}"
                                    )
                                )

                                return! loop catalog active
                        | ResetPolicy(policyId, ch) ->
                            try
                                match resetPayloadFor policyId with
                                | Error msg ->
                                    ch.Reply(Error(ApiError.validation msg))
                                    return! loop catalog active
                                | Ok payload ->
                                    let! nextCatalog, nextActive =
                                        applyAndPersist catalog active payload (Some "Reset to governed defaults") ch

                                    return! loop nextCatalog nextActive
                            with ex ->
                                ch.Reply(
                                    Error(
                                        ApiError.infrastructureError $"DemandPolicyStore ResetPolicy failed: {ex.Message}"
                                    )
                                )

                                return! loop catalog active
                    }

                loop initialCatalog initialActive)

        let postWrite
            (buildMsg: AsyncReplyChannel<Result<DemandPolicyCatalogDto, ApiError>> -> StoreMsg)
            : Task<Result<DemandPolicyCatalogDto, ApiError>> =
            lock postGate (fun () ->
                if isStopped then
                    Task.FromResult(Error(ApiError.infrastructureError "DemandPolicyStore has been stopped."))
                else
                    agent.PostAndAsyncReply buildMsg |> Async.StartAsTask)

        // Lock-free immutable snapshot reads avoid mailbox head-of-line blocking and post-stop hangs.
        let getCatalog () : Task<DemandPolicyCatalogDto> = Task.FromResult(Volatile.Read(&currentCatalog))

        let readActive (project: ActiveDemandPolicies -> 'TPolicy) : unit -> Task<'TPolicy> =
            fun () -> Task.FromResult(project(Volatile.Read(&currentActive)))

        let readers: DemandPolicyReaders =
            {
                DataAcceptance = readActive(fun a -> a.DataAcceptance)
                Materiality = readActive(fun a -> a.Materiality)
                Cadence = readActive(fun a -> a.Cadence)
                DemandSensing = readActive(fun a -> a.DemandSensing)
                ForecastRefreshTrigger = readActive(fun a -> a.ForecastRefreshTrigger)
                ForecastModelGovernance = readActive(fun a -> a.ForecastModelGovernance)
                UnforecastableSeries = readActive(fun a -> a.UnforecastableSeries)
                ForecastPublicationGovernance = readActive(fun a -> a.ForecastPublicationGovernance)
                ForecastOverrideAuthorization = readActive(fun a -> a.ForecastOverrideAuthorization)
                ForecastModelParameters = readActive(fun a -> a.ForecastModelParameters)
                Segmentation = readActive(fun a -> a.Segmentation)
                SegmentationOverride = readActive(fun a -> a.SegmentationOverride)
                Classification = readActive(fun a -> a.Classification)
                ClassificationOverride = readActive(fun a -> a.ClassificationOverride)
                Prioritization = readActive(fun a -> a.Prioritization)
                PrioritizationOverride = readActive(fun a -> a.PrioritizationOverride)
                ForecastMeasurement = readActive(fun a -> a.ForecastMeasurement)
                DemandExceptionEvidence = readActive(fun a -> a.DemandExceptionEvidence)
                ExplanationGovernance = readActive(fun a -> a.ExplanationGovernance)
                LearningAnalysis = readActive(fun a -> a.LearningAnalysis)
                InterventionModelingGovernance = readActive(fun a -> a.InterventionModelingGovernance)
            }

        let api: DemandPolicyApi =
            {
                GetCatalog = getCatalog
                SavePolicy = fun req -> postWrite(fun ch -> SavePolicy(req, ch))
                ResetPolicy = fun policyId -> postWrite(fun ch -> ResetPolicy(policyId, ch))
            }

        let stop (_ct: CancellationToken) : Task<unit> =
            lock postGate (fun () ->
                match stopTaskOpt with
                | Some t -> t
                | None ->
                    isStopped <- true
                    shutdownCts.Cancel()
                    let t = agent.PostAndAsyncReply Stop |> Async.StartAsTask
                    stopTaskOpt <- Some t
                    t)

        return
            {
                Readers = readers
                Api = api
                DocumentKey = PolicyDocumentKey
                Stop = stop
            }
    }
