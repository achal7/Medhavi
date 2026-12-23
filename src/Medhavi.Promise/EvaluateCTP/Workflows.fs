/// CA-P-005 Evaluate Capable-to-Promise Workflows
/// Traces to: BW-P-013, BN-P-011
module Medhavi.Promise.EvaluateCTP.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Promise
open Medhavi.Promise

type EvaluateCTPWorkflowDependencies =
    { AssessmentCodec: Codec<CTPFeasibilityAssessmentDto>
      Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      DefaultScopeId: string }

let createCTPWorkflow
    (deps: EvaluateCTPWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (_: Envelope) : TaskResult<unit, ApplicationError> =
        TaskResult.return' ()

    let filter =
        [ ArsIdentifiers.EnterpriseEvents.ctpProductionSlotEvaluated.Id ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

