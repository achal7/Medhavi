namespace Medhavi.Promise.ResolveExceptions.PromiseExceptionAssessment

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Model
open Policies

/// CA-P-009 Resolve Exceptions — Aggregate Capabilities
type Capabilities =
    { RaiseException: RaisePromiseExceptionReq -> Task<Result<PromiseExceptionAssessment, ApplicationError>>
      ResolveException: ResolvePromiseExceptionReq -> Task<Result<PromiseExceptionAssessment, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<PromiseExceptionAssessment, PromiseExceptionId, PromiseExceptionEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (policy: DisruptionMitigationPolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<PromiseExceptionEvent>)
        (ports: PromisePorts)
        : Capabilities =

        let raiseException (req: RaisePromiseExceptionReq) : Task<Result<PromiseExceptionAssessment, ApplicationError>> =
            taskResult {
                let! cmd: RaisePromiseExceptionCmd = liftValidation (ACL.toRaiseCmd req)

                let! (commitmentOpt: CommitmentSummaryFact option) = protect (ports.GetCommitmentSummary cmd.CommitmentId)

                let decideFn = Behaviors.raise policy commitmentOpt.IsSome
                let pipeline = CommandPipeline.create repo (fun (c: RaisePromiseExceptionCmd) -> c.ExceptionId) decideFn deps
                return! runPipeline pipeline publishKnowledge id cmd
            }

        let resolveException (req: ResolvePromiseExceptionReq) : Task<Result<PromiseExceptionAssessment, ApplicationError>> =
            taskResult {
                let! cmd: ResolvePromiseExceptionCmd = liftValidation (ACL.toResolveCmd req)
                let decideFn = Behaviors.resolve policy
                let pipeline = CommandPipeline.create repo (fun (c: ResolvePromiseExceptionCmd) -> c.ExceptionId) decideFn deps
                return! runPipeline pipeline publishKnowledge id cmd
            }

        { RaiseException = raiseException
          ResolveException = resolveException }

