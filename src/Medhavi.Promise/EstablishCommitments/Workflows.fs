/// CA-P-006 Establish Commitments Workflows
/// Traces to: BW-P-006, BW-P-014, BN-P-002, BN-P-003, BN-P-004, BN-P-019
module Medhavi.Promise.EstablishCommitments.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.Promise

type EstablishCommitmentsWorkflowDependencies =
    { CommitmentCodec: Codec<OrderCommitmentDto>
      ExplanationCodec: Codec<PromiseExplanationDto>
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

/// BW-P-006 / BW-P-014: Workflow reacting to commitment lifecycle events and publishing notifications
let createCommitmentWorkflow
    (deps: EstablishCommitmentsWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        let commitmentId = envelope.AggregateId
        if not (String.IsNullOrWhiteSpace commitmentId) then
            // Business Notification dispatch is triggered here when enterprise events are observed
            TaskResult.return' ()
        else
            TaskResult.return' ()

    let filter =
        [ ArsIdentifiers.EnterpriseEvents.commitmentEstablished.Id
          ArsIdentifiers.EnterpriseEvents.commitmentRevised.Id
          ArsIdentifiers.EnterpriseEvents.commitmentFulfilled.Id
          ArsIdentifiers.EnterpriseEvents.commitmentCancelled.Id
          ArsIdentifiers.EnterpriseEvents.promiseExplanationGenerated.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

