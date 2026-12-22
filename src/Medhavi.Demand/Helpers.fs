module Medhavi.Demand.Helpers

open Medhavi.Common.Validation
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Demand

let mapSemanticValidationToDomainError (failure: SemanticValidationError) : DomainError =
    match failure with
    | SemanticValidationError.EmptyRequiredField(objectName, fieldName) ->
        DomainError.validation($"{objectName} {fieldName} cannot be empty")
    | SemanticValidationError.NonUtcTimestamp(fieldName) -> DomainError.validation($"{fieldName} must be UTC")
    | SemanticValidationError.NegativeQuantity(fieldName) -> DomainError.validation($"{fieldName} cannot be negative")
    | SemanticValidationError.NonPositiveQuantity(fieldName) ->
        DomainError.validation($"{fieldName} cannot be zero or negative")
    | SemanticValidationError.NegativeDuration(fieldName) -> DomainError.validation($"{fieldName} cannot be negative")
    | SemanticValidationError.InvalidPercentage(objectName, fieldName) ->
        DomainError.validation($"{fieldName} must be between 0 and 100")
    | SemanticValidationError.DuplicateValue(objectName, fieldName) ->
        DomainError.validation($"{objectName} {fieldName} cannot be duplicated")
    | SemanticValidationError.InvalidWindow(message) -> DomainError.validation(message)
    | SemanticValidationError.InvariantViolation(objectName, message) -> DomainError.validation(message)
    | SemanticValidationError.EmptyIdentifier message -> DomainError.validation message
    | SemanticValidationError.InvalidCompositeIdentity(message) -> DomainError.validation(message)
    | SemanticValidationError.InvalidLifecycleTransition(message) -> DomainError.validation(message)

let validateDemandId demandId =
    DemandId.create demandId |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validateCustomerId customer =
    match customer with
    | None -> Valid None
    | Some c ->
        CustomerId.create c |> Result.mapError mapSemanticValidationToDomainError |> Result.map Some |> fromResult

let validateQuantity quantity =
    Quantity.create quantity |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validateItemId itemId = ItemId.create itemId |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validateLocationId locationId =
    LocationId.create locationId |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validateQty quantity = Quantity.create quantity |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validatePlanningScopeId scopeId =
    PlanningScopeId.create scopeId |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validateTimestamp timestamp =
    Timestamp.create timestamp |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validateVocabularyEntryId vid =
    VocabularyEntryId.create vid |> Result.mapError mapSemanticValidationToDomainError |> fromResult

let validateForecastPublicationId pubId = ForecastPublicationId.create pubId |> fromResult

let validatePlanningClassificationAssignmentId id = PlanningClassificationAssignmentId.create id |> fromResult

let validateDemandBehaviorAssignmentId id = DemandBehaviorAssignmentId.create id |> fromResult

let validatePlanningPriorityAssignmentId id = PlanningPriorityAssignmentId.create id |> fromResult

let validateForecastQualityAssessmentId id = ForecastQualityAssessmentId.create id |> fromResult

let validateDemandExceptionEvidenceId id = DemandExceptionEvidenceId.create id |> fromResult

let validateDemandExplanationId id = DemandExplanationId.create id |> fromResult

let validateDemandLearningId id = DemandLearningId.create id |> fromResult

let validateScenarioAdjustmentId id = ScenarioAdjustmentId.create id |> fromResult

let validateDemandInterventionImpactId id = DemandInterventionImpactId.create id |> fromResult
