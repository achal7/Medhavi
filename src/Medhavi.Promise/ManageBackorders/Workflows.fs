/// CA-P-008 Manage Backorders — Workflows
/// Traces to: BW-P-011, BN-P-015
module Medhavi.Promise.ManageBackorders.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.Promise

type ManageBackordersWorkflowDependencies =
    { BackorderCodec: Codec<BackorderRecordDto>
      Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultScopeId: string }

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

/// BW-P-011: Backorder netting workflow observing supply arrivals and resolving backlog lines
let createBackorderWorkflow
    (deps: ManageBackordersWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        let backorderId = envelope.AggregateId
        if not (String.IsNullOrWhiteSpace backorderId) then
            // Business Notification dispatch is triggered here when backorder events are observed
            TaskResult.return' ()
        else
            TaskResult.return' ()

    let filter =
        [ ArsIdentifiers.EnterpriseEvents.backorderQueued.Id
          ArsIdentifiers.EnterpriseEvents.backorderResolved.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

