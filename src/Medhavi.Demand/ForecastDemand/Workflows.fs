/// CA-D-002 Forecast Demand Workflows
/// Traces to: FS-D-005, FS-D-006, FS-D-007, FS-D-008, PO-D-032
module Medhavi.Demand.ForecastDemand.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Demand
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.SemanticModel
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ForecastDemand.ForecastPublication.Model

/// Dependencies for CA-D-002 Forecast Demand workflows
type ForecastDemandWorkflowDependencies =
    {
        CriticalBehaviorCodec: Codec<CriticalDemandBehaviorNotification>
        PublicationEventCodec: Codec<ForecastPublicationEvent>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        ForecastApi: Capabilities
        DefaultScopeId: string
    }

/// FS-D-005 / FS-D-010: Reacts to BN-D-016 Critical Demand Behavior Requires Action from Sense Demand.
/// Automatically initiates an out-of-cycle forecast refresh cycle and produces projection.
let createCriticalDemandForecastWorkflow
    (deps: ForecastDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.CriticalBehaviorCodec.Decode envelope.DataJson with
            | Ok notif ->
                let now = DateTimeOffset.UtcNow
                let hStart = now
                let hEnd = now.AddDays(30.0)

                let initReq: InitiateForecastCycleReq =
                    {
                        PlanningScopeId = deps.DefaultScopeId
                        HorizonStart = hStart
                        HorizonEnd = hEnd
                        InitiationReason =
                            sprintf
                                "Out-of-cycle forecast refresh triggered by BN-D-016 on %s at %s"
                                (ItemId.value notif.Item)
                                (LocationId.value notif.Location)
                    }

                match! deps.ForecastApi.InitiateCycle initReq with
                | Ok initDto ->
                    let projReq: ProduceForecastProjectionReq =
                        {
                            PublicationId = initDto.PublicationId
                        }

                    match! deps.ForecastApi.ProduceProjection projReq with
                    | Ok _ -> return Ok()
                    | Error err -> return Error err
                | Error err -> return Error err
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-002.BN-D-016:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter =
        [ ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// FS-D-008: Workflow evaluating and publishing forecast projections once EV-D-011 exists.
let createForecastAutoPublishWorkflow
    (deps: ForecastDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.PublicationEventCodec.Decode envelope.DataJson with
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-002.EV-D-011:{envelope.EventId}: {err}"
                        )
                    )
            | Ok decoded ->
                let pubIdOpt =
                    match decoded with
                    | ForecastProjectionProduced pub -> Some(ForecastPublicationId.value pub.PublicationId)
                    | _ when not(String.IsNullOrWhiteSpace envelope.AggregateId) -> Some envelope.AggregateId
                    | _ -> None

                match pubIdOpt with
                | Some pubId ->
                    let req: PublishForecastPublicationReq = { PublicationId = pubId }

                    match! deps.ForecastApi.Publish req with
                    | Ok _ -> return Ok()
                    | Error err -> return Error err
                | None -> return Ok()
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.forecastProjectionProduced.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-005 / BW-D-007 / BW-D-008 Governed Notification Node:
/// Dispatches BN-D-010, BN-D-012, BN-D-011, and BN-D-014 strictly after EV-D-010, EV-D-012, EV-D-013 exist.
let createForecastNotificationNodeWorkflow
    (deps: ForecastDemandWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let dispatch occNum bnId aggId payload =
        dispatchNotificationWithOccurrence
            deps.DispatchEnvelope
            bnId
            ArsIdentifiers.Capabilities.forecastDemand.Id
            ArsIdentifiers.SemanticObjects.forecastPublication.Id
            aggId
            occNum
            payload

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.PublicationEventCodec.Decode envelope.DataJson with
            | Ok(ForecastCycleEstablished pub) ->
                let activeVersion = pub.Versions |> List.head
                let pubId = ForecastPublicationId.value pub.PublicationId

                let notif: ForecastCycleEstablishedNotification =
                    {
                        PublicationId = pubId
                        PlanningScopeId = pub.PlanningScope
                        InitiationReason = activeVersion.CycleInitiationReason
                        HorizonStart = pub.HorizonStart
                        HorizonEnd = pub.HorizonEnd
                    }

                return! dispatch envelope.OccurrenceNumber ArsIdentifiers.BusinessNotifications.forecastGenerationEstablished.Id pubId notif

            | Ok(ForecastOverrideRecorded(pub, ovr)) ->
                let pubId = ForecastPublicationId.value pub.PublicationId

                let notif: ForecastOverrideAppliedNotification =
                    {
                        PublicationId = pubId
                        ItemId = ovr.Item
                        LocationId = ovr.Location
                        BucketStart = ovr.BucketStart
                        OriginalValue = Quantity.value ovr.OriginalValue
                        OverrideValue = Quantity.value ovr.OverrideValue
                        PlannerId = ovr.PlannerId
                        Justification = ovr.Justification
                        Timestamp = ovr.Timestamp
                    }

                return! dispatch envelope.OccurrenceNumber ArsIdentifiers.BusinessNotifications.forecastOverrideApplied.Id pubId notif

            | Ok(ForecastPublicationPublished(pub, verNum, pubTime)) ->
                let pubId = ForecastPublicationId.value pub.PublicationId

                match pub.Versions |> List.tryFind(fun v -> v.VersionNumber = verNum) with
                | None ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization
                                    $"CA-D-002.BN-D-011: ForecastPublication '{pubId}' missing version {verNum}."
                            )
                        )
                | Some activeVersion ->
                    let snapshot: ForecastPublicationSnapshot =
                        {
                            PublicationId = pubId
                            PlanningScopeId = pub.PlanningScope
                            VersionNumber = verNum
                            HorizonStart = pub.HorizonStart
                            HorizonEnd = pub.HorizonEnd
                            PublicationTime = pubTime
                            ChampionModelId = activeVersion.ChampionModelId
                            ConfidenceIndex = activeVersion.ConfidenceIndex
                            CompletenessScore = activeVersion.CompletenessScore
                            Lines =
                                activeVersion.Lines
                                |> List.map(fun l ->
                                    {
                                        Item = l.Item
                                        Location = l.Location
                                        BucketStart = l.Bucket.Start
                                        BucketEnd = l.Bucket.End
                                        Mean = l.Mean
                                        OriginalMean = l.OriginalMean
                                        ConfidenceScore = l.ConfidenceScore
                                        UnforecastableFlag = l.UnforecastableFlag
                                        FallbackMethod = l.FallbackMethod
                                    })
                        }

                    // Publish full snapshot strictly before header-only BN-D-011 so consumers never observe a version ahead of its lines.
                    match! dispatch envelope.OccurrenceNumber ForecastPublicationSnapshotContract.eventType pubId snapshot with
                    | Error err -> return Error err
                    | Ok() ->
                        let notif: ForecastPublishedNotification =
                            {
                                PublicationId = pubId
                                PlanningScopeId = pub.PlanningScope
                                VersionNumber = verNum
                                HorizonStart = pub.HorizonStart
                                HorizonEnd = pub.HorizonEnd
                                PublicationTime = pubTime
                                LineCount = activeVersion.Lines.Length
                                ChampionModelId = activeVersion.ChampionModelId
                                ConfidenceIndex = activeVersion.ConfidenceIndex
                            }

                        return! dispatch envelope.OccurrenceNumber ArsIdentifiers.BusinessNotifications.forecastPublished.Id pubId notif

            | Ok(ForecastPublicationSuppressed(pub, reason)) ->
                let pubId = ForecastPublicationId.value pub.PublicationId

                let notif: ForecastPublicationSuppressedNotification =
                    {
                        PublicationId = pubId
                        PlanningScopeId = pub.PlanningScope
                        Reason = reason
                    }

                return! dispatch envelope.OccurrenceNumber ArsIdentifiers.BusinessNotifications.forecastPublicationSuppressed.Id pubId notif

            | Ok(ChampionModelSelected _)
            | Ok(ForecastProjectionProduced _)
            | Ok(ForecastPublicationApprovalRequested _)
            | Ok(ForecastPublicationSuperseded _) -> return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-002.NotificationNode:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter =
        [
            ArsIdentifiers.EnterpriseEvents.forecastCycleEstablished.Id
            ArsIdentifiers.EnterpriseEvents.forecastOverrideRecorded.Id
            ArsIdentifiers.EnterpriseEvents.forecastPublicationPublished.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
