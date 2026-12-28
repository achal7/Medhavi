namespace Medhavi.Demand

open System
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

/// Injective length-prefixed composite key encoding (e.g. "3:ABC|4:ITEM") preventing delimiter collisions.
module private CompositeKey =
    let encode (parts: string list) : string =
        parts
        |> List.map(fun p ->
            let t = if isNull p then "" else p.Trim()
            $"{t.Length}:{t}")
        |> String.concat "|"

type DemandObservationId = private DemandObservationId of string

module DemandObservationId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "DemandObservationId cannot be empty")
        else
            Ok(DemandObservationId(id.Trim()))

    let value (DemandObservationId id) = id

type ForecastPublicationId = private ForecastPublicationId of string

module ForecastPublicationId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace(id) then
            Error(DomainError.validation "ForecastPublicationId cannot be empty")
        else
            Ok(ForecastPublicationId(id.Trim()))

    let value (ForecastPublicationId id) = id

type DemandUnderstandingId = private DemandUnderstandingId of string

module DemandUnderstandingId =
    let create (id: string) =
        if System.String.IsNullOrWhiteSpace(id) then
            Error(Medhavi.Foundation.Failure.DomainError.validation "DemandUnderstandingId cannot be empty")
        else
            Ok(DemandUnderstandingId(id.Trim()))

    let value (DemandUnderstandingId id) = id

type DemandBehaviorAssessmentId = private DemandBehaviorAssessmentId of string

module DemandBehaviorAssessmentId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "DemandBehaviorAssessmentId cannot be empty")
        else
            Ok(DemandBehaviorAssessmentId(id.Trim()))

    let ofItemAndLocation (itemId: Medhavi.SemanticModel.ItemId) (locationId: Medhavi.SemanticModel.LocationId) =
        DemandBehaviorAssessmentId(CompositeKey.encode [ ItemId.value itemId; LocationId.value locationId ])

    let value (DemandBehaviorAssessmentId id) = id

type PlanningClassificationAssignmentId = private PlanningClassificationAssignmentId of string

module PlanningClassificationAssignmentId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "PlanningClassificationAssignmentId cannot be empty")
        else
            Ok(PlanningClassificationAssignmentId(id.Trim()))

    let ofComponents (entityType: string) (entityId: string) (classificationType: string) =
        PlanningClassificationAssignmentId(CompositeKey.encode [ entityType; entityId; classificationType ])

    let value (PlanningClassificationAssignmentId id) = id

type DemandBehaviorAssignmentId = private DemandBehaviorAssignmentId of string

module DemandBehaviorAssignmentId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "DemandBehaviorAssignmentId cannot be empty")
        else
            Ok(DemandBehaviorAssignmentId(id.Trim()))

    let ofComponents
        (itemId: Medhavi.SemanticModel.ItemId)
        (locationId: Medhavi.SemanticModel.LocationId)
        (dimension: string)
        =
        DemandBehaviorAssignmentId(CompositeKey.encode [ ItemId.value itemId; LocationId.value locationId; dimension ])

    let value (DemandBehaviorAssignmentId id) = id

type PlanningPriorityAssignmentId = private PlanningPriorityAssignmentId of string

module PlanningPriorityAssignmentId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "PlanningPriorityAssignmentId cannot be empty")
        else
            Ok(PlanningPriorityAssignmentId(id.Trim()))

    let ofComponents (entityType: string) (entityId: string) =
        PlanningPriorityAssignmentId(CompositeKey.encode [ entityType; entityId ])

    let value (PlanningPriorityAssignmentId id) = id

type ForecastQualityAssessmentId = private ForecastQualityAssessmentId of string

module ForecastQualityAssessmentId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "ForecastQualityAssessmentId cannot be empty")
        else
            Ok(ForecastQualityAssessmentId(id.Trim()))

    let ofComponents (scope: PlanningScopeId) (periodStart: Timestamp) (periodEnd: Timestamp) =
        ForecastQualityAssessmentId(
            CompositeKey.encode [ PlanningScopeId.value scope; (Timestamp.value periodStart).ToString("O"); (Timestamp.value periodEnd).ToString("O") ]
        )

    let value (ForecastQualityAssessmentId id) = id

type DemandExceptionEvidenceId = private DemandExceptionEvidenceId of string

module DemandExceptionEvidenceId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "DemandExceptionEvidenceId cannot be empty")
        else
            Ok(DemandExceptionEvidenceId(id.Trim()))

    let ofComponents (exceptionType: string) (entityType: string) (entityId: string) (scope: PlanningScopeId) =
        DemandExceptionEvidenceId(CompositeKey.encode [ exceptionType; entityType; entityId; PlanningScopeId.value scope ])

    let value (DemandExceptionEvidenceId id) = id

type DemandExplanationId = private DemandExplanationId of string

module DemandExplanationId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "DemandExplanationId cannot be empty")
        else
            Ok(DemandExplanationId(id.Trim()))

    let ofComponents (artifactType: string) (artifactId: string) (version: int) =
        DemandExplanationId(CompositeKey.encode [ artifactType; artifactId; $"v{version}" ])

    let value (DemandExplanationId id) = id

type DemandLearningId = private DemandLearningId of string

module DemandLearningId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "DemandLearningId cannot be empty")
        else
            Ok(DemandLearningId(id.Trim()))

    let ofComponents (scope: PlanningScopeId) (learningType: string) (windowStart: Timestamp) (windowEnd: Timestamp) =
        let startStr = (Timestamp.value windowStart).ToString("yyyyMMdd")
        let endStr = (Timestamp.value windowEnd).ToString("yyyyMMdd")
        DemandLearningId(CompositeKey.encode [ "learning"; PlanningScopeId.value scope; learningType; startStr; endStr ])

    let value (DemandLearningId id) = id

type DemandInterventionImpactId = private DemandInterventionImpactId of string

module DemandInterventionImpactId =
    let create (id: string) =
        if String.IsNullOrWhiteSpace id then
            Error(DomainError.validation "DemandInterventionImpactId cannot be empty")
        else
            Ok(DemandInterventionImpactId(id.Trim()))

    let ofComponents (interventionRef: ScenarioAdjustmentId) (item: ItemId) (location: LocationId) =
        DemandInterventionImpactId(
            CompositeKey.encode [ "impact"; ScenarioAdjustmentId.value interventionRef; ItemId.value item; LocationId.value location ]
        )

    let value (DemandInterventionImpactId id) = id

