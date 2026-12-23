namespace Medhavi.Promise.EvaluateATP

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Promise
open Medhavi.Promise.EvaluateATP.Model
open Medhavi.Promise.EvaluateATP.Policies
open Medhavi.Promise.EvaluateATP.Workflows

/// CA-P-004 Evaluate Multi-Option ATP Composition Root
type Context =
    { Commands: Capabilities
      Dispose: unit -> unit }

module Context =
    let create
        (deps: EnvelopeStoreDependencies<PromiseEvaluationEvent>)
        (policy: MultiOptionPromisingPolicy)
        (ports: PromisePorts)
        (defaultScopeId: string)
        : TaskResult<Context, Medhavi.Foundation.Failure.ApplicationError> =
        taskResult {

            let aggApi = Capabilities.create policy ports

            let workflowDeps: EvaluateATPWorkflowDependencies =
                { AssessmentCodec = Medhavi.Foundation.Codec.json
                  Subscribe = deps.Subscribe
                  DispatchEnvelope = deps.DispatchEnvelope
                  DefaultScopeId = defaultScopeId }

            let! workflowSub: IDisposable =
                createATPWorkflow workflowDeps CancellationToken.None

            let dispose () =
                workflowSub.Dispose ()

            return
                { Commands = aggApi
                  Dispose = dispose }
        }

