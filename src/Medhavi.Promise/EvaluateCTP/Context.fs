namespace Medhavi.Promise.EvaluateCTP

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Promise
open Medhavi.Promise.EvaluateCTP.Model
open Medhavi.Promise.EvaluateCTP.Policies
open Medhavi.Promise.EvaluateCTP.Workflows

/// CA-P-005 Evaluate Capable-to-Promise Composition Root
type Context =
    { Commands: Capabilities
      Dispose: unit -> unit }

module Context =
    let create
        (deps: EnvelopeStoreDependencies<CTPEvent>)
        (policy: CapableToPromisePolicy)
        (atpPolicy: EvaluateATP.Policies.MultiOptionPromisingPolicy)
        (ports: PromisePorts)
        (defaultScopeId: string)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            let aggApi = Capabilities.create policy atpPolicy ports

            let workflowDeps: EvaluateCTPWorkflowDependencies =
                { AssessmentCodec = Medhavi.Foundation.Codec.json
                  Subscribe = deps.Subscribe
                  DispatchEnvelope = deps.DispatchEnvelope
                  DefaultScopeId = defaultScopeId }

            let! workflowSub: IDisposable =
                createCTPWorkflow workflowDeps CancellationToken.None

            let dispose () =
                workflowSub.Dispose ()

            return
                { Commands = aggApi
                  Dispose = dispose }
        }

