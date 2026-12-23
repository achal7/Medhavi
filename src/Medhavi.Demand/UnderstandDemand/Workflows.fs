/// CA-D-001 Understand Demand Workflows
/// Traces to: FS-D-001, FS-D-002, FS-D-003, FS-D-004
module Medhavi.Demand.UnderstandDemand.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.UnderstandDemand.DemandObservation.Model
open Medhavi.Demand.UnderstandDemand.DemandUnderstanding.Model

type UnderstandDemandWorkflowDependencies =
    {
        ObservationEventCodec: Codec<ObservationEvent>
        UnderstandingEventCodec: Codec<DemandUnderstandingEvent>
        EnterprisePictureCodec: Codec<EnterprisePicturePublishedNotification>
        ForecastPublishedCodec: Codec<ForecastPublishedNotification>
        TraceCodec: Codec<DecisionTrace>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        LoadObservation: DemandObservationId -> Task<Result<DemandObservation option, RepositoryError>>
        Apis: Capabilities
        DefaultScopeId: string
    }

/// FS-D-002: Workflow evaluating received observations (EV-D-001 -> DE-D-001 -> EV-D-002)
let createDemandObservationWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ObservationEventCodec.Decode envelope.DataJson with
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-001.EV-D-001:{envelope.EventId}: {err}"
                        )
                    )
            | Ok decoded ->
                let obsIdOpt =
                    match decoded with
                    | ObservationReceived obs -> Some(DemandObservationId.value obs.ObservationId)
                    | _ when not(String.IsNullOrWhiteSpace envelope.AggregateId) -> Some envelope.AggregateId
                    | _ -> None

                match obsIdOpt with
                | Some obsId ->
                    let req: EvaluateObservationReq =
                        {
                            ObservationId = obsId
                            EvaluationTime = DateTimeOffset.UtcNow
                        }

                    match! deps.Apis.Observations.Evaluate req with
                    | Ok _ -> return Ok()
                    | Error err -> return Error err
                | None -> return Ok()
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// FS-D-003: Workflow revising Demand Understanding when Enterprise Picture (BN-C-001) or Forecast (BN-D-011) is published
let createEnterprisePictureWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id then
                match deps.EnterprisePictureCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let scopeStr = PlanningScopeId.value notif.PlanningScopeId

                    let req: ReviseDemandUnderstandingReq =
                        {
                            PlanningScopeId = scopeStr
                            EvidencePictureVersion = int64 notif.Version
                        }

                    match! deps.Apis.Understanding.Revise req with
                    | Ok _ -> return Ok()
                    | Error err -> return Error err
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-001.BN-C-001:{envelope.EventId}: {err}"
                            )
                        )
            elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                match deps.ForecastPublishedCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let scopeStr = PlanningScopeId.value notif.PlanningScopeId

                    let req: ReviseDemandUnderstandingReq =
                        {
                            PlanningScopeId = scopeStr
                            EvidencePictureVersion = 0L
                        }

                    match! deps.Apis.Understanding.Revise req with
                    | Ok _ -> return Ok()
                    | Error err -> return Error err
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-001.BN-D-011:{envelope.EventId}: {err}"
                            )
                        )
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id
            ArsIdentifiers.BusinessNotifications.forecastPublished.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// FS-D-004: Workflow evaluating materiality and publishing Demand Understanding (EV-D-003)
let createDemandUnderstandingPublishWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.UnderstandingEventCodec.Decode envelope.DataJson with
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-001.EV-D-003:{envelope.EventId}: {err}"
                        )
                    )
            | Ok decoded ->
                let scopeId =
                    match decoded with
                    | DemandUnderstandingRevised(du, _) -> PlanningScopeId.value du.PlanningScopeId
                    | _ when not(String.IsNullOrWhiteSpace envelope.AggregateId) -> envelope.AggregateId
                    | _ -> deps.DefaultScopeId

                let req: PublishDemandUnderstandingReq =
                    {
                        PlanningScopeId = scopeId
                        IsPeriodicRefresh = false
                    }

                match! deps.Apis.Understanding.Publish req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.demandUnderstandingRevised.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-001 / BW-D-002 / BW-D-004 Notification Node:
/// Dispatches BN-D-005, BN-D-006, BN-D-002, BN-D-003, and BN-D-001 strictly after EV-D-001, EV-D-002, EV-D-004 exist.
let createNotificationNodeWorkflow
    (deps: UnderstandDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let dispatchObsAccepted (obs: DemandObservation) : TaskResult<unit, ApplicationError> =
        let obsId = DemandObservationId.value obs.ObservationId

        let notif: DemandObservationAcceptedNotification =
            {
                ObservationId = obsId
                Item = obs.Item
                Location = obs.Location
                Quantity = obs.Quantity
                BusinessTime = obs.BusinessTime
                ObservationTime = obs.ObservationTime
                ObservationType = obs.ObservationType
                SourceSystemProvenance = obs.SourceSystemProvenance
                Customer = None
                Confidence = None
            }

        dispatchNotification
            deps.DispatchEnvelope
            ArsIdentifiers.BusinessNotifications.demandObservationAccepted.Id
            ArsIdentifiers.Capabilities.understandDemand.Id
            ArsIdentifiers.SemanticObjects.demandObservation.Id
            obsId
            notif

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id then
                match deps.ObservationEventCodec.Decode envelope.DataJson with
                | Ok(ObservationReceived obs) ->
                    let obsId = DemandObservationId.value obs.ObservationId

                    let notif: DemandObservationReceivedNotification =
                        {
                            ObservationId = obsId
                            Source = obs.SourceSystemProvenance
                        }

                    return!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.demandObservationReceived.Id
                            ArsIdentifiers.Capabilities.understandDemand.Id
                            ArsIdentifiers.SemanticObjects.demandObservation.Id
                            obsId
                            notif
                | Ok _ -> return Ok()
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-001.BN-D-005:{envelope.EventId}: {err}"
                            )
                        )
            elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.demandObservationEvaluated.Id then
                match deps.ObservationEventCodec.Decode envelope.DataJson with
                | Ok(ObservationAccepted(obsId, _, _)) ->
                    match! deps.LoadObservation obsId with
                    | Ok(Some obs) -> return! dispatchObsAccepted obs
                    | Ok None ->
                        return
                            Error(
                                ApplicationError.Domain(
                                    DomainError.notFound("DemandObservation", DemandObservationId.value obsId)
                                )
                            )
                    | Error repoErr ->
                        return
                            Error(
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Database $"CA-D-001.LoadObservation: %A{repoErr}"
                                )
                            )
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

                    let notif: DemandObservationQuarantinedNotification = { ObservationId = id; Reason = reason }

                    return!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.demandObservationQuarantined.Id
                            ArsIdentifiers.Capabilities.understandDemand.Id
                            ArsIdentifiers.SemanticObjects.demandObservation.Id
                            id
                            notif
                | Ok(ObservationRejected(obsId, reason, _, _)) ->
                    let id = DemandObservationId.value obsId

                    let notif: DemandObservationRejectedNotification = { ObservationId = id; Reason = reason }

                    return!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.demandObservationRejected.Id
                            ArsIdentifiers.Capabilities.understandDemand.Id
                            ArsIdentifiers.SemanticObjects.demandObservation.Id
                            id
                            notif
                | Ok _ -> return Ok()
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-001.EV-D-002:{envelope.EventId}: {err}"
                            )
                        )
            elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.demandUnderstandingPublished.Id then
                match deps.UnderstandingEventCodec.Decode envelope.DataJson with
                | Ok(DemandUnderstandingPublished(du, prevVerOpt, pubTime)) ->
                    let publishedVerOpt =
                        du.Versions
                        |> List.tryFind(fun v ->
                            Some v.VersionNumber = du.CurrentPublishedVersion || v.State = VersionState.Published)

                    match publishedVerOpt with
                    | None ->
                        return
                            Error(
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Serialization
                                        $"CA-D-001.BN-D-001:{envelope.EventId}: published version missing from DemandUnderstanding '{PlanningScopeId.value du.PlanningScopeId}'."
                                )
                            )
                    | Some cur ->
                        let materialChanged =
                            match prevVerOpt with
                            | Some prevVer ->
                                du.Versions
                                |> List.tryFind(fun v -> v.VersionNumber = prevVer)
                                |> Option.map(fun prev -> prev.Interpretation <> cur.Interpretation)
                                |> Option.defaultValue true
                            | None -> true

                        let scopeIdStr = PlanningScopeId.value du.PlanningScopeId

                        let notif: DemandUnderstandingPublishedNotification =
                            {
                                PlanningScopeId = du.PlanningScopeId
                                Version = cur.VersionNumber
                                EvidencePictureVersion = cur.EvidencePictureVersion
                                PublicationTime = pubTime
                                MaterialChangeDetected = materialChanged
                            }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id
                                ArsIdentifiers.Capabilities.understandDemand.Id
                                ArsIdentifiers.SemanticObjects.demandUnderstanding.Id
                                scopeIdStr
                                notif
                | Ok _ -> return Ok()
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-D-001.BN-D-001:{envelope.EventId}: {err}"
                            )
                        )
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id
            ArsIdentifiers.EnterpriseEvents.demandObservationEvaluated.Id
            ArsIdentifiers.EnterpriseEvents.demandUnderstandingPublished.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
