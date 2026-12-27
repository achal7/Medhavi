/// CA-S-011 Detect Supply Exceptions Workflows
/// Traces to: BW-S-100, FS-S-100
module Medhavi.Supply.DetectSupplyExceptions.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Supply
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply
open Medhavi.Supply.ArsIdentifiers
open Medhavi.Supply.DetectSupplyExceptions.SupplyExceptionAssessment.Policies

type DetectSupplyExceptionsWorkflowDependencies =
    { Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultScopeId: string }

/// BW-S-100 / FS-S-100: Workflow evaluating supply exceptions when supply changes are updated (BN-S-080 / EV-S-080)
let createSupplyChangeExceptionWorkflow
    (deps: DetectSupplyExceptionsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let scopeRes =
                if envelope.EventType = BusinessNotifications.supplyChangeAssessmentUpdatedNotification.Id then
                    match Medhavi.Foundation.Codec.json<SupplyChangeAssessmentUpdatedNotification>.Decode envelope.DataJson with
                    | Ok notif -> Ok(PlanningScopeId.value notif.PlanningScopeId)
                    | Error err ->
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-S-011.BN-S-080:{envelope.EventId}: {err}"
                            )
                        )
                elif envelope.EventType = EnterpriseEvents.supplyChangeAssessmentUpdated.Id then
                    match
                        Medhavi.Foundation.Codec.json<
                            SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeEvent
                         >
                            .Decode
                            envelope.DataJson
                    with
                    | Ok(SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentCreated agg)
                    | Ok(SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentUpdated(agg, _))
                    | Ok(SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentArchived(agg, _)) ->
                        Ok(PlanningScopeId.value agg.PlanningScopeId)
                    | Error err ->
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-S-011.EV-S-080:{envelope.EventId}: {err}"
                            )
                        )
                else
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization
                                $"CA-S-011: unexpected event type '{envelope.EventType}' on supply change exception workflow."
                        )
                    )

            match scopeRes with
            | Error err -> return Error err
            | Ok scopeId ->
                let req: EvaluateSupplyExceptionReq =
                    { GovernedPolicyReference = defaultPolicy.PolicyId
                      ScopeEntityType = "PlanningScope"
                      ScopeEntityId = scopeId
                      PlanningScopeId = scopeId
                      ExceptionType = "SupplyDisruption"
                      TriggeringEvidence = [ sprintf "Supply change event %s" envelope.EventType ]
                      EvaluationTimestamp = DateTimeOffset.UtcNow }

                match! deps.Apis.Exceptions.EvaluateException req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
        }

    let filter =
        [ BusinessNotifications.supplyChangeAssessmentUpdatedNotification.Id
          EnterpriseEvents.supplyChangeAssessmentUpdated.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-100 / FS-S-100: Workflow evaluating supply exceptions when quality assessments are published (BN-S-090 / EV-S-090)
let createSupplyQualityExceptionWorkflow
    (deps: DetectSupplyExceptionsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let scopeId =
                if String.IsNullOrWhiteSpace envelope.AggregateId then deps.DefaultScopeId
                else envelope.AggregateId

            let req: EvaluateSupplyExceptionReq =
                { GovernedPolicyReference = defaultPolicy.PolicyId
                  ScopeEntityType = "PlanningScope"
                  ScopeEntityId = scopeId
                  PlanningScopeId = scopeId
                  ExceptionType = "ServicePolicyViolation"
                  TriggeringEvidence = [ sprintf "Supply quality event %s" envelope.EventType ]
                  EvaluationTimestamp = DateTimeOffset.UtcNow }

            match! deps.Apis.Exceptions.EvaluateException req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let filter =
        [ BusinessNotifications.supplyQualityAssessmentPublishedNotification.Id
          EnterpriseEvents.supplyQualityAssessmentPublished.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-100 / FS-S-100: Workflow evaluating supply exceptions on operational position changes (BN-S-020, BN-S-030, BN-S-040)
let createOperationalPositionExceptionWorkflow
    (deps: DetectSupplyExceptionsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let scopeId =
                if String.IsNullOrWhiteSpace envelope.AggregateId then deps.DefaultScopeId
                else envelope.AggregateId

            let exType =
                if envelope.EventType = BusinessNotifications.inventoryPositionAssessmentChanged.Id then "InventoryPolicyViolation"
                elif envelope.EventType = BusinessNotifications.capacityPositionAssessmentChanged.Id then "CapacityPolicyViolation"
                elif envelope.EventType = BusinessNotifications.supplierCommitmentChanged.Id then "SupplierCollaborationBreach"
                else "EmergingRisk"

            let req: EvaluateSupplyExceptionReq =
                { GovernedPolicyReference = defaultPolicy.PolicyId
                  ScopeEntityType = "PlanningScope"
                  ScopeEntityId = scopeId
                  PlanningScopeId = scopeId
                  ExceptionType = exType
                  TriggeringEvidence = [ sprintf "Operational position event %s" envelope.EventType ]
                  EvaluationTimestamp = DateTimeOffset.UtcNow }

            match! deps.Apis.Exceptions.EvaluateException req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let filter =
        [ BusinessNotifications.inventoryPositionAssessmentChanged.Id
          BusinessNotifications.capacityPositionAssessmentChanged.Id
          BusinessNotifications.supplierCommitmentChanged.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-100 / FS-S-100: Workflow aligning local exceptions on Core enterprise exception events (BN-C-002, BN-C-003)
let createEnterpriseCoreExceptionWorkflow
    (deps: DetectSupplyExceptionsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let scopeId =
                if String.IsNullOrWhiteSpace envelope.AggregateId then deps.DefaultScopeId
                else envelope.AggregateId

            let req: EvaluateSupplyExceptionReq =
                { GovernedPolicyReference = defaultPolicy.PolicyId
                  ScopeEntityType = "PlanningScope"
                  ScopeEntityId = scopeId
                  PlanningScopeId = scopeId
                  ExceptionType = "ExternalEvent"
                  TriggeringEvidence = [ sprintf "Core Enterprise Exception signal %s" envelope.EventType ]
                  EvaluationTimestamp = DateTimeOffset.UtcNow }

            match! deps.Apis.Exceptions.EvaluateException req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let filter =
        [ ExternalNotifications.enterpriseExceptionActive.Id
          ExternalNotifications.enterpriseExceptionResolved.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-100 Notification Node: Dispatches BN-S-100, BN-S-101, BN-S-102 strictly after events exist
let createNotificationNodeWorkflow
    (deps: DetectSupplyExceptionsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = EnterpriseEvents.supplyExceptionAssessmentUpdated.Id then
                let notif: SupplyExceptionAssessmentUpdatedNotification =
                    { ExceptionIdentifier = envelope.AggregateId
                      ExceptionType = "SupplyDisruption"
                      GovernedPolicyReference = defaultPolicy.PolicyId
                      ExceptionScope = $"PlanningScope:%s{envelope.AggregateId}"
                      LifecycleState = "Active"
                      BusinessImpact = "Major"
                      Urgency = "High"
                      ExceptionHorizon = "ShortTerm"
                      ChangeDescription = "Supply exception assessment updated"
                      PublicationTimestamp = envelope.CreatedUtc }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        BusinessNotifications.supplyExceptionAssessmentUpdatedNotification.Id
                        Capabilities.detectSupplyExceptions.Id
                        "SupplyExceptionAssessment"
                        envelope.AggregateId
                        notif
            elif envelope.EventType = EnterpriseEvents.supplyExceptionDetectionEvidenceProduced.Id then
                let notif: SupplyExceptionDetectionEvidenceNotification =
                    { EvidenceIdentifier = Guid.NewGuid().ToString()
                      ConstraintReference = defaultPolicy.PolicyId
                      AffectedScopeType = "PlanningScope"
                      AffectedScopeIdentifier = envelope.AggregateId
                      ExceptionClassification = "SupplyDisruption"
                      BusinessImpact = "Major"
                      Urgency = "High"
                      TriggeringEvidence = "Authoritative enterprise exception detection evidence"
                      SupplyExceptionIdentifier = envelope.AggregateId
                      PublicationTimestamp = envelope.CreatedUtc }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        BusinessNotifications.supplyExceptionDetectionEvidenceNotification.Id
                        Capabilities.detectSupplyExceptions.Id
                        "SupplyExceptionAssessment"
                        envelope.AggregateId
                        notif
            elif envelope.EventType = EnterpriseEvents.supplyExceptionResolutionEvidenceProduced.Id then
                let notif: SupplyExceptionResolutionEvidenceNotification =
                    { ResolutionIdentifier = Guid.NewGuid().ToString()
                      ConstraintReference = defaultPolicy.PolicyId
                      AffectedScopeType = "PlanningScope"
                      AffectedScopeIdentifier = envelope.AggregateId
                      ResolutionEvidence = "Supply exception resolved per governed criteria"
                      SupplyExceptionIdentifier = envelope.AggregateId
                      ResolutionTimestamp = envelope.CreatedUtc }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        BusinessNotifications.supplyExceptionResolutionEvidenceNotification.Id
                        Capabilities.detectSupplyExceptions.Id
                        "SupplyExceptionAssessment"
                        envelope.AggregateId
                        notif
            else
                return Ok()
        }

    let filter =
        [ EnterpriseEvents.supplyExceptionAssessmentUpdated.Id
          EnterpriseEvents.supplyExceptionDetectionEvidenceProduced.Id
          EnterpriseEvents.supplyExceptionResolutionEvidenceProduced.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
