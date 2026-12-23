/// CA-P-004 Evaluate Multi-Option ATP Workflows
/// Traces to: BW-P-010, BN-P-010
module Medhavi.Promise.EvaluateATP.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.Promise

type EvaluateATPWorkflowDependencies =
    { AssessmentCodec: Codec<ATPFeasibilityAssessmentDto>
      Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      DefaultScopeId: string }

let createATPWorkflow
    (deps: EvaluateATPWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (_: Envelope) : TaskResult<unit, ApplicationError> =
        TaskResult.return' ()

    let filter =
        [ ArsIdentifiers.EnterpriseEvents.promiseOptionsGenerated.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

