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

            // ATP workflow detached (Q6b Option A): no-op subscription tracked in Documents/Unratified_Dependencies_And_Backlog.md.
            let dispose () = ()

            return
                { Commands = aggApi
                  Dispose = dispose }
        }

