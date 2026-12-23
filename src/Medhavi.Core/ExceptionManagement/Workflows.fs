/// CA-C-020 Workflows
/// FS-C-003: Exception evidence ingestion (detection).
/// FS-C-004: Exception resolution ingestion.
module Medhavi.Core.ExceptionManagement.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.SemanticModel
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Contracts.SemanticModel
open Medhavi.Core.ArsIdentifiers

type EvidenceWorkflowDependencies =
    {
        DemandCodec: Codec<DemandExceptionDetectionEvidenceNotification>
        SupplyCodec: Codec<SupplyExceptionEvidenceNotification>
        InventoryCodec: Codec<InventoryExceptionEvidenceNotification>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        ExceptionApi: Capabilities
    }

let private toDemandEvidenceReq (n: DemandExceptionDetectionEvidenceNotification) : ExceptionEvidenceReq =
    {
        ConstraintReference = $"{n.EntityType}:{n.EntityId}:{n.TriggeringMetric}"
        Classification = n.ExceptionType
        AffectedScopeType = n.EntityType
        AffectedScopeIdentifier = n.EntityId
        EvidenceReference = Some n.EvidenceId
        Severity = Some n.Severity
        EvidenceTime = Timestamp.value n.Timestamp
    }

let private toSupplyEvidenceReq (n: SupplyExceptionEvidenceNotification) : ExceptionEvidenceReq =
    {
        ConstraintReference = n.ConstraintReference
        Classification = VocabularyEntryId.value n.Classification
        AffectedScopeType = VocabularyEntryId.value n.AffectedScopeType
        AffectedScopeIdentifier = n.AffectedScopeIdentifier
        EvidenceReference = n.EvidenceReference
        Severity = n.Severity |> Option.map VocabularyEntryId.value
        EvidenceTime = Timestamp.value n.EvidenceTime
    }

let private toInventoryEvidenceReq (n: InventoryExceptionEvidenceNotification) : ExceptionEvidenceReq =
    {
        ConstraintReference = n.ConstraintReference
        Classification = VocabularyEntryId.value n.Classification
        AffectedScopeType = VocabularyEntryId.value n.AffectedScopeType
        AffectedScopeIdentifier = n.AffectedScopeIdentifier
        EvidenceReference = n.EvidenceReference
        Severity = n.Severity |> Option.map VocabularyEntryId.value
        EvidenceTime = Timestamp.value n.EvidenceTime
    }

/// FS-C-003: ingest detection evidence from all authorized domains.
let createEvidenceWorkflow
    (deps: EvidenceWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    task {
        let processEnvelope
            (op: string)
            (codec: Codec<'n>)
            (map: 'n -> ExceptionEvidenceReq)
            (envelope: Envelope)
            : TaskResult<unit, ApplicationError> =
            task {
                match codec.Decode envelope.DataJson with
                | Ok notification ->
                    let req = map notification

                    match! deps.ExceptionApi.ProcessEvidence req with
                    | Ok _ -> return Ok()
                    | Error appErr -> return Error appErr
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"{op}:{envelope.EventId}: {err}"
                            )
                        )
            }

        match!
            deps.Subscribe
                (EnvelopeFilter.EventTypes [ BusinessNotifications.demandExceptionEvidence.Id ])
                (processEnvelope "ExceptionEvidence.Demand" deps.DemandCodec toDemandEvidenceReq)
                ct
        with
        | Error pf -> return Error pf
        | Ok demandSub ->
            match!
                deps.Subscribe
                    (EnvelopeFilter.EventTypes [ BusinessNotifications.supplyExceptionEvidence.Id ])
                    (processEnvelope "ExceptionEvidence.Supply" deps.SupplyCodec toSupplyEvidenceReq)
                    ct
            with
            | Error pf ->
                demandSub.Dispose()
                return Error pf
            | Ok supplySub ->
                match!
                    deps.Subscribe
                        (EnvelopeFilter.EventTypes [ BusinessNotifications.inventoryExceptionEvidence.Id ])
                        (processEnvelope "ExceptionEvidence.Inventory" deps.InventoryCodec toInventoryEvidenceReq)
                        ct
                with
                | Error pf ->
                    demandSub.Dispose()
                    supplySub.Dispose()
                    return Error pf
                | Ok inventorySub ->
                    return
                        Ok
                            { new IDisposable with
                                member _.Dispose() =
                                    demandSub.Dispose()
                                    supplySub.Dispose()
                                    inventorySub.Dispose()
                            }
    }
