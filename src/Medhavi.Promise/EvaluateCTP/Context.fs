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

            // CTP workflow detached (Q6b Option A): no-op subscription tracked in Documents/Unratified_Dependencies_And_Backlog.md.
            let dispose () = ()

            return
                { Commands = aggApi
                  Dispose = dispose }
        }

