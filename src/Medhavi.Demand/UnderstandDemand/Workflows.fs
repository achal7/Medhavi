/// CA-D-001 Understand Demand Workflows
/// Traces to: FS-D-001, FS-D-002, FS-D-003, FS-D-004
module Medhavi.Demand.UnderstandDemand.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.ArsIdentifiers
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.UnderstandDemand.DemandObservation.Model
open Medhavi.Demand.UnderstandDemand.DemandUnderstanding.Model
open Capabilities

type UnderstandDemandWorkflowDependencies =
    { ObservationEventCodec: Codec<ObservationEvent>
      UnderstandingEventCodec: Codec<DemandUnderstandingEvent>
      EnterprisePictureCodec: Codec<EnterprisePicturePublishedNotification>
      ForecastPublishedCodec: Codec<ForecastPublishedNotification>
      TraceCodec: Codec<DecisionTrace>
      Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      LoadObservation: DemandObservationId -> Task<Result<DemandObservation option, RepositoryError>>
      Apis: UnderstandDemandApis
      DefaultScopeId: string }

/// FS-D-002: Workflow evaluating received observations (EV-D-001 -> DE-D-001 -> EV-D-002)
let createDemandObservationWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                let obsIdOpt =
                    match deps.ObservationEventCodec.Decode envelope.DataJson with
                    | Ok(ObservationReceived obs) -> Some(DemandObservationId.value obs.ObservationId)
                    | _ when not(String.IsNullOrWhiteSpace envelope.AggregateId) -> Some envelope.AggregateId
                    | _ -> None

                match obsIdOpt with
                | Some obsId ->
                    let req: EvaluateObservationReq =
                        { ObservationId = obsId
                          EvaluationTime = DateTimeOffset.UtcNow }

                    match! deps.Apis.Observations.Evaluate req with
                    | Ok _ -> ()
                    | Error err -> eprintfn $"[CA-D-001 FS-D-002] Evaluation failed for '{obsId}': {err.Message}"
                | None -> ()
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// FS-D-003: Workflow revising Demand Understanding when Enterprise Picture (BN-C-001) or Forecast (BN-D-011) is published
let createEnterprisePictureWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                if envelope.EventType = ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id then
                    match deps.EnterprisePictureCodec.Decode envelope.DataJson with
                    | Ok notif ->
                        let req: ReviseDemandUnderstandingReq =
                            { PlanningScopeId = PlanningScopeId.value notif.PlanningScopeId
                              EvidencePictureVersion = int64 notif.Version }

                        match! deps.Apis.Understanding.Revise req with
                        | Ok _ -> ()
                        | Error err ->
                            eprintfn
                                $"[CA-D-001 FS-D-003] Revise failed on BN-C-001 for '{PlanningScopeId.value notif.PlanningScopeId}': {err.Message}"
                    | Error err -> eprintfn $"[CA-D-001 FS-D-003] Failed to decode BN-C-001: {err}"
                elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                    match deps.ForecastPublishedCodec.Decode envelope.DataJson with
                    | Ok notif ->
                        let req: ReviseDemandUnderstandingReq =
                            { PlanningScopeId = PlanningScopeId.value notif.PlanningScopeId
                              EvidencePictureVersion = 0L }

                        match! deps.Apis.Understanding.Revise req with
                        | Ok _ -> ()
                        | Error err ->
                            eprintfn
                                $"[CA-D-001 FS-D-003] Revise failed on BN-D-011 for '{PlanningScopeId.value notif.PlanningScopeId}': {err.Message}"
                    | Error err -> eprintfn $"[CA-D-001 FS-D-003] Failed to decode BN-D-011: {err}"
            }

        let filter =
            [ ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id
              ArsIdentifiers.BusinessNotifications.forecastPublished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// FS-D-004: Workflow evaluating materiality and publishing Demand Understanding (EV-D-003)
let createDemandUnderstandingPublishWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                let scopeId =
                    match deps.UnderstandingEventCodec.Decode envelope.DataJson with
                    | Ok(DemandUnderstandingRevised(du, _)) -> PlanningScopeId.value du.PlanningScopeId
                    | _ when not(String.IsNullOrWhiteSpace envelope.AggregateId) -> envelope.AggregateId
                    | _ -> deps.DefaultScopeId

                let req: PublishDemandUnderstandingReq =
                    { PlanningScopeId = scopeId
                      IsPeriodicRefresh = false }

                match! deps.Apis.Understanding.Publish req with
                | Ok _ -> ()
                | Error err -> eprintfn $"[CA-D-001 FS-D-004] Publish skipped/failed for '{scopeId}': {err.Message}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandUnderstandingRevised.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-001 / BW-D-002 / BW-D-004 Notification Node:
/// Dispatches BN-D-005, BN-D-006, BN-D-002, BN-D-003, and BN-D-001 strictly after EV-D-001, EV-D-002, EV-D-004 exist.
let createNotificationNodeWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let dispatchObsAccepted (obs: DemandObservation) =
            task {
                let obsId = DemandObservationId.value obs.ObservationId

                let notif: DemandObservationAcceptedNotification =
                    { ObservationId = obsId
                      Item = obs.Item
                      Location = obs.Location
                      Quantity = obs.Quantity
                      BusinessTime = obs.BusinessTime
                      ObservationTime = obs.ObservationTime
                      ObservationType = obs.ObservationType
                      SourceSystemProvenance = obs.SourceSystemProvenance
                      Customer = None
                      Confidence = None }

                match!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.demandObservationAccepted.Id
                        ArsIdentifiers.Capabilities.understandDemand.Id
                        ArsIdentifiers.SemanticObjects.demandObservation.Id
                        obsId
                        notif
                with
                | Ok() -> ()
                | Error err -> eprintfn $"[CA-D-001 NotificationNode] BN-D-006 dispatch error: {err.Message}"
            }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                if envelope.EventType = ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id then
                    match deps.ObservationEventCodec.Decode envelope.DataJson with
                    | Ok(ObservationReceived obs) ->
                        let obsId = DemandObservationId.value obs.ObservationId

                        let notif: DemandObservationReceivedNotification =
                            { ObservationId = obsId
                              Source = obs.SourceSystemProvenance }

                        match!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.demandObservationReceived.Id
                                ArsIdentifiers.Capabilities.understandDemand.Id
                                ArsIdentifiers.SemanticObjects.demandObservation.Id
                                obsId
                                notif
                        with
                        | Ok() -> ()
                        | Error err -> eprintfn $"[CA-D-001 NotificationNode] BN-D-005 dispatch error: {err.Message}"
                    | _ -> ()
                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.demandObservationEvaluated.Id then
                    match deps.ObservationEventCodec.Decode envelope.DataJson with
                    | Ok(ObservationAccepted(obsId, _, _)) ->
                        match! deps.LoadObservation obsId with
                        | Ok(Some obs) -> do! dispatchObsAccepted obs
                        | _ -> ()
                    | Ok(ObservationQuarantined(obsId, _, _)) ->
                        let id = DemandObservationId.value obsId

                        let reason =
                            match
                                Envelope.tryGetMetadata "decisionTrace" envelope
                                |> Option.bind(fun json -> deps.TraceCodec.Decode json |> Result.toOption)
                            with
                            | Some trace when not(String.IsNullOrWhiteSpace trace.Rationale.Summary) ->
                                trace.Rationale.Summary
                            | _ -> "Observation quarantined under PO-D-001"

                        let notif: DemandObservationQuarantinedNotification =
                            { ObservationId = id
                              Reason = reason }

                        match!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.demandObservationQuarantined.Id
                                ArsIdentifiers.Capabilities.understandDemand.Id
                                ArsIdentifiers.SemanticObjects.demandObservation.Id
                                id
                                notif
                        with
                        | Ok() -> ()
                        | Error err -> eprintfn $"[CA-D-001 NotificationNode] BN-D-002 dispatch error: {err.Message}"
                    | Ok(ObservationRejected(obsId, reason, _, _)) ->
                        let id = DemandObservationId.value obsId

                        let notif: DemandObservationRejectedNotification =
                            { ObservationId = id
                              Reason = reason }

                        match!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.demandObservationRejected.Id
                                ArsIdentifiers.Capabilities.understandDemand.Id
                                ArsIdentifiers.SemanticObjects.demandObservation.Id
                                id
                                notif
                        with
                        | Ok() -> ()
                        | Error err -> eprintfn $"[CA-D-001 NotificationNode] BN-D-003 dispatch error: {err.Message}"
                    | _ -> ()
                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.demandUnderstandingPublished.Id then
                    match deps.UnderstandingEventCodec.Decode envelope.DataJson with
                    | Ok(DemandUnderstandingPublished(du, prevVerOpt, pubTime)) ->
                        let publishedVerOpt =
                            du.Versions
                            |> List.tryFind(fun v ->
                                Some v.VersionNumber = du.CurrentPublishedVersion
                                || v.State = VersionState.Published)

                        let versionNum =
                            publishedVerOpt |> Option.map(fun v -> v.VersionNumber) |> Option.defaultValue 1

                        let picVer =
                            publishedVerOpt |> Option.map(fun v -> v.EvidencePictureVersion) |> Option.defaultValue 0

                        let materialChanged =
                            match publishedVerOpt, prevVerOpt with
                            | Some cur, Some prevVer ->
                                du.Versions
                                |> List.tryFind(fun v -> v.VersionNumber = prevVer)
                                |> Option.map(fun prev -> prev.Interpretation <> cur.Interpretation)
                                |> Option.defaultValue true
                            | _ -> true

                        let scopeIdStr = PlanningScopeId.value du.PlanningScopeId

                        let notif: DemandUnderstandingPublishedNotification =
                            { PlanningScopeId = du.PlanningScopeId
                              Version = versionNum
                              EvidencePictureVersion = picVer
                              PublicationTime = pubTime
                              MaterialChangeDetected = materialChanged }

                        match!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id
                                ArsIdentifiers.Capabilities.understandDemand.Id
                                ArsIdentifiers.SemanticObjects.demandUnderstanding.Id
                                scopeIdStr
                                notif
                        with
                        | Ok() -> ()
                        | Error err -> eprintfn $"[CA-D-001 NotificationNode] BN-D-001 dispatch error: {err.Message}"
                    | _ -> ()
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id
              ArsIdentifiers.EnterpriseEvents.demandObservationEvaluated.Id
              ArsIdentifiers.EnterpriseEvents.demandUnderstandingPublished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
