namespace Medhavi.Supply.ManageCapacity

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Supply
open Medhavi.Supply.ArsIdentifiers
open Medhavi.Supply.ManageCapacity.CapacityPosition.Model
open Medhavi.Supply.ManageCapacity.CapacityHealth.Model

type ManageCapacityWorkflowDependencies =
    {
        Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
        DispatchEnvelope: Envelope -> Task<unit>
        Apis: ManageCapacityApis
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
        task {
            let processEnvelope (_envelope: Envelope) : Task<unit> =
                task {
                    // Scope-level notifications (BN-S-001, BN-S-010) are handled at scope level;
                    // do not manufacture fake resource identities from scope aggregates.
                    ()
                }

            let filter =
                [
                    ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
                    ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id
                ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return
                    Error(Infrastructure(EventStore($"Failed to subscribe capacity position workflow: {ex.Message}")))
        }

    /// FS-S-031 / BW-S-031: Capacity Health Assessment Cadence Workflow
    let createHealthAssessmentWorkflow
        (deps: ManageCapacityWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (_envelope: Envelope) : Task<unit> =
                task {
                    let req: PublishCapacityHealthReq =
                        {
                            AssessmentScopeId = deps.DefaultScopeId
                            EvaluationPeriodId = deps.DefaultPeriodId
                        }

                    let! res = deps.Apis.Health.Publish req

                    match res with
                    | Ok _ -> ()
                    | Error _ -> ()
                }

            let filter =
                [
                    ArsIdentifiers.BusinessNotifications.capacityPositionAssessmentChanged.Id
                    ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
                ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error(Infrastructure(EventStore($"Failed to subscribe health cadence workflow: {ex.Message}")))
        }

    /// BW-S-030 / BW-S-031 Notification Node: Dispatches BN-S-030, BN-S-031 strictly after events exist
    let createNotificationNodeWorkflow
        (deps: ManageCapacityWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (envelope: Envelope) : Task<unit> =
                task {
                    if envelope.EventType = ArsIdentifiers.EnterpriseEvents.capacityPositionAssessmentChanged.Id then
                        match Medhavi.Foundation.Codec.json<CapacityPositionEvent>.Decode envelope.DataJson with
                        | Ok(CapacityPositionAssessmentChanged(assessment, _)) ->
                            let notif: CapacityPositionChangedNotification =
                                {
                                    PhysicalResourceId = PhysicalResourceId.value assessment.ResourceId
                                    NewUtilizationStatus =
                                        CapacityPosition.Projections.mapUtilizationStatus assessment.UtilizationStatus
                                    NewConstraintStatus =
                                        CapacityPosition.Projections.mapConstraintStatus assessment.ConstraintStatus
                                    NewBottleneckAssessment =
                                        CapacityPosition.Projections.mapBottleneckStatus assessment.BottleneckStatus
                                    ChangeSummary = "Capacity position updated"
                                    Timestamp = Timestamp.value assessment.AssessmentTimestamp
                                }

                            let! _ =
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.capacityPositionAssessmentChanged.Id
                                    ArsIdentifiers.Capabilities.manageCapacity.Id
                                    ArsIdentifiers.SemanticObjects.capacityPositionAssessment.Id
                                    envelope.AggregateId
                                    notif

                            ()
                        | Error _ -> ()

                    elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.capacityHealthAssessmentPublished.Id then
                        match Medhavi.Foundation.Codec.json<CapacityHealthEvent>.Decode envelope.DataJson with
                        | Ok(CapacityHealthAssessmentPublished(assessment, ver, _)) ->
                            let verOpt = assessment.Versions |> List.tryFind(fun v -> v.VersionNumber = ver)

                            let notif: CapacityHealthPublishedNotification =
                                {
                                    AssessmentScopeId = PlanningScopeId.value assessment.AssessmentScopeId
                                    EvaluationPeriodId = EvaluationPeriodId.value assessment.EvaluationPeriodId
                                    VersionNumber = ver
                                    OverallCapacityHealthState =
                                        verOpt
                                        |> Option.map(fun v ->
                                            CapacityHealth.Projections.mapHealthState v.OverallCapacityHealthState)
                                        |> Option.defaultValue Medhavi.Contracts.Supply.CapacityHealthState.Balanced
                                    ClassificationRationale =
                                        verOpt
                                        |> Option.map(fun v -> v.ClassificationRationale)
                                        |> Option.defaultValue "Governed capacity health assessment published"
                                    BottleneckCount =
                                        verOpt
                                        |> Option.map(fun v -> v.BottleneckResources.Length)
                                        |> Option.defaultValue 0
                                    Timestamp = envelope.CreatedUtc
                                }

                            let! _ =
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.capacityHealthAssessmentPublished.Id
                                    ArsIdentifiers.Capabilities.manageCapacity.Id
                                    ArsIdentifiers.SemanticObjects.capacityHealthAssessment.Id
                                    envelope.AggregateId
                                    notif

                            ()
                        | Error _ -> ()
                }

            let filter =
                [
                    ArsIdentifiers.EnterpriseEvents.capacityPositionAssessmentChanged.Id
                    ArsIdentifiers.EnterpriseEvents.capacityHealthAssessmentPublished.Id
                ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return
                    Error(
                        Infrastructure(
                            EventStore($"Failed to subscribe capacity notification node workflow: {ex.Message}")
                        )
                    )
        }
