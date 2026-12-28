namespace Medhavi.Supply.ManageCapacity

open System
open System.Threading
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply
open Medhavi.Supply.ManageCapacity.CapacityPosition.Model
open Medhavi.Supply.ManageCapacity.CapacityHealth.Model

type ManageCapacityWorkflowDependencies =
    {
        Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Apis: Capabilities
        DefaultScopeId: string
        DefaultResourceId: string
        DefaultPeriodId: string
    }

/// CA-S-004 Manage Capacity Workflows
/// Traces to: BW-S-030, BW-S-031, FS-S-030, FS-S-031
module Workflows =

    /// FS-S-030 / BW-S-030: Capacity Position Workflow
    /// Triggered by supply plan changes (BN-S-010) or supply understanding changes (BN-S-001)
    let createPositionUpdateWorkflow
        (deps: ManageCapacityWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (_envelope: Envelope) : TaskResult<unit, ApplicationError> =
            // Scope-level notifications (BN-S-001, BN-S-010) are handled at scope level;
            // do not manufacture fake resource identities from scope aggregates.
            TaskResult.return' ()

        let filter =
            [
                ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
                ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id
            ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-031 / BW-S-031: Capacity Health Assessment Cadence Workflow
    let createHealthAssessmentWorkflow
        (deps: ManageCapacityWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (_envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let req: PublishCapacityHealthReq =
                    {
                        AssessmentScopeId = deps.DefaultScopeId
                        EvaluationPeriodId = deps.DefaultPeriodId
                    }

                match! deps.Apis.Health.Publish req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            }

        let filter =
            [
                ArsIdentifiers.BusinessNotifications.capacityPositionAssessmentChanged.Id
                ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
            ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// BW-S-030 / BW-S-031 Notification Node: Dispatches BN-S-030, BN-S-031 strictly after events exist
    let createNotificationNodeWorkflow
        (deps: ManageCapacityWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                if envelope.EventType = ArsIdentifiers.EnterpriseEvents.capacityPositionAssessmentChanged.Id then
                    match Medhavi.Foundation.Codec.json<CapacityPositionEvent>.Decode envelope.DataJson with
                    | Ok(CapacityPositionAssessmentChanged(assessment, _)) ->
                        let notif: CapacityPositionChangedNotification =
                            {
                                PhysicalResourceId = PhysicalResourceId.value assessment.ResourceId
                                NewUtilizationStatus = $"%A{assessment.UtilizationStatus}"
                                NewConstraintStatus = $"%A{assessment.ConstraintStatus}"
                                NewBottleneckAssessment = $"%A{assessment.BottleneckStatus}"
                                TotalPlannedCapacityHours = assessment.OperatingEnvelope.MaxPlannedCapacity
                                AlreadyReservedHours =
                                    assessment.CurrentCommittedHours + assessment.ProjectedPlannedHours
                                AvailableCapacityHours = assessment.AvailableCapacityHours
                                IsActive =
                                    (assessment.LifecycleState =
                                        CapacityPosition.Model.PositionLifecycleState.Active)
                                // Buckets reflect the actual assessed shift span [StartTime, EndTime] from CapacityPosition/Decisions.fs.
                                Buckets =
                                    assessment.Buckets
                                    |> List.map(fun b ->
                                        {
                                            StartTime = Timestamp.value b.StartTime
                                            EndTime = Timestamp.value b.EndTime
                                            TotalPlannedCapacityHours = assessment.OperatingEnvelope.MaxPlannedCapacity
                                            AlreadyReservedHours = b.CommittedPlannedHours
                                            AvailableCapacityHours = b.AvailableHours
                                        })
                                ChangeSummary = "Capacity position updated"
                                Timestamp = Timestamp.value assessment.AssessmentTimestamp
                            }

                        return!
                            dispatchNotificationWithOccurrence
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.capacityPositionAssessmentChanged.Id
                                ArsIdentifiers.Capabilities.manageCapacity.Id
                                ArsIdentifiers.SemanticObjects.capacityPositionAssessment.Id
                                envelope.AggregateId
                                envelope.OccurrenceNumber
                                notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-004.CapacityPositionEvent:{envelope.EventId}: {decodeErr}"))

                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.capacityHealthAssessmentPublished.Id then
                    match Medhavi.Foundation.Codec.json<CapacityHealthEvent>.Decode envelope.DataJson with
                    | Ok(CapacityHealthAssessmentPublished(assessment, ver, _)) ->
                        match assessment.Versions |> List.tryFind(fun v -> v.VersionNumber = ver) with
                        | None ->
                            return
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"CA-S-004.CapacityHealthEvent:{envelope.EventId}: version {ver} missing from CapacityHealthAssessment '{envelope.AggregateId}'."
                                    )
                                )
                        | Some v ->
                            let notif: CapacityHealthPublishedNotification =
                                {
                                    AssessmentScopeId = PlanningScopeId.value assessment.AssessmentScopeId
                                    EvaluationPeriodId = EvaluationPeriodId.value assessment.EvaluationPeriodId
                                    VersionNumber = ver
                                    OverallCapacityHealthState =
                                        CapacityHealth.Projection.mapHealthState v.OverallCapacityHealthState
                                    ClassificationRationale = v.ClassificationRationale
                                    BottleneckCount = v.BottleneckResources.Length
                                    Timestamp = envelope.CreatedUtc
                                }

                            return!
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.capacityHealthAssessmentPublished.Id
                                    ArsIdentifiers.Capabilities.manageCapacity.Id
                                    ArsIdentifiers.SemanticObjects.capacityHealthAssessment.Id
                                    envelope.AggregateId
                                    notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-004.CapacityHealthEvent:{envelope.EventId}: {decodeErr}"))
                else
                    return Ok()
            }

        let filter =
            [
                ArsIdentifiers.EnterpriseEvents.capacityPositionAssessmentChanged.Id
                ArsIdentifiers.EnterpriseEvents.capacityHealthAssessmentPublished.Id
            ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct
