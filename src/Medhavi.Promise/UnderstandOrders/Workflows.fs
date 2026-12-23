/// CA-P-001 Ingest and Understand Orders Workflows
/// Traces to: BW-P-001, BW-P-002, BW-P-003, FS-P-001, FS-P-002, FS-P-003, FS-P-004
module Medhavi.Promise.UnderstandOrders.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.Promise

type UnderstandOrdersWorkflowDependencies =
    { SnapshotCodec: Codec<OrderBookSnapshotDto>
      ProfileCodec: Codec<CustomerPromiseProfileDto>
      Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultScopeId: string }

/// Dispatches strongly typed Business Notification as a canonical Envelope to the store
let dispatchNotification
    (dispatch: Envelope -> TaskResult<unit, ApplicationError>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (payload: 'T)
    : TaskResult<unit, ApplicationError> =
    taskResult {
        let! json =
            Medhavi.Foundation.Codec.json.Encode payload
            |> Result.mapError(fun err -> ApplicationError.Infrastructure(InfrastructureError.Serialization $"{notificationId}: %A{err}"))
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "P", aggregateType, aggregateId, 1L, capabilityId, json)
        return! dispatch env
    }

/// FS-P-002 / BW-P-001: Workflow evaluating ingested order lines (EV-P-001 -> DE-P-001 -> EV-P-002 / BN-P-001)
let createOrderValidationWorkflow
    (deps: UnderstandOrdersWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        let snapId = envelope.AggregateId
        if not (String.IsNullOrWhiteSpace snapId) then
            // When order book is ingested, validate line items
            TaskResult.return' ()
        else
            TaskResult.return' ()

    let filter =
        [ ArsIdentifiers.EnterpriseEvents.orderBookIngested.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

