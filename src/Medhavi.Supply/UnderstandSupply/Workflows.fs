/// CA-S-001 Understand Supply Workflows
/// Traces to: BW-S-001, BW-S-002, BW-S-003, BW-S-004, FS-S-001, FS-S-002, FS-S-003, FS-S-004
module Medhavi.Supply.UnderstandSupply.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Supply
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply
open Medhavi.Supply.UnderstandSupply.SupplyUnderstanding.Model

type UnderstandSupplyWorkflowDependencies =
    {
        RecordCodec: Codec<SupplyDataRecordDto>
        UnderstandingCodec: Codec<SupplyUnderstandingDto>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Apis: UnderstandSupply.Capabilities
        DefaultScopeId: string
    }

/// FS-S-002 / BW-S-002: Workflow evaluating received supply records (EV-S-001 -> DE-S-001 -> EV-S-002)
let createSupplyDataWorkflow
    (deps: UnderstandSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let recId = envelope.AggregateId

            if not(String.IsNullOrWhiteSpace recId) then
                let req: EvaluateSupplyDataReq =
                    {
                        RecordId = recId
                        EvaluationTime = DateTimeOffset.UtcNow
                    }

                match! deps.Apis.Records.Evaluate req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            else
                return Ok()
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.supplyDataRecordReceived.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// FS-S-003 / BW-S-003: Workflow revising Supply Understanding when Enterprise Picture is published (BN-C-001 / EV-C-002)
let createEnterprisePictureWorkflow
    (deps: UnderstandSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let req: ReviseSupplyUnderstandingReq =
                {
                    PlanningScopeId = deps.DefaultScopeId
                    EvidencePictureVersion = envelope.OccurrenceNumber
                }

            match! deps.Apis.Understanding.Revise req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let filter =
        [
            ArsIdentifiers.ExternalNotifications.enterprisePicturePublished.Id
            ArsIdentifiers.ExternalNotifications.pictureVersionPublished.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// FS-S-004 / BW-S-004: Workflow evaluating materiality and publishing Supply Understanding (EV-S-003 -> DE-S-002 -> EV-S-004)
let createSupplyUnderstandingPublishWorkflow
    (deps: UnderstandSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let scopeId =
                if String.IsNullOrWhiteSpace envelope.AggregateId then
                    deps.DefaultScopeId
                else
                    envelope.AggregateId

            let req: PublishSupplyUnderstandingReq =
                {
                    PlanningScopeId = scopeId
                    IsPeriodicRefresh = false
                }

            match! deps.Apis.Understanding.Publish req with
            | Ok _ -> return Ok()
            | Error err -> return Error err
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.supplyUnderstandingRevised.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-004 Notification Node: Dispatches BN-S-001 Supply Understanding Published strictly after EV-S-004 exists
let createNotificationNodeWorkflow
    (deps: UnderstandSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = ArsIdentifiers.EnterpriseEvents.supplyUnderstandingPublished.Id then
                match Medhavi.Foundation.Codec.json<SupplyUnderstandingEvent>.Decode envelope.DataJson with
                | Ok(SupplyUnderstandingPublished(su, prevVerOpt, pubTime)) ->
                    match su.CurrentPublishedVersion |> Option.bind(fun v -> su.Versions |> List.tryFind(fun x -> x.VersionNumber = v)) with
                    | None ->
                        return
                            Error(
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Serialization
                                        $"CA-S-001.BN-S-001:{envelope.EventId}: published version missing from SupplyUnderstanding '{PlanningScopeId.value su.PlanningScopeId}'."
                                )
                            )
                    | Some cur ->
                        let materialChanged =
                            match prevVerOpt with
                            | Some prevVer ->
                                su.Versions
                                |> List.tryFind(fun v -> v.VersionNumber = prevVer)
                                |> Option.map(fun prev -> prev.Interpretation <> cur.Interpretation)
                                |> Option.defaultValue true
                            | None -> true

                        let notif: SupplyUnderstandingPublishedNotification =
                            {
                                PlanningScopeId = su.PlanningScopeId
                                Version = cur.VersionNumber
                                EvidencePictureVersion = cur.EvidencePictureVersion
                                PublicationTime = pubTime
                                MaterialChangeDetected = materialChanged
                            }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id
                                ArsIdentifiers.Capabilities.understandSupply.Id
                                ArsIdentifiers.SemanticObjects.supplyUnderstanding.Id
                                (PlanningScopeId.value su.PlanningScopeId)
                                notif
                | Ok _ -> return Ok()
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"CA-S-001.BN-S-001:{envelope.EventId}: {err}"
                            )
                        )
            else
                return Ok()
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.supplyUnderstandingPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
