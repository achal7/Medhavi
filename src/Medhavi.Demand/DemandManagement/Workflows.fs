module Medhavi.Demand.DemandManagement.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand

type DemandRecordingWorkflowDependencies =
    {
        Codec: Codec<DemandObservationAcceptedNotification>
        DemandApi: Capabilities
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
    }

/// FS-C-009: Consumes BN-D-006 (Demand Observation Accepted) from Demand Intelligence
/// and records the accepted observation as an authoritative enterprise demand fact (SE-C-013).
let createDemandRecordingWorkflow
    (deps: DemandRecordingWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.Codec.Decode envelope.DataJson with
            | Ok notif ->
                let req: RecordDemandReq =
                    {
                        DemandId = notif.ObservationId
                        Item = ItemId.value notif.Item
                        Location = LocationId.value notif.Location
                        Customer = notif.Customer |> Option.map CustomerId.value
                        Quantity = Quantity.value notif.Quantity
                        NeedWindowLatest = Timestamp.value notif.BusinessTime
                        NeedWindowEarliest = None
                        NeedWindowPreferred = Some(Timestamp.value notif.BusinessTime)
                        DemandOrigin = VocabularyEntryId.value notif.ObservationType
                        ParentDemand = None
                    }

                match! deps.DemandApi.Record req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"DemandRecording.BN-D-006:{envelope.EventId}: {err}"
                        )
                    )
        }

    deps.Subscribe (EnvelopeFilter.EventTypes [ ArsIdentifiers.BusinessNotifications.demandObservationAccepted.Id ]) processEnvelope ct
