module Medhavi.Demand.LearnFromDemand.DemandLearning.ACL

open Medhavi.Common.Validation
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Medhavi.Demand.Helpers
open Model

let private traverseValidation
    (f: 'A -> Validation<'B, DomainError>)
    (items: 'A list)
    : Validation<'B list, DomainError> =
    items
    |> List.fold
        (fun acc item ->
            match acc, f item with
            | Valid xs, Valid x -> Valid(x :: xs)
            | Invalid e1, Invalid e2 -> Invalid(e1 @ e2)
            | Invalid e, Valid _ -> Invalid e
            | Valid _, Invalid e -> Invalid e)
        (Valid [])
    |> map List.rev

let evidenceRefFromDto (dto: EvidenceReferenceDto) : Validation<EvidenceReference, DomainError> =
    let create startTs endTs =
        { ArtifactType = dto.ArtifactType
          ArtifactId = dto.ArtifactId
          PeriodStart = startTs
          PeriodEnd = endTs
          SummaryStatistics = dto.SummaryStatistics }

    create <!> validateTimestamp dto.PeriodStart <*> validateTimestamp dto.PeriodEnd

let opportunityFromDto (dto: ImprovementOpportunityDto) : ImprovementOpportunity =
    { OpportunityId = dto.OpportunityId
      TargetCapability = dto.TargetCapability
      TargetPolicyId = dto.TargetPolicyId
      ProposedParameterChange = dto.ProposedParameterChange
      ExpectedBenefit = dto.ExpectedBenefit
      InterventionConfidence = dto.InterventionConfidence }

/// Translates RecordDemandLearningReq into EstablishLearningCmd using Applicative validation
let toRecordCmd (now: Timestamp) (req: RecordDemandLearningReq) : Validation<EstablishLearningCmd, DomainError> =
    let create learningId scope learningType evidenceList =
        { LearningId = learningId
          Scope = scope
          LearningType = learningType
          LearningStatement = req.LearningStatement
          PatternConfidence = req.PatternConfidence
          InterventionConfidence = req.InterventionConfidence
          SupportingEvidence = evidenceList
          ImprovementOpportunities = req.ImprovementOpportunities |> List.map opportunityFromDto
          PolicyVersion = req.PolicyVersion
          Timestamp = now }

    create <!> validateDemandLearningId req.LearningId
    <*> validatePlanningScopeId req.Scope
    <*> (LearningType.TryFromString req.LearningType |> fromResult)
    <*> traverseValidation evidenceRefFromDto req.SupportingEvidence

/// Translates DeriveDemandLearningsReq into HistoricalDemandEvidenceBundle using Applicative validation
let toEvidenceBundle (req: DeriveDemandLearningsReq) : Validation<HistoricalDemandEvidenceBundle, DomainError> =
    let mapQuality (q: ForecastQualityAssessmentSummaryDto) : Validation<ForecastQualityAssessmentSummary, DomainError> =
        (fun qScope pStart pEnd ->
            { Scope = qScope
              PeriodStart = pStart
              PeriodEnd = pEnd
              Wape = q.Wape
              ForecastBias = q.ForecastBias
              TrackingSignal = q.TrackingSignal
              ForecastAccuracy = q.ForecastAccuracy
              CompletenessScore = q.CompletenessScore })
        <!> validatePlanningScopeId q.Scope
        <*> validateTimestamp q.PeriodStart
        <*> validateTimestamp q.PeriodEnd

    let mapOverride (o: PlannerOverrideSummaryDto) : Validation<PlannerOverrideSummary, DomainError> =
        (fun oScope oTs ->
            { PlannerId = o.PlannerId
              PublicationId = o.PublicationId
              Scope = oScope
              OverriddenAt = oTs
              OriginalValue = o.OriginalValue
              OverrideValue = o.OverrideValue
              ActualValue = o.ActualValue
              ReasonCode = o.ReasonCode })
        <!> validatePlanningScopeId o.Scope
        <*> validateTimestamp o.OverriddenAt

    let mapException (e: DemandExceptionSummaryDto) : Validation<DemandExceptionSummary, DomainError> =
        (fun eScope dTs ->
            { ExceptionType = e.ExceptionType
              EntityType = e.EntityType
              EntityId = e.EntityId
              Scope = eScope
              Severity = e.Severity
              TriggeringMetric = e.TriggeringMetric
              MetricValue = e.MetricValue
              ThresholdValue = e.ThresholdValue
              DetectedAt = dTs })
        <!> validatePlanningScopeId e.Scope
        <*> validateTimestamp e.DetectedAt

    let mapClassification (c: ClassificationChangeSummaryDto) : Validation<ClassificationChangeSummary, DomainError> =
        (fun cScope cTs ->
            { EntityType = c.EntityType
              EntityId = c.EntityId
              Scope = cScope
              Scheme = c.Scheme
              PreviousClassification = c.PreviousClassification
              NewClassification = c.NewClassification
              ChangedAt = cTs })
        <!> validatePlanningScopeId c.Scope
        <*> validateTimestamp c.ChangedAt

    let create scope startTs endTs qualities overrides exceptions classifications =
        { Scope = scope
          WindowStart = startTs
          WindowEnd = endTs
          QualityAssessments = qualities
          PlannerOverrides = overrides
          DemandExceptions = exceptions
          ClassificationChanges = classifications }

    create <!> validatePlanningScopeId req.Scope
    <*> validateTimestamp req.WindowStart
    <*> validateTimestamp req.WindowEnd
    <*> traverseValidation mapQuality req.EvidenceBundle.QualityAssessments
    <*> traverseValidation mapOverride req.EvidenceBundle.PlannerOverrides
    <*> traverseValidation mapException req.EvidenceBundle.DemandExceptions
    <*> traverseValidation mapClassification req.EvidenceBundle.ClassificationChanges

/// Maps DemandLearningEvent to ARS enterprise event identifier
let toArsEventId: DemandLearningEvent -> string =
    function
    | DemandLearningEstablished _ -> ArsIdentifiers.EnterpriseEvents.demandLearningEstablished.Id
