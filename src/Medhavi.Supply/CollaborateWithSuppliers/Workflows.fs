namespace Medhavi.Supply.CollaborateWithSuppliers

open System
open System.Threading
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Supply

type CollaborateWithSuppliersWorkflowDependencies =
    { Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultSupplierId: string
      DefaultItemId: string
      DefaultScopeId: string
      DefaultPeriodId: string }

/// CA-S-005 Collaborate with Suppliers Workflows
/// Traces to: BW-S-050, BW-S-051, FS-S-050, FS-S-051
module Workflows =

    /// FS-S-050 / BW-S-050: Supplier commitment collaboration workflow
    /// Subscribes strictly to commitment changes (BN-S-040) to maintain commitment assessments
    let createCommitmentCollaborationWorkflow
        (deps: CollaborateWithSuppliersWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                if envelope.EventType = ArsIdentifiers.BusinessNotifications.supplierCommitmentChanged.Id then
                    match Medhavi.Foundation.Codec.json<SupplierCommitmentChangedNotification>.Decode envelope.DataJson with
                    | Ok notif ->
                        let req: UpdateSupplierCommitmentAssessmentReq =
                            { SupplierId = notif.SupplierId
                              AssessmentTimestamp = envelope.CreatedUtc }

                        match! deps.Apis.Assessment.Update req with
                        | Ok _ -> return Ok()
                        | Error err ->
                            return Error err
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-005.BN-S-040:{envelope.EventId}: {decodeErr}"))
                else
                    return Ok()
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplierCommitmentChanged.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-051 / BW-S-051: Supplier collaboration health cadence workflow
    /// Subscribes to commitment assessment changes (BN-S-041)
    let createHealthCadenceWorkflow
        (deps: CollaborateWithSuppliersWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let req: PublishSupplierCollaborationHealthAssessmentReq = { AssessmentScopeId = deps.DefaultScopeId; EvaluationPeriod = deps.DefaultPeriodId; PublicationTimestamp = envelope.CreatedUtc }

                match! deps.Apis.Health.Publish req with
                | Ok _ -> return Ok()
                | Error err ->
                    return Error err
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplierCommitmentAssessmentChanged.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// BW-S-050 / BW-S-051 Notification Node: Dispatches BN-S-040, BN-S-041, BN-S-042 strictly after events exist
    let createNotificationNodeWorkflow
        (deps: CollaborateWithSuppliersWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                if envelope.EventType = ArsIdentifiers.EnterpriseEvents.supplierCommitmentChanged.Id then
                    match Medhavi.Foundation.Codec.json<SupplierCommitment.Model.SupplierCommitmentEvent>.Decode envelope.DataJson with
                    | Ok (SupplierCommitment.Model.SupplierCommitmentChanged(commitment, childEvent, previousStateOpt)) ->
                        let toNotifState = function
                            | SupplierCommitment.Model.SupplierCommitmentState.Proposed -> SupplierCommitmentState.Proposed
                            | SupplierCommitment.Model.SupplierCommitmentState.Acknowledged -> SupplierCommitmentState.Acknowledged
                            | SupplierCommitment.Model.SupplierCommitmentState.Committed -> SupplierCommitmentState.Committed
                            | SupplierCommitment.Model.SupplierCommitmentState.PartiallyCommitted -> SupplierCommitmentState.PartiallyCommitted
                            | SupplierCommitment.Model.SupplierCommitmentState.Rejected -> SupplierCommitmentState.Rejected
                            | SupplierCommitment.Model.SupplierCommitmentState.AlternativeProposed -> SupplierCommitmentState.AlternativeProposed
                            | SupplierCommitment.Model.SupplierCommitmentState.Confirmed -> SupplierCommitmentState.Confirmed

                        let notifState = toNotifState commitment.CurrentState
                        let prevNotifState = previousStateOpt |> Option.map toNotifState |> Option.defaultValue notifState

                        let notifConfidence =
                            match commitment.Confidence with
                            | SupplierCommitment.Model.CommitmentConfidenceLevel.Firm -> CommitmentConfidenceLevel.Firm
                            | SupplierCommitment.Model.CommitmentConfidenceLevel.Conditional -> CommitmentConfidenceLevel.Conditional
                            | SupplierCommitment.Model.CommitmentConfidenceLevel.Tentative -> CommitmentConfidenceLevel.Tentative
                            | SupplierCommitment.Model.CommitmentConfidenceLevel.Estimated -> CommitmentConfidenceLevel.Estimated

                        let notif: SupplierCommitmentChangedNotification =
                            { SupplierId = SupplierId.value commitment.SupplierId
                              ItemId = ItemId.value commitment.ItemId
                              RequiredDate = Timestamp.value commitment.RequiredDate
                              PreviousState = prevNotifState
                              NewState = notifState
                              CommittedQuantity = commitment.CommittedQuantity |> Option.map Quantity.value
                              CommittedDate = commitment.CommittedDate |> Option.map Timestamp.value
                              Confidence = notifConfidence
                              SequenceNumber = childEvent.SequenceNumber }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.supplierCommitmentChanged.Id
                                ArsIdentifiers.Capabilities.collaborateWithSuppliers.Id
                                ArsIdentifiers.SemanticObjects.supplierCommitment.Id
                                envelope.AggregateId
                                notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-005.SupplierCommitmentChanged:{envelope.EventId}: {decodeErr}"))

                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.supplierCommitmentAssessmentChanged.Id then
                    match Medhavi.Foundation.Codec.json<SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentEvent>.Decode envelope.DataJson with
                    | Ok (SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentChanged(assessment, _)) ->
                        let notif: SupplierCommitmentAssessmentChangedNotification =
                            { SupplierId = SupplierId.value assessment.SupplierId
                              EvaluationPeriod = deps.DefaultPeriodId
                              CommitmentReliabilityScore = assessment.OnTimeDeliveryRate
                              CommitmentRiskScore = 1.0m - assessment.QuantityFulfillmentRate
                              AssessmentState = sprintf "%A" assessment.State
                              AuthoritativeHealthState = sprintf "%A" assessment.AuthoritativeHealthState }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.supplierCommitmentAssessmentChanged.Id
                                ArsIdentifiers.Capabilities.collaborateWithSuppliers.Id
                                ArsIdentifiers.SemanticObjects.supplierCommitmentAssessment.Id
                                envelope.AggregateId
                                notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-005.SupplierCommitmentAssessmentChanged:{envelope.EventId}: {decodeErr}"))

                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.supplierCollaborationHealthAssessmentPublished.Id then
                    match Medhavi.Foundation.Codec.json<SupplierCollaborationHealth.Model.SupplierCollaborationHealthEvent>.Decode envelope.DataJson with
                    | Ok (SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessmentPublished(assessment, ver, _)) ->
                        match assessment.Versions |> List.tryFind (fun v -> v.VersionNumber = ver) with
                        | None ->
                            return
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"CA-S-005.SupplierCollaborationHealthAssessmentPublished:{envelope.EventId}: version {ver} missing from assessment '{envelope.AggregateId}'."
                                    )
                                )
                        | Some v ->
                            let notif: SupplierCollaborationHealthAssessmentPublishedNotification =
                                { AssessmentScopeId = PlanningScopeId.value assessment.AssessmentScopeId
                                  EvaluationPeriod = EvaluationPeriodId.value assessment.EvaluationPeriodId
                                  VersionNumber = ver
                                  AssessmentVersionId = envelope.AggregateId
                                  PublicationTimestamp = envelope.CreatedUtc
                                  PublicationOutcome = string v.OverallPublicationOutcome
                                  SupplierCount = v.SupplierClassifications.Length }

                            return!
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.supplierCollaborationHealthAssessmentPublished.Id
                                    ArsIdentifiers.Capabilities.collaborateWithSuppliers.Id
                                    ArsIdentifiers.SemanticObjects.supplierCollaborationHealthAssessment.Id
                                    envelope.AggregateId
                                    notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-005.SupplierCollaborationHealthAssessmentPublished:{envelope.EventId}: {decodeErr}"))
                else
                    return Ok()
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.supplierCommitmentChanged.Id
              ArsIdentifiers.EnterpriseEvents.supplierCommitmentAssessmentChanged.Id
              ArsIdentifiers.EnterpriseEvents.supplierCollaborationHealthAssessmentPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct
