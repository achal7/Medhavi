/// Sense Demand Workflows
/// Traces to: FS-D-009, FS-D-010, CR-D-009, CR-D-010 (Specification Chapter 9.3)
module Medhavi.Demand.SenseDemand.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Model
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Projections

/// Dependencies for Sense Demand workflows
type SenseDemandWorkflowDependencies =
    {
        BehaviorEventCodec: Codec<DemandBehaviorEvent>
        ObservationAcceptedCodec: Codec<DemandObservationAcceptedNotification>
        UnderstandingPublishedCodec: Codec<DemandUnderstandingPublishedNotification>
        Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
        DispatchEnvelope: Envelope -> Task<unit>
        Ports: DemandPorts
        CapabilityApi: DemandBehaviorAssessmentApi
        ListExistingAssessments: unit -> Task<DemandBehaviorAssessmentDto list>
    }

/// FS-D-009: Evaluates accepted demand signals (BN-D-006) against behavior baseline.
let createDemandObservationSensingWorkflow
    (deps: SenseDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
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
                    | Ok _ -> ()
                    | Error err -> eprintfn $"[CA-D-003 FS-D-009] EvaluateSignal failed: {err.Message}"
                | Error err -> eprintfn $"[CA-D-003 FS-D-009] BN-D-006 decode failed: {err}"
            }

        let filter = [ ArsIdentifiers.BusinessNotifications.demandObservationAccepted.Id ] |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-009 / BW-D-010 / FS-D-010 Governed Notification & Escalation Node:
/// Dispatches BN-D-015 strictly after EV-D-015 exists (state transition),
/// evaluates DE-D-007 on EV-D-016, and dispatches BN-D-016 strictly when TriggerRefresh is selected.
let createBehaviorNotificationAndEscalationWorkflow
    (deps: SenseDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.BehaviorEventCodec.Decode envelope.DataJson with
                | Ok(DemandBehaviorStateChanged(assessment, _prevState, evt)) ->
                    let evtDto = mapStateChangeEventToDto evt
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

                    match!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.demandBehaviorChanged.Id
                            ArsIdentifiers.Capabilities.senseDemand.Id
                            ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                            assessmentId
                            changeNotif
                    with
                    | Ok() -> ()
                    | Error err -> eprintfn $"[CA-D-003 BW-D-009] BN-D-015 dispatch failed: {err.Message}"

                | Ok(CriticalDemandBehaviorDetected(assessment, evt)) ->
                    let evtDto = mapStateChangeEventToDto evt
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

                        match!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id
                                ArsIdentifiers.Capabilities.senseDemand.Id
                                ArsIdentifiers.SemanticObjects.demandBehaviorAssessment.Id
                                assessmentId
                                critNotif
                        with
                        | Ok() -> ()
                        | Error err -> eprintfn $"[CA-D-003 FS-D-010] BN-D-016 dispatch failed: {err.Message}"

                    | Ok decision ->
                        eprintfn
                            $"[CA-D-003 FS-D-010] Forecast refresh {decision.SelectedAlternative} for '{assessmentId}': {decision.Rationale}"

                    | Error err ->
                        eprintfn
                            $"[CA-D-003 FS-D-010] EvaluateForecastRefresh failed for '{assessmentId}': {err.Message}"

                | Ok(BaselineInitialized _)
                | Ok(BaselineRefreshed _) -> ()
                | Error err -> eprintfn $"[CA-D-003 NotificationNode] Event decode failed: {err}"
            }

        let filter =
            [
                ArsIdentifiers.EnterpriseEvents.demandBehaviorChanged.Id
                ArsIdentifiers.EnterpriseEvents.criticalDemandBehaviorDetected.Id
            ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// Consumes BN-D-001 (Demand Understanding Published) to refresh baselines for monitored Item-Locations (CA-D-003).
let createBaselineRefreshWorkflow (deps: SenseDemandWorkflowDependencies) (ct: CancellationToken) : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.UnderstandingPublishedCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let! existing = deps.ListExistingAssessments()

                    if not(List.isEmpty existing) then
                        let! pictureFacts = deps.Ports.GetPictureDemandFacts notif.PlanningScopeId

                        let existingSet = existing |> List.map(fun d -> (d.Item, d.Location)) |> Set.ofList

                        let itemLocsToRefresh =
                            pictureFacts.Demands
                            |> List.map(fun f -> (ItemId.value f.Item, LocationId.value f.Location))
                            |> List.distinctBy(fun (i, l) -> (i, l))
                            |> List.filter(fun (i, l) -> Set.contains (i, l) existingSet)

                        for (item, loc) in itemLocsToRefresh do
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
                                    | Ok _ -> ()
                                    | Error err -> eprintfn $"[CA-D-003 BN-D-001] RefreshBaseline failed: {err.Message}"
                                | Ok None -> ()
                                | Error err -> eprintfn $"[CA-D-003 BN-D-001] RefreshBaseline failed: {err.Message}"
                            | _ -> eprintfn $"[CA-D-003 BN-D-001] Encode failed for Item: {item}, Location: {loc}"
                | Error err -> eprintfn $"[CA-D-003 BN-D-001] Decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id ] |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
