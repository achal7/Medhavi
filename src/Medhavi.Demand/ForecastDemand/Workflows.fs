/// CA-D-002 Forecast Demand Workflows
/// Traces to: FS-D-005, FS-D-006, FS-D-007, FS-D-008, PO-D-032
module Medhavi.Demand.ForecastDemand.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Contracts.Demand
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.SemanticModel
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ForecastDemand.ForecastPublication.Model

/// Dependencies for CA-D-002 Forecast Demand workflows
type ForecastDemandWorkflowDependencies =
    { CriticalBehaviorCodec: Codec<CriticalDemandBehaviorNotification>
      PublicationEventCodec: Codec<ForecastPublicationEvent>
      Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      ForecastApi: ForecastPublicationApi
      DefaultScopeId: string }

/// FS-D-005 / FS-D-010: Reacts to BN-D-016 Critical Demand Behavior Requires Action from Sense Demand.
/// Automatically initiates an out-of-cycle forecast refresh cycle and produces projection.
let createCriticalDemandForecastWorkflow
    (deps: ForecastDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.CriticalBehaviorCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let now = DateTimeOffset.UtcNow
                    let hStart = now
                    let hEnd = now.AddDays(30.0)

                    let initReq: InitiateForecastCycleReq =
                        { PlanningScopeId = deps.DefaultScopeId
                          HorizonStart = hStart
                          HorizonEnd = hEnd
                          InitiationReason =
                            sprintf
                                "Out-of-cycle forecast refresh triggered by BN-D-016 on %s at %s"
                                (ItemId.value notif.Item)
                                (LocationId.value notif.Location) }

                    match! deps.ForecastApi.InitiateCycle initReq with
                    | Ok initDto ->
                        let projReq: ProduceForecastProjectionReq = { PublicationId = initDto.PublicationId }

                        match! deps.ForecastApi.ProduceProjection projReq with
                        | Ok _ -> ()
                        | Error err -> eprintfn $"[CA-D-002 FS-D-005] ProduceProjection failed for '{initDto.PublicationId}': {err.Message}"
                    | Error err -> eprintfn $"[CA-D-002 FS-D-005] InitiateCycle failed: {err.Message}"
                | Error err -> eprintfn $"[CA-D-002 FS-D-005] BN-D-016 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.criticalDemandBehaviorRequiresAction.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// FS-D-008: Workflow evaluating and publishing forecast projections once EV-D-011 exists.
let createForecastAutoPublishWorkflow
    (deps: ForecastDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                let pubIdOpt =
                    match deps.PublicationEventCodec.Decode envelope.DataJson with
                    | Ok(ForecastProjectionProduced pub) -> Some(ForecastPublicationId.value pub.PublicationId)
                    | _ when not(String.IsNullOrWhiteSpace envelope.AggregateId) -> Some envelope.AggregateId
                    | _ -> None

                match pubIdOpt with
                | Some pubId ->
                    let req: PublishForecastPublicationReq = { PublicationId = pubId }

                    match! deps.ForecastApi.Publish req with
                    | Ok _ -> ()
                    | Error err -> eprintfn $"[CA-D-002 FS-D-008] Publish failed for '{pubId}': {err.Message}"
                | None -> ()
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.forecastProjectionProduced.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-005 / BW-D-007 / BW-D-008 Governed Notification Node:
/// Dispatches BN-D-010, BN-D-012, BN-D-011, and BN-D-014 strictly after EV-D-010, EV-D-012, EV-D-013 exist.
let createForecastNotificationNodeWorkflow
    (deps: ForecastDemandWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let dispatch bnId aggId payload =
            task {
                match!
                    dispatchNotification
                        deps.DispatchEnvelope
                        bnId
                        ArsIdentifiers.Capabilities.forecastDemand.Id
                        ArsIdentifiers.SemanticObjects.forecastPublication.Id
                        aggId
                        payload
                with
                | Ok() -> ()
                | Error err -> eprintfn $"[CA-D-002 NotificationNode] {bnId} dispatch error: {err.Message}"
            }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.PublicationEventCodec.Decode envelope.DataJson with
                | Ok(ForecastCycleEstablished pub) ->
                    let activeVersion = pub.Versions |> List.head
                    let pubId = ForecastPublicationId.value pub.PublicationId

                    let notif: ForecastCycleEstablishedNotification =
                        { PublicationId = pubId
                          PlanningScopeId = pub.PlanningScope
                          InitiationReason = activeVersion.CycleInitiationReason
                          HorizonStart = pub.HorizonStart
                          HorizonEnd = pub.HorizonEnd }

                    do! dispatch ArsIdentifiers.BusinessNotifications.forecastGenerationEstablished.Id pubId notif

                | Ok(ForecastOverrideRecorded(pub, ovr)) ->
                    let pubId = ForecastPublicationId.value pub.PublicationId

                    let notif: ForecastOverrideAppliedNotification =
                        { PublicationId = pubId
                          ItemId = ovr.Item
                          LocationId = ovr.Location
                          BucketStart = ovr.BucketStart
                          OriginalValue = Quantity.value ovr.OriginalValue
                          OverrideValue = Quantity.value ovr.OverrideValue
                          PlannerId = ovr.PlannerId
                          Justification = ovr.Justification
                          Timestamp = ovr.Timestamp }

                    do! dispatch ArsIdentifiers.BusinessNotifications.forecastOverrideApplied.Id pubId notif

                | Ok(ForecastPublicationPublished(pub, verNum, pubTime)) ->
                    let activeVersion = pub.Versions |> List.head
                    let pubId = ForecastPublicationId.value pub.PublicationId

                    let notif: ForecastPublishedNotification =
                        { PublicationId = pubId
                          PlanningScopeId = pub.PlanningScope
                          VersionNumber = verNum
                          HorizonStart = pub.HorizonStart
                          HorizonEnd = pub.HorizonEnd
                          PublicationTime = pubTime
                          LineCount = activeVersion.Lines.Length
                          ChampionModelId = activeVersion.ChampionModelId }

                    do! dispatch ArsIdentifiers.BusinessNotifications.forecastPublished.Id pubId notif

                | Ok(ForecastPublicationSuppressed(pub, reason)) ->
                    let pubId = ForecastPublicationId.value pub.PublicationId

                    let notif: ForecastPublicationSuppressedNotification =
                        { PublicationId = pubId
                          PlanningScopeId = pub.PlanningScope
                          Reason = reason }

                    do! dispatch ArsIdentifiers.BusinessNotifications.forecastPublicationSuppressed.Id pubId notif

                | Ok(ChampionModelSelected _)
                | Ok(ForecastProjectionProduced _)
                | Ok(ForecastPublicationApprovalRequested _)
                | Ok(ForecastPublicationSuperseded _) -> ()
                | Error err -> eprintfn $"[CA-D-002 NotificationNode] Event decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.forecastCycleEstablished.Id
              ArsIdentifiers.EnterpriseEvents.forecastOverrideRecorded.Id
              ArsIdentifiers.EnterpriseEvents.forecastPublicationPublished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
