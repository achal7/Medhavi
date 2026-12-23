/// Sense Demand Workflows
/// Traces to: FS-D-009, FS-D-010, CR-D-009, CR-D-010 (Specification Chapter 9.3)
module Medhavi.Demand.SenseDemand.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Model

/// Dependencies for Sense Demand workflows
type SenseDemandWorkflowDependencies =
    {
        BehaviorEventCodec: Codec<DemandBehaviorEvent>
        ObservationAcceptedCodec: Codec<DemandObservationAcceptedNotification>
        UnderstandingPublishedCodec: Codec<DemandUnderstandingPublishedNotification>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Ports: DemandPorts
        CapabilityApi: SenseDemand.Capabilities
        ListExistingAssessments: unit -> Task<DemandBehaviorAssessmentDto list>
    }

/// FS-D-009: Evaluates accepted demand signals (BN-D-006) against behavior baseline.
let createDemandObservationSensingWorkflow
    (deps: SenseDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ObservationAcceptedCodec.Decode envelope.DataJson with
            | Ok notif ->
                let req: EvaluateDemandSignalReq =
                    {
                        Item = ItemId.value notif.Item
                        Location = LocationId.value notif.Location
                        Quantity = Quantity.value notif.Quantity
                        SignalTimestamp = Timestamp.value notif.BusinessTime
                        CorroboratingSources = [ notif.SourceSystemProvenance ]
                        IsHighPriority = false
                    }

                match! deps.CapabilityApi.EvaluateSignal req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-003.BN-D-006:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.BusinessNotifications.demandObservationAccepted.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-009 / BW-D-010 / FS-D-010 Governed Notification & Escalation Node:
/// Dispatches BN-D-015 strictly after EV-D-015 exists (state transition),
/// evaluates DE-D-007 on EV-D-016, and dispatches BN-D-016 strictly when TriggerRefresh is selected.
let createBehaviorNotificationAndEscalationWorkflow
    (deps: SenseDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.BehaviorEventCodec.Decode envelope.DataJson with
            | Ok(DemandBehaviorStateChanged(assessment, _prevState, evt)) ->
                let evtDto = Projection.mapStateChangeEventToDto evt
                let assessmentId = DemandBehaviorAssessmentId.value assessment.AssessmentId

                let changeNotif: DemandBehaviorChangedNotification =
                    {
                        Item = assessment.Item
                        Location = assessment.Location
                        PreviousState = evtDto.FromState
                        NewState = evtDto.ToState
                        DeviationMagnitude = evtDto.DeviationMagnitude
                        Direction = evtDto.Direction
                        Confidence = evtDto.Confidence
                        Timestamp = evtDto.Timestamp.ToString("O")
                    }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.demandBehaviorChanged.Id
                        ArsIdentifiers.Capabilities.senseDemand.Id
                        ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                        assessmentId
                        changeNotif

            | Ok(CriticalDemandBehaviorDetected(assessment, evt)) ->
                let evtDto = Projection.mapStateChangeEventToDto evt
                let assessmentId = DemandBehaviorAssessmentId.value assessment.AssessmentId

                let req: EvaluateForecastRefreshReq =
                    {
                        Item = ItemId.value assessment.Item
                        Location = LocationId.value assessment.Location
                        ForecastAgeHours = None
                        ExpectedAccuracyImprovementWape = None
                    }

                match! deps.CapabilityApi.EvaluateForecastRefresh req with
                | Ok decision when decision.SelectedAlternative = "TriggerRefresh" ->
                    let critNotif: CriticalDemandBehaviorNotification =
                        {
                            Item = assessment.Item
                            Location = assessment.Location
                            DeviationMagnitude = evtDto.DeviationMagnitude
                            Direction = evtDto.Direction
                            CorroborationCount = assessment.CorroborationCount
                            Timestamp = evtDto.Timestamp.ToString("O")
                            ActionRequired = decision.Rationale
                        }

                    return!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id
                            ArsIdentifiers.Capabilities.senseDemand.Id
                            ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                            assessmentId
                            critNotif

                | Ok decision ->
                    eprintfn
                        $"[CA-D-003 FS-D-010] Forecast refresh {decision.SelectedAlternative} for '{assessmentId}': {decision.Rationale}"

                    return Ok()

                | Error err -> return Error err

            | Ok(BaselineInitialized _)
            | Ok(BaselineRefreshed _) -> return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-003.NotificationNode:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter =
        [
            ArsIdentifiers.EnterpriseEvents.demandBehaviorChanged.Id
            ArsIdentifiers.EnterpriseEvents.criticalDemandBehaviorDetected.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// Consumes BN-D-001 (Demand Understanding Published) to refresh baselines for monitored Item-Locations (CA-D-003).
let createBaselineRefreshWorkflow
    (deps: SenseDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.UnderstandingPublishedCodec.Decode envelope.DataJson with
            | Ok notif ->
                let! existing = deps.ListExistingAssessments()

                if List.isEmpty existing then
                    return Ok()
                else
                    match! deps.Ports.GetPictureDemandFacts notif.PlanningScopeId with
                    | Error err -> return Error err
                    | Ok pictureFacts ->
                        let existingSet = existing |> List.map(fun d -> (d.Item, d.Location)) |> Set.ofList

                        let itemLocsToRefresh =
                            pictureFacts.Demands
                            |> List.map(fun f -> (ItemId.value f.Item, LocationId.value f.Location))
                            |> List.distinctBy(fun (i, l) -> (i, l))
                            |> List.filter(fun (i, l) -> Set.contains (i, l) existingSet)

                        return!
                            itemLocsToRefresh
                            |> iterTaskResult(fun (item, loc) ->
                                task {
                                    match ItemId.create item, LocationId.create loc with
                                    | Ok itemId, Ok locationId ->
                                        let! baselineOpt = deps.Ports.GetBaseline itemId locationId

                                        match baselineOpt with
                                        | Ok(Some(mean, stdDev)) ->
                                            let req: RefreshBaselineReq =
                                                {
                                                    Item = item
                                                    Location = loc
                                                    BaselineMean = mean
                                                    BaselineStdDev = stdDev
                                                }

                                            match! deps.CapabilityApi.RefreshBaseline req with
                                            | Ok _ -> return Ok()
                                            | Error err -> return Error err
                                        | Ok None -> return Ok()
                                        | Error err -> return Error(err)
                                    | itemRes, locRes ->
                                        let detail = $"Item='{item}' ({itemRes}), Location='{loc}' ({locRes})"
                                        return Error(ApplicationError.Validation [ ("CA-D-003.RefreshBaseline", detail) ])
                                })
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-003.BN-D-001:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
