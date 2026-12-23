/// BW-S-090 / FS-S-090 — Evaluate Supply Quality Workflow
/// Traces to: CR-S-022, BW-S-090, FS-S-090
module Medhavi.Supply.EvaluateSupplyQuality.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Supply
open Medhavi.Supply
open Medhavi.Supply.ArsIdentifiers

type EvaluateSupplyQualityWorkflowDependencies =
    { Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultEvaluationPeriodId: string
      DefaultPlanningHorizon: string }

/// FS-S-090 / BW-S-090: Senses Supply Understanding Published notifications & triggers quality assessment
let createQualityEvaluationWorkflow
    (deps: EvaluateSupplyQualityWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let scopeId = envelope.AggregateId
            if not (String.IsNullOrWhiteSpace scopeId) then
                let req : EvaluateSupplyQualityReq =
                    { PlanningScopeId = scopeId
                      PlanningHorizon = deps.DefaultPlanningHorizon
                      EvaluationPeriodId = deps.DefaultEvaluationPeriodId
                      ForceMajeureDeclared = false
                      StrategicInvestmentNotes = None }

                match! deps.Apis.Evaluate req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            else
                return Ok()
        }

    let filter =
        [ BusinessNotifications.supplyUnderstandingPublished.Id
          EnterpriseEvents.supplyUnderstandingPublished.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-090 Notification Node: Dispatches BN-S-090 strictly after EV-S-090 exists
let createNotificationNodeWorkflow
    (deps: EvaluateSupplyQualityWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = EnterpriseEvents.supplyQualityAssessmentPublished.Id then
                let notif: SupplyQualityAssessmentPublishedNotificationDto =
                    { NotificationId = Guid.NewGuid().ToString()
                      EventId = EnterpriseEvents.supplyQualityAssessmentPublished.Id
                      PlanningScopeId = envelope.AggregateId
                      PlanningHorizon = deps.DefaultPlanningHorizon
                      EvaluationPeriodId = deps.DefaultEvaluationPeriodId
                      VersionNumber = int envelope.OccurrenceNumber
                      OverallClassification = "Acceptable"
                      OverallScore = 1.0m
                      OverallConfidence = "High"
                      DimensionScores = Map.empty
                      ConfidencePerDimension = Map.empty
                      IssueCountsPerDimension = Map.empty
                      PublicationFlags = []
                      Timestamp = envelope.CreatedUtc }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        BusinessNotifications.supplyQualityAssessmentPublishedNotification.Id
                        Capabilities.evaluateSupplyQuality.Id
                        "SupplyQualityAssessment"
                        envelope.AggregateId
                        notif
            else
                return Ok()
        }

    let filter =
        [ EnterpriseEvents.supplyQualityAssessmentPublished.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
