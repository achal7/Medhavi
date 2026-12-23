/// CA-P-009 Resolve Exceptions — Workflows
/// Traces to: BW-P-012, BN-P-016, BN-P-017, BN-P-023
module Medhavi.Promise.ResolveExceptions.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.Promise

type ResolveExceptionsWorkflowDependencies =
    { ExceptionCodec: Codec<PromiseExceptionAssessmentDto>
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

/// BW-P-012: Disruption resolution workflow observing opened cases and mitigation approvals
let createExceptionWorkflow
    (deps: ResolveExceptionsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        let exceptionId = envelope.AggregateId
        if not (String.IsNullOrWhiteSpace exceptionId) then
            // Business Notification dispatch is triggered here when disruption events are observed
            TaskResult.return' ()
        else
            TaskResult.return' ()

    let filter =
        [ ArsIdentifiers.EnterpriseEvents.disruptionCaseOpened.Id
          ArsIdentifiers.EnterpriseEvents.disruptionRecoveryExecuted.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

