/// Anti-Corruption Layer (ACL) for Demand Exception Evidence
/// Uses Applicative validation combinators and shared Helpers
module Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.ACL

open Medhavi.Common.Validation
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Medhavi.Demand.Helpers
open Model
open Medhavi.Foundation.Validations

/// Translates EvaluateDemandExceptionReq into EvaluateDemandExceptionCmd
let toEvaluateCmd (now: Timestamp) (req: EvaluateDemandExceptionReq) : Validation<EvaluateDemandExceptionCmd, DomainError> =
    let create (scope: PlanningScopeId) (entityType: string) (entityId: string) (excType: DemandExceptionType) =
        let id = DemandExceptionEvidenceId.ofComponents excType.AsString entityType entityId scope

        { EvidenceId = id
          Scope = scope
          PlanningEntityType = entityType
          PlanningEntityId = entityId
          ExceptionType = excType
          TriggeringMetric = req.TriggeringMetric
          MetricValue = req.MetricValue
          HistoricalValues = req.HistoricalValues |> Option.defaultValue []
          EvaluationTime = now }

    create <!> validatePlanningScopeId req.ScopeId
    <*> required "EntityType" req.EntityType
    <*> required "EntityId" req.EntityId
    <*> (DemandExceptionType.FromString req.ExceptionType |> fromResult)

/// Maps DemandExceptionEvent to ARS enterprise event identifier
let toArsEventId: DemandExceptionEvent -> string =
    function
    | DemandExceptionDetected _
    | DemandExceptionResolved _
    | DemandExceptionNoEvidence _ -> ArsIdentifiers.EnterpriseEvents.demandExceptionEvidenceEvaluated.Id
